using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Everywhere.Prompting;
using Everywhere.Terminal;

namespace Everywhere.Harness;

/// <summary>
/// Selects how preview tokens are preserved in context when tool output spills to disk.
/// </summary>
public enum ToolOutputRetentionMode
{
    HeadAndTail = 0,
    Tail = 1
}

/// <summary>
/// Configures inline budget, hysteresis spill threshold, preview retention, and file extension for output spilling.
/// </summary>
public sealed record ToolOutputSpillOptions
{
    /// <summary>
    /// Gets a preset that disables inline token budget and spill threshold, keeping all output in memory.
    /// </summary>
    public static ToolOutputSpillOptions Unlimited { get; } = new() { MaxInlineTokens = -1, SpillThresholdTokens = -1 };

    /// <summary>
    /// Gets the default balanced head-and-tail spill policy writing <c>.txt</c> files.
    /// </summary>
    public static ToolOutputSpillOptions Default { get; } = new();

    /// <summary>
    /// Gets a tail-only retention preset suitable for streaming terminal or log output.
    /// </summary>
    public static ToolOutputSpillOptions Tail { get; } = new() { RetentionMode = ToolOutputRetentionMode.Tail };

    /// <summary>
    /// Gets a balanced head-and-tail spill preset that persists output with a <c>.md</c> extension.
    /// </summary>
    public static ToolOutputSpillOptions Markdown { get; } = new() { FileExtension = ".md" };

    /// <summary>
    /// Gets if the inline token budget is unlimited or the spill threshold is disabled, in which case all output remains in memory.
    /// </summary>
    public bool IsUnlimited => MaxInlineTokens < 0 || SpillThresholdTokens < 0;

    /// <summary>
    /// Gets the token budget kept in memory for previews (split between head and tail, or tail only).
    /// </summary>
    public int MaxInlineTokens { get; init; } = ToolOutputWriter.DefaultMaxInlineTokens;

    /// <summary>
    /// Gets the token threshold above which output spills to disk. When null, defaults to
    /// <c>MaxInlineTokens + MaxInlineTokens / 4</c> (10,000 tokens for the default 8,000 budget).
    /// </summary>
    public int? SpillThresholdTokens { get; init; }

    /// <summary>
    /// Gets which ends of a spilled output are kept in preview blocks.
    /// </summary>
    public ToolOutputRetentionMode RetentionMode { get; init; } = ToolOutputRetentionMode.HeadAndTail;

    /// <summary>
    /// Gets the file extension used when fallback auto-spill generates a filename for a tool output.
    /// </summary>
    public string FileExtension { get; init; } = ".txt";

    /// <summary>
    /// Computes the hysteresis spill threshold in tokens for this policy.
    /// </summary>
    public int GetSpillThresholdTokens()
    {
        var maxInline = Math.Max(1, MaxInlineTokens);
        return Math.Max(maxInline, SpillThresholdTokens ?? maxInline + maxInline / 4);
    }

    /// <summary>
    /// Normalizes <see cref="FileExtension"/> into a leading-dot safe extension, falling back to <c>.txt</c>.
    /// </summary>
    public string GetNormalizedFileExtension()
    {
        if (string.IsNullOrWhiteSpace(FileExtension)) return ".txt";

        var trimmed = FileExtension.Trim();
        if (!trimmed.StartsWith('.'))
        {
            trimmed = "." + trimmed;
        }

        return trimmed.Length <= 1 || trimmed.AsSpan(1).ContainsAny(Path.GetInvalidFileNameChars()) ? ".txt" : trimmed;
    }
}

/// <summary>
/// Thread-safe point-in-time snapshot of an output writer that has already spilled to disk.
/// </summary>
public sealed record ToolOutputSpillSnapshot(
    string RelativePath,
    string Description,
    long TotalChars,
    long TotalBytes
);

/// <summary>
/// Captures streaming or bulk textual tool output, remaining in memory up to the spill threshold and lazily
/// creating a workspace <c>.outputs</c> file only when the hysteresis ceiling is exceeded.
/// <para>
/// Writes and completion are caller-synchronized (single-writer). Live spill status inspection via
/// <see cref="IsSpilled"/> and <see cref="TryGetSpillSnapshot"/> is safe for concurrent readers.
/// </para>
/// </summary>
public sealed class ToolOutputWriter : ITerminalOutputSink, IDisposable, IAsyncDisposable
{
    public const int DefaultMaxInlineTokens = 8000;
    public const string OutputDirectoryName = ".outputs";

    private const int WriterBufferBytes = 16 * 1024;
    private const int FlushByteThreshold = 4 * 1024;
    private const int AdaptiveRecountMinBytes = 256;
    private const int MaxFileNameLength = 48;

    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private readonly string _workingDirectory;
    private readonly string _safeFileName;
    private readonly bool _isUnlimited;
    private readonly int _maxInlineTokens;
    private readonly int _spillThresholdTokens;
    private readonly ToolOutputRetentionMode _retentionMode;
    private readonly StringBuilder _inlineBuffer = new();
    private readonly Lock _writerLock = new();

    private StreamWriter? _fileWriter;
    private char[]? _tailRing;
    private int _tailWritePos;
    private int _tailCount;
    private int _confirmedTokens;
    private int _utf8BytesSinceRecount;
    private int _unflushedBytes;
    private long _lastFlushTimestamp;

    private string? _relativePath;
    private string? _filePath;
    private string _headPreview = string.Empty;
    private long _totalChars;
    private long _totalBytes;
    private bool _hasSpilled;
    private bool _hasSpillFailed;
    private bool _isCompleted;
    private bool _isDisposed;
    private ToolContentBlock? _completedBlock;

    /// <summary>
    /// Initializes a new writer bound to the owning chat workspace directory.
    /// </summary>
    public ToolOutputWriter(
        string workingDirectory,
        string description,
        string suggestedFileName,
        ToolOutputSpillOptions? options = null
    )
    {
        _workingDirectory = workingDirectory;
        Description = string.IsNullOrWhiteSpace(description) ? "tool output" : description.Trim();
        _safeFileName = SanitizeFileName(suggestedFileName);

        var resolvedOptions = options ?? ToolOutputSpillOptions.Default;
        _isUnlimited = resolvedOptions.IsUnlimited;
        if (!_isUnlimited)
        {
            _maxInlineTokens = Math.Max(1, resolvedOptions.MaxInlineTokens);
            _spillThresholdTokens = resolvedOptions.GetSpillThresholdTokens();
        }

        _retentionMode = resolvedOptions.RetentionMode;
    }

    /// <summary>
    /// Gets the human-readable description shown to the model when output spills or runs in background.
    /// </summary>
    public string Description { get; }

    /// <summary>
    /// Gets whether this writer has crossed the spill threshold and created an on-disk output file.
    /// </summary>
    public bool IsSpilled => Volatile.Read(ref _hasSpilled);

    /// <summary>
    /// Gets the workspace-relative path (e.g. <c>.outputs/a1b2c3d4-terminal.log</c>) after spill, or null before spill.
    /// </summary>
    public string? RelativePath => Volatile.Read(ref _relativePath);

    /// <summary>
    /// Gets the absolute disk path after spill, or null while buffered in memory.
    /// </summary>
    public string? FilePath => Volatile.Read(ref _filePath);

    /// <summary>
    /// Gets the total number of UTF-16 characters written so far.
    /// </summary>
    public long TotalChars => Volatile.Read(ref _totalChars);

    /// <summary>
    /// Gets the total number of UTF-8 bytes written so far.
    /// </summary>
    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    /// <summary>
    /// Returns a snapshot describing the spilled file once <see cref="IsSpilled"/> becomes true.
    /// Flushes buffered writes first so the on-disk file reflects the reported byte count.
    /// Returns false while all output remains in memory.
    /// </summary>
    public bool TryGetSpillSnapshot([NotNullWhen(true)] out ToolOutputSpillSnapshot? snapshot)
    {
        var relativePath = Volatile.Read(ref _relativePath);
        if (!Volatile.Read(ref _hasSpilled) || relativePath is null)
        {
            snapshot = null;
            return false;
        }

        lock (_writerLock)
        {
            if (_fileWriter is not null && !_isCompleted && !_isDisposed && _unflushedBytes > 0)
            {
                try
                {
                    FlushLocked();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    // Ignore transient flush failure when returning the live snapshot.
                }
            }
        }

        snapshot = new ToolOutputSpillSnapshot(
            relativePath,
            Description,
            Volatile.Read(ref _totalChars),
            Interlocked.Read(ref _totalBytes));
        return true;
    }

    /// <summary>
    /// Appends a string chunk to the output buffer or spill file.
    /// </summary>
    public void Write(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Write(text.AsSpan());
    }

    /// <summary>
    /// Appends a line followed by <c>\n</c> to the output buffer or spill file.
    /// </summary>
    public void WriteLine(string? text = null)
    {
        if (!string.IsNullOrEmpty(text))
        {
            Write(text.AsSpan());
        }

        Write("\n".AsSpan());
    }

    /// <summary>
    /// Appends a character span to the output buffer or spill file without allocating in the common fast path.
    /// </summary>
    public void Write(ReadOnlySpan<char> text)
    {
        ObjectDisposedException.ThrowIf(_isCompleted || _isDisposed, this);
        if (text.IsEmpty) return;

        var utf8Bytes = Utf8NoBom.GetByteCount(text);
        Volatile.Write(ref _totalChars, Volatile.Read(ref _totalChars) + text.Length);
        Interlocked.Add(ref _totalBytes, utf8Bytes);

        if (Volatile.Read(ref _hasSpilled))
        {
            lock (_writerLock)
            {
                if (_fileWriter is { } writer)
                {
                    writer.Write(text);
                    _unflushedBytes += utf8Bytes;
                    if (_unflushedBytes >= FlushByteThreshold || Stopwatch.GetElapsedTime(_lastFlushTimestamp) >= FlushInterval)
                    {
                        FlushLocked();
                    }
                }
            }

            AppendToTailRing(text);
            return;
        }

        if (_hasSpillFailed)
        {
            AppendToTailRing(text);
            return;
        }

        _inlineBuffer.Append(text);
        if (_isUnlimited) return;

        _utf8BytesSinceRecount += utf8Bytes;

        // Byte-level BPE (o200k_base) encodes each token using at least 1 UTF-8 byte, so
        // _confirmedTokens + _utf8BytesSinceRecount is an upper bound on exact token count.
        if (_confirmedTokens + _utf8BytesSinceRecount <= _spillThresholdTokens) return;
        if (_spillThresholdTokens >= 1024 && _utf8BytesSinceRecount < AdaptiveRecountMinBytes) return;

        var fullText = _inlineBuffer.ToString();
        var actualTokens = TokenHelper.EstimateTokenCount(fullText);
        _confirmedTokens = actualTokens;
        _utf8BytesSinceRecount = 0;

        if (actualTokens <= _spillThresholdTokens) return;

        SpillInlineBuffer(fullText);
    }

    /// <summary>
    /// Finalizes output synchronously, returning either an inline text block or a spill block.
    /// </summary>
    public ToolContentBlock CompleteBlock()
    {
        if (_completedBlock is { } existing) return existing;
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        StreamWriter? writer;
        lock (_writerLock)
        {
            _isCompleted = true;
            writer = _fileWriter;
            _fileWriter = null;
            _unflushedBytes = 0;
        }

        if (writer is not null)
        {
            try
            {
                writer.Flush();
            }
            finally
            {
                writer.Dispose();
            }
        }

        _completedBlock = BuildCompletedBlock();
        return _completedBlock;
    }

    /// <summary>
    /// Finalizes output asynchronously, flushing any spill file before building the summary block.
    /// </summary>
    public async ValueTask<ToolContentBlock> CompleteBlockAsync(CancellationToken cancellationToken = default)
    {
        if (_completedBlock is { } existing) return existing;
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        StreamWriter? writer;
        lock (_writerLock)
        {
            _isCompleted = true;
            writer = _fileWriter;
            _fileWriter = null;
            _unflushedBytes = 0;
        }

        if (writer is not null)
        {
            try
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
        }

        _completedBlock = BuildCompletedBlock();
        return _completedBlock;
    }

    /// <summary>
    /// Finalizes output and wraps the resulting block in a <see cref="ToolContentResult"/>.
    /// </summary>
    public ToolContentResult CompleteResult(bool? isError = null)
    {
        return new ToolContentResult
        {
            Blocks = [CompleteBlock()],
            IsError = isError
        };
    }

    /// <summary>
    /// Finalizes output asynchronously and wraps the resulting block in a <see cref="ToolContentResult"/>.
    /// </summary>
    public async ValueTask<ToolContentResult> CompleteResultAsync(
        bool? isError = null,
        CancellationToken cancellationToken = default
    )
    {
        return new ToolContentResult
        {
            Blocks = [await CompleteBlockAsync(cancellationToken).ConfigureAwait(false)],
            IsError = isError
        };
    }

    /// <summary>
    /// Formats a <see cref="ToolContentBlock.SpillOutput"/> into model-readable preview text.
    /// Resolves local absolute paths only when <paramref name="workingDirectory"/> is supplied.
    /// </summary>
    public static string FormatSpillBlock(ToolContentBlock.SpillOutput spill, string? workingDirectory)
    {
        var displayPath = string.IsNullOrWhiteSpace(workingDirectory) ?
            spill.RelativePath :
            Path.Combine(
                workingDirectory,
                spill.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        var omittedChars = Math.Max(0L, spill.TotalChars - spill.HeadPreview.Length - spill.TailPreview.Length);
        var builder = new StringBuilder();
        builder.Append(
            $"[Output spilled to file: {displayPath} | description: {spill.Description} | size: {spill.TotalBytes:N0} bytes ({spill.TotalChars:N0} chars)]");

        if (spill.HeadPreview.Length > 0 && spill.TailPreview.Length > 0)
        {
            builder.Append('\n').Append(spill.HeadPreview);
            builder.Append($"\n[... {omittedChars:N0} chars omitted; read {displayPath} for full output ...]\n");
            builder.Append(spill.TailPreview);
        }
        else if (spill.TailPreview.Length > 0)
        {
            builder.Append($"\n[... {omittedChars:N0} earlier chars omitted; read {displayPath} for full output ...]\n");
            builder.Append(spill.TailPreview);
        }
        else if (spill.HeadPreview.Length > 0)
        {
            builder.Append('\n').Append(spill.HeadPreview);
            builder.Append($"\n[... {omittedChars:N0} trailing chars omitted; read {displayPath} for full output ...]");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Formats currently active spilled output streams for background handoff and status inspection messages.
    /// </summary>
    public static string FormatLiveSpillSummaries(
        IReadOnlyList<ToolOutputSpillSnapshot> snapshots,
        string? workingDirectory
    )
    {
        if (snapshots.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        builder.Append("Active output streams spilled to disk:");
        foreach (var snapshot in snapshots)
        {
            var displayPath = string.IsNullOrWhiteSpace(workingDirectory) ?
                snapshot.RelativePath :
                Path.Combine(
                    workingDirectory,
                    snapshot.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            builder.Append(
                $"\n- {displayPath} | description: {snapshot.Description} | written: {snapshot.TotalBytes:N0} bytes ({snapshot.TotalChars:N0} chars)");
        }

        return builder.ToString();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        StreamWriter? writer;
        lock (_writerLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            writer = _fileWriter;
            _fileWriter = null;
            _unflushedBytes = 0;
        }

        writer?.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        StreamWriter? writer;
        lock (_writerLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            writer = _fileWriter;
            _fileWriter = null;
            _unflushedBytes = 0;
        }

        if (writer is not null)
        {
            await writer.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void SpillInlineBuffer(string fullText)
    {
        var tailBudget = GetTailBudget();
        var ringCapacity = Math.Max(tailBudget * 16, 16 * 1024);
        _tailRing = new char[ringCapacity];

        if (_retentionMode == ToolOutputRetentionMode.HeadAndTail)
        {
            _headPreview = TokenHelper.TakeHeadTokens(fullText, _maxInlineTokens / 2);
        }

        AppendToTailRing(fullText.AsSpan());

        if (!TryOpenSpillWriter(fullText, out var writer, out var relativePath, out var filePath))
        {
            _hasSpillFailed = true;
            _inlineBuffer.Clear();
            _inlineBuffer.Capacity = 0;
            return;
        }

        lock (_writerLock)
        {
            _fileWriter = writer;
            _unflushedBytes = 0;
            _lastFlushTimestamp = Stopwatch.GetTimestamp();
        }

        Volatile.Write(ref _relativePath, relativePath);
        Volatile.Write(ref _filePath, filePath);
        // Publish spill visibility only after initial contents and metadata are in place.
        Volatile.Write(ref _hasSpilled, true);

        _inlineBuffer.Clear();
        _inlineBuffer.Capacity = 0;
    }

    private void FlushLocked()
    {
        if (_fileWriter is not { } writer) return;

        writer.Flush();
        _unflushedBytes = 0;
        _lastFlushTimestamp = Stopwatch.GetTimestamp();
    }

    private bool TryOpenSpillWriter(
        string initialText,
        [NotNullWhen(true)] out StreamWriter? writer,
        [NotNullWhen(true)] out string? relativePath,
        [NotNullWhen(true)] out string? filePath
    )
    {
        try
        {
            var outputsDirectory = Path.Combine(_workingDirectory, OutputDirectoryName);
            Directory.CreateDirectory(outputsDirectory);

            for (var attempt = 0; attempt < 4; attempt++)
            {
                var prefix = Guid.NewGuid().ToString("N")[..8];
                var fileName = $"{prefix}-{_safeFileName}";
                var candidatePath = Path.Combine(outputsDirectory, fileName);
                FileStream? stream = null;
                StreamWriter? streamWriter = null;
                try
                {
                    stream = new FileStream(
                        candidatePath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.ReadWrite | FileShare.Delete,
                        WriterBufferBytes,
                        FileOptions.SequentialScan);
                    streamWriter = new StreamWriter(stream, Utf8NoBom, WriterBufferBytes, leaveOpen: false);
                    stream = null;
                    streamWriter.Write(initialText);
                    streamWriter.Flush();

                    writer = streamWriter;
                    streamWriter = null;
                    relativePath = $"{OutputDirectoryName}/{fileName}";
                    filePath = candidatePath;
                    return true;
                }
                catch (IOException) when (attempt < 3)
                {
                    streamWriter?.Dispose();
                    stream?.Dispose();
                    TryDeleteOrphanFile(candidatePath);
                }
                catch
                {
                    streamWriter?.Dispose();
                    stream?.Dispose();
                    TryDeleteOrphanFile(candidatePath);
                    throw;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }

        writer = null;
        relativePath = null;
        filePath = null;
        return false;
    }

    private static void TryDeleteOrphanFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of failed spill file attempts.
        }
    }

    private ToolContentBlock BuildCompletedBlock()
    {
        var relativePath = Volatile.Read(ref _relativePath);
        if (Volatile.Read(ref _hasSpilled) && relativePath is not null)
        {
            var tailText = ReadTailRing();
            var tailPreview = TokenHelper.TakeTailTokens(tailText, GetTailBudget());
            return new ToolContentBlock.SpillOutput(
                relativePath,
                Description,
                _headPreview,
                tailPreview,
                Interlocked.Read(ref _totalBytes),
                Volatile.Read(ref _totalChars),
                _retentionMode);
        }

        if (!_hasSpillFailed) return new ToolContentBlock.Text(_inlineBuffer.ToString());

        var fallbackTail = TokenHelper.TakeTailTokens(ReadTailRing(), GetTailBudget());
        var omittedChars = Math.Max(0L, Volatile.Read(ref _totalChars) - _headPreview.Length - fallbackTail.Length);
        if (_headPreview.Length > 0 && fallbackTail.Length > 0)
        {
            return new ToolContentBlock.Text($"{_headPreview}\n[... {omittedChars:N0} chars omitted ...]\n{fallbackTail}");
        }

        return fallbackTail.Length > 0 ?
            new ToolContentBlock.Text($"[... {omittedChars:N0} earlier chars omitted ...]\n{fallbackTail}") :
            new ToolContentBlock.Text(_headPreview);
    }

    private int GetTailBudget()
    {
        return _retentionMode == ToolOutputRetentionMode.HeadAndTail ? _maxInlineTokens - _maxInlineTokens / 2 : _maxInlineTokens;
    }

    private void AppendToTailRing(ReadOnlySpan<char> text)
    {
        if (_tailRing is not { Length: > 0 } ring || text.IsEmpty) return;

        var capacity = ring.Length;
        if (text.Length >= capacity)
        {
            text[^capacity..].CopyTo(ring);
            _tailWritePos = 0;
            _tailCount = capacity;
            return;
        }

        var firstChunk = Math.Min(text.Length, capacity - _tailWritePos);
        text[..firstChunk].CopyTo(ring.AsSpan(_tailWritePos, firstChunk));

        var remaining = text.Length - firstChunk;
        if (remaining > 0)
        {
            text[firstChunk..].CopyTo(ring.AsSpan(0, remaining));
        }

        _tailWritePos = (_tailWritePos + text.Length) % capacity;
        _tailCount = Math.Min(capacity, _tailCount + text.Length);
    }

    private string ReadTailRing()
    {
        if (_tailRing is not { } ring || _tailCount == 0) return string.Empty;
        if (_tailCount < ring.Length) return new string(ring, 0, _tailCount);

        return string.Create(
            ring.Length,
            (ring, _tailWritePos),
            static (destination, state) =>
            {
                var (buffer, start) = state;
                var firstLength = buffer.Length - start;
                buffer.AsSpan(start, firstLength).CopyTo(destination);
                if (start > 0)
                {
                    buffer.AsSpan(0, start).CopyTo(destination[firstLength..]);
                }
            });
    }

    private static string SanitizeFileName(string suggestedFileName)
    {
        if (string.IsNullOrWhiteSpace(suggestedFileName)) return "output.txt";

        var trimmed = Path.GetFileName(suggestedFileName.Replace('\\', '/').Trim());
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed is "." or "..") return "output.txt";

        var extension = Path.GetExtension(trimmed);
        if (extension.Length > 12 || extension.AsSpan().ContainsAny(InvalidFileNameChars))
        {
            extension = string.Empty;
        }

        var stem = extension.Length > 0 ? trimmed[..^extension.Length] : trimmed;
        var builder = new StringBuilder(Math.Min(stem.Length, MaxFileNameLength));
        foreach (var ch in stem)
        {
            if (builder.Length >= MaxFileNameLength - extension.Length) break;
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
            {
                builder.Append(ch);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var cleanStem = builder.ToString().Trim('.', '-', '_');
        if (string.IsNullOrEmpty(cleanStem)) cleanStem = "output";
        return $"{cleanStem}{extension}";
    }
}
