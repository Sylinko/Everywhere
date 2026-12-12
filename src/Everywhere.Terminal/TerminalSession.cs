using System.Diagnostics;
using System.Text;
using Everywhere.Common;
using Everywhere.Extensions;
using Porta.Pty;

namespace Everywhere.Terminal;

internal enum TerminalReadOutcome
{
    Data,
    Idle,
    EndOfStream,
    Terminated,
}

/// <summary>
/// Shared state and IO helpers for a single PTY-backed terminal session.
/// </summary>
public sealed class TerminalSession
{
    public IPtyConnection Pty { get; }

    public TerminalDimensions Dimensions { get; private set; }

    public string? ShellPath { get; }

    public TerminalParser Parser { get; }

    public PtyTextDecoder TextDecoder { get; }

    public TerminalResponseWriter ResponseWriter { get; }

    public byte[] ReadBuffer { get; } = new byte[ReadBufferSize];

    public long BytesRead { get; private set; }

    private const int ReadBufferSize = 4096;
    private const int DefaultWriteChunkSize = 256;
    private static readonly TimeSpan BracketedPasteProbeIdlePeriod = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan BracketedPasteProbeTimeout = TimeSpan.FromSeconds(3);

    private readonly Lock _lifecycleLock = new();
    private Task<int>? _pendingReadTask;
    private CancellationTokenSource? _pendingReadCancellation;
    private bool? _isBracketedPasteInputSupported;
    private Task? _abortTask;
    private Task? _pendingWriteTask;
    private bool _isDisposing;

    public TerminalSession(IPtyConnection pty, TerminalDimensions dimensions, string? shellPath = null)
    {
        Pty = pty;
        Dimensions = dimensions;
        ShellPath = shellPath;
        TextDecoder = new PtyTextDecoder(ReadBufferSize);
        ResponseWriter = new TerminalResponseWriter(pty);
        Parser = new TerminalParser(terminalResponseHandler: ResponseWriter.Queue, dimensions: dimensions);
    }

    public static TerminalSession FromPtyOptions(IPtyConnection pty, PtyOptions options)
    {
        return new TerminalSession(pty, TerminalDimensions.FromPtyOptions(options), options.App);
    }

    internal async ValueTask<(TerminalReadOutcome Outcome, PtyTermination? Termination)> ReadOrWaitAsync(
        TimeSpan idlePeriod,
        Task<PtyTermination>? terminationTask,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var readTask = GetPendingRead();
        if (readTask.IsCompleted)
        {
            return (await CompleteReadAsync(readTask, cancellationToken), null);
        }

        if (terminationTask is { IsCompleted: true })
        {
            var termination = await terminationTask;
            return (TerminalReadOutcome.Terminated, termination);
        }

        var delayTask = Task.Delay(idlePeriod, cancellationToken);
        var completedTask = terminationTask is not null
            ? await Task.WhenAny(readTask, terminationTask, delayTask)
            : await Task.WhenAny(readTask, delayTask);

        if (completedTask == readTask)
        {
            return (await CompleteReadAsync(readTask, cancellationToken), null);
        }

        if (terminationTask is not null && completedTask == terminationTask)
        {
            var termination = await terminationTask;
            return (TerminalReadOutcome.Terminated, termination);
        }

        await delayTask;
        return (TerminalReadOutcome.Idle, null);
    }

    internal async ValueTask<bool> DrainUntilEndOfStreamAsync(
        TimeSpan maxDrain,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        while (true)
        {
            var remaining = maxDrain - Stopwatch.GetElapsedTime(startTimestamp);
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            var outcome = await ReadOrIdleAsync(remaining, cancellationToken);
            if (outcome == TerminalReadOutcome.EndOfStream)
            {
                return true;
            }

            if (outcome == TerminalReadOutcome.Idle)
            {
                return false;
            }
        }
    }

    internal ValueTask<TerminalReadOutcome> ReadOrIdleAsync(
        TimeSpan idlePeriod,
        CancellationToken cancellationToken) =>
        CompleteReadOrIdleAsync(idlePeriod, cancellationToken);

    private async ValueTask<TerminalReadOutcome> CompleteReadOrIdleAsync(
        TimeSpan idlePeriod,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var readTask = GetPendingRead();
        if (readTask.IsCompleted)
        {
            return await CompleteReadAsync(readTask, cancellationToken);
        }

        var delayTask = Task.Delay(idlePeriod, cancellationToken);
        var completedTask = await Task.WhenAny(readTask, delayTask);
        if (completedTask != readTask)
        {
            await delayTask;
            return TerminalReadOutcome.Idle;
        }

        return await CompleteReadAsync(readTask, cancellationToken);
    }

    internal async Task WaitForIdleAsync(
        TimeSpan maxWait,
        TimeSpan quietPeriod,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - startedAt < maxWait)
        {
            var remaining = maxWait - (DateTimeOffset.UtcNow - startedAt);
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var idlePeriod = remaining < quietPeriod ? remaining : quietPeriod;
            var outcome = await ReadOrIdleAsync(idlePeriod, cancellationToken);
            if (outcome != TerminalReadOutcome.Data)
            {
                break;
            }
        }
    }

    public ValueTask FlushTerminalResponsesAsync(CancellationToken cancellationToken)
    {
        return ResponseWriter.FlushAsync(cancellationToken);
    }

    public async ValueTask WriteInputAsync(string input, CancellationToken cancellationToken = default)
    {
        if (input.Length == 0) return;

        await Pty.WriterStream.WriteAsync(Encoding.UTF8.GetBytes(input), cancellationToken);
        await Pty.WriterStream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Writes encoded input synchronously, then flushes asynchronously. The input span is not
    /// retained after this call returns. Cancellation is checked before writing any bytes.
    /// </summary>
    public Task WriteInputAsync(ReadOnlySpan<byte> input, CancellationToken cancellationToken = default)
    {
        if (input.Length == 0) return Task.CompletedTask;

        cancellationToken.ThrowIfCancellationRequested();
        Pty.WriterStream.Write(input);
        return Pty.WriterStream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Writes input to the PTY in small chunks on a background thread while concurrently draining
    /// <see cref="IPtyConnection.ReaderStream"/> so full-duplex PTYs (such as macOS zsh/bash) cannot
    /// deadlock when commands exceed the kernel input queue (~1 KB).
    /// Returns <see langword="true"/> if the PTY reader reached end-of-stream before writing finished.
    /// </summary>
    internal ValueTask<bool> WriteInputWhileDrainingAsync(
        string input,
        int chunkSize = DefaultWriteChunkSize,
        CancellationToken cancellationToken = default)
    {
        return input.Length == 0
            ? ValueTask.FromResult(false)
            : WriteInputWhileDrainingAsync(Encoding.UTF8.GetBytes(input), chunkSize, cancellationToken);
    }

    /// <summary>
    /// Writes UTF-8/raw bytes to the PTY in small chunks while concurrently draining PTY output.
    /// Returns <see langword="true"/> if the PTY reader reached end-of-stream before writing finished.
    /// </summary>
    private async ValueTask<bool> WriteInputWhileDrainingAsync(
        ReadOnlyMemory<byte> payload,
        int chunkSize = DefaultWriteChunkSize,
        CancellationToken cancellationToken = default)
    {
        if (payload.IsEmpty)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var resolvedChunkSize = chunkSize > 0 ? chunkSize : DefaultWriteChunkSize;
        var writerTask = Task.Run(() => WriteChunks(payload, resolvedChunkSize, cancellationToken), CancellationToken.None);
        lock (_lifecycleLock)
        {
            _pendingWriteTask = writerTask;
        }

        try
        {
            var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var cancelRegistration = cancellationToken.Register(
                static state =>
                {
                    if (state is TaskCompletionSource tcs)
                    {
                        tcs.TrySetResult();
                    }
                },
                cancelTcs);

            var reachedEndOfStream = false;
            while (!writerTask.IsCompleted)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var readTask = GetPendingRead();
                var completedTask = await Task.WhenAny(writerTask, readTask, cancelTcs.Task).ConfigureAwait(false);
                if (completedTask == writerTask || completedTask == cancelTcs.Task)
                {
                    break;
                }

                var outcome = await CompleteReadAsync(readTask, cancellationToken, flushResponses: false).ConfigureAwait(false);
                if (outcome == TerminalReadOutcome.EndOfStream)
                {
                    reachedEndOfStream = true;
                    break;
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                RequestAbort();
                writerTask.Detach(IExceptionHandler.DangerouslyIgnoreAllException);
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (reachedEndOfStream)
            {
                if (!writerTask.IsCompleted)
                {
                    await Task.WhenAny(writerTask, Task.Delay(50, CancellationToken.None)).ConfigureAwait(false);
                }

                if (!writerTask.IsCompleted || writerTask.IsFaulted)
                {
                    writerTask.Detach(IExceptionHandler.DangerouslyIgnoreAllException);
                    return true;
                }
            }

            try
            {
                await writerTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    RequestAbort();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var probeOutcome = await ReadOrIdleAsync(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
                if (probeOutcome == TerminalReadOutcome.EndOfStream ||
                    await TryObserveTerminationAsync(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false) is not null)
                {
                    return true;
                }

                throw;
            }

            await FlushTerminalResponsesAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            if (writerTask.IsCompleted)
            {
                lock (_lifecycleLock)
                {
                    if (ReferenceEquals(_pendingWriteTask, writerTask))
                    {
                        _pendingWriteTask = null;
                    }
                }
            }
        }
    }

    private void WriteChunks(ReadOnlyMemory<byte> payload, int chunkSize, CancellationToken cancellationToken)
    {
        var span = payload.Span;
        for (var offset = 0; offset < span.Length; offset += chunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(chunkSize, span.Length - offset);
            Pty.WriterStream.Write(span.Slice(offset, count));
            Pty.WriterStream.Flush();
        }
    }

    /// <summary>
    /// Requests idempotent, off-thread termination of the PTY process tree when execution is canceled.
    /// </summary>
    internal void RequestAbort()
    {
        lock (_lifecycleLock)
        {
            if (_isDisposing || _abortTask is not null)
            {
                return;
            }

            _abortTask = Task.Run(TerminateProcessTree);
        }
    }

    /// <summary>
    /// Forcefully terminates the PTY process tree via <see cref="IPtyConnection.Kill"/>. Never throws.
    /// </summary>
    public void TerminateProcessTree()
    {
        try
        {
            Pty.Kill();
        }
        catch
        {
            // Ignore errors during forced teardown.
        }
    }

    /// <summary>
    /// Marks the session as disposing and waits up to <paramref name="timeout"/> for any in-flight
    /// abort or chunked write task to unwind before the caller disposes the underlying PTY handles.
    /// </summary>
    internal async Task WaitForPendingOperationsBeforeDisposeAsync(TimeSpan timeout)
    {
        Task? abortTask;
        Task? writeTask;
        lock (_lifecycleLock)
        {
            _isDisposing = true;
            abortTask = _abortTask;
            writeTask = _pendingWriteTask;
            _pendingWriteTask = null;
        }

        if (abortTask is not null)
        {
            try
            {
                await abortTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch
            {
                abortTask.Detach(IExceptionHandler.DangerouslyIgnoreAllException);
            }
        }

        if (writeTask is not null)
        {
            try
            {
                await writeTask.WaitAsync(timeout).ConfigureAwait(false);
            }
            catch
            {
                writeTask.Detach(IExceptionHandler.DangerouslyIgnoreAllException);
            }
        }
    }

    public async ValueTask WritePasteAsync(string text, CancellationToken cancellationToken = default)
    {
        if (text.Length == 0) return;

        cancellationToken.ThrowIfCancellationRequested();
        if (Parser.IsBracketedPasteModeEnabled || _isBracketedPasteInputSupported == true)
        {
            Pty.WriterStream.Write("\e[200~"u8);
            Pty.WriterStream.Write(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace('\r', '\n')));
            await WriteInputAsync("\e[201~"u8, cancellationToken);
            return;
        }

        await WriteInputAsync(text.Replace("\r\n", "\r").Replace('\n', '\r'), cancellationToken);
    }

    public async Task<bool> IsBracketedPasteInputSupportedAsync(ShellType shellType, CancellationToken cancellationToken = default)
    {
        if (Parser.IsBracketedPasteModeEnabled)
        {
            _isBracketedPasteInputSupported = true;
            return true;
        }

        if (_isBracketedPasteInputSupported is { } cached)
        {
            return cached;
        }

        if (shellType is not (ShellType.PowerShell or ShellType.Bash or ShellType.Zsh))
        {
            _isBracketedPasteInputSupported = false;
            return false;
        }

        var supported = await ProbeBracketedPasteInputAsync(shellType, cancellationToken);
        _isBracketedPasteInputSupported = supported;
        return supported;
    }

    public async ValueTask ResizeAsync(TerminalDimensions dimensions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        dimensions = new TerminalDimensions(dimensions.Columns, dimensions.Rows);
        if (dimensions == Dimensions) return;

        Pty.Resize(dimensions.Columns, dimensions.Rows);
        Dimensions = dimensions;
        Parser.Resize(dimensions);

        await FlushTerminalResponsesAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels and drains the pending pipe read before the caller disposes the PTY.
    /// Call only after execution has stopped reading. Idle polling keeps the same read alive;
    /// teardown must interrupt that read instead of closing its native handle underneath it.
    /// </summary>
    public async Task CancelPendingReadAsync()
    {
        var pending = _pendingReadTask;
        var cancellation = _pendingReadCancellation;
        _pendingReadTask = null;
        _pendingReadCancellation = null;
        if (pending is null || cancellation is null)
        {
            return;
        }

        using (cancellation)
        {
            await cancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }
            catch (IOException)
            {
                // Killing the slave can break its pipe before read cancellation wins.
            }
        }
    }

    /// <summary>
    /// Observes a remaining read without waiting for it before Unix PTY disposal. Unix synchronous
    /// file reads cannot be interrupted by a cancellation token once their native read has begun.
    /// Windows callers must use <see cref="CancelPendingReadAsync"/> before closing pipe handles.
    /// </summary>
    public void DiscardPendingRead()
    {
        var pending = _pendingReadTask;
        _pendingReadTask = null;
        _pendingReadCancellation?.Dispose();
        _pendingReadCancellation = null;
        pending?.Detach(IExceptionHandler.DangerouslyIgnoreAllException);
    }

    private Task<int> GetPendingRead()
    {
        if (_pendingReadTask is { } pending)
        {
            return pending;
        }

        _pendingReadCancellation = new CancellationTokenSource();
        return _pendingReadTask = Pty.ReaderStream.ReadAsync(ReadBuffer, _pendingReadCancellation.Token).AsTask();
    }

    internal async ValueTask<PtyTermination?> TryObserveTerminationAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await Pty.WaitForTerminationAsync(linkedCts.Token);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async ValueTask<TerminalReadOutcome> CompleteReadAsync(
        Task<int> readTask,
        CancellationToken cancellationToken,
        bool flushResponses = true)
    {
        try
        {
            var bytesRead = await readTask;
            if (bytesRead == 0)
            {
                Parser.Feed(TextDecoder.Flush());
                if (flushResponses)
                {
                    try
                    {
                        await FlushTerminalResponsesAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        // The slave side already closed; ignore broken pipe errors when flushing trailing responses.
                    }
                }

                return TerminalReadOutcome.EndOfStream;
            }

            BytesRead += bytesRead;
            Parser.Feed(TextDecoder.Decode(ReadBuffer.AsSpan(0, bytesRead)));
            if (flushResponses)
            {
                await FlushTerminalResponsesAsync(cancellationToken);
            }
            return TerminalReadOutcome.Data;
        }
        catch (IOException ex) when (readTask.IsFaulted && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && (ex.HResult & 0xffff) == 5)
        {
            // A Unix PTY master reports EIO rather than a zero-byte read when its slave closes.
            Parser.Feed(TextDecoder.Flush());
            return TerminalReadOutcome.EndOfStream;
        }
        finally
        {
            if (ReferenceEquals(_pendingReadTask, readTask))
            {
                _pendingReadTask = null;
                _pendingReadCancellation?.Dispose();
                _pendingReadCancellation = null;
            }
        }
    }

    private async Task<bool> ProbeBracketedPasteInputAsync(ShellType shellType, CancellationToken cancellationToken)
    {
        var commandFinishedCount = 0;
        var commandReadyAfterFinishCount = 0;

        void HandleMarker(in ShellIntegrationMarker marker)
        {
            switch (marker.Type)
            {
                case ShellIntegrationMarkerType.CommandFinished:
                    commandFinishedCount++;
                    break;
                case ShellIntegrationMarkerType.CommandReady when commandFinishedCount > 0:
                    commandReadyAfterFinishCount++;
                    break;
            }
        }

        var probe = BuildBracketedPasteProbe(shellType);

        Parser.ShellIntegrationMarkerReceived += HandleMarker;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await WriteInputWhileDrainingAsync($"\e[200~{probe}\e[201~\r", cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            using var timeoutCts = new CancellationTokenSource(BracketedPasteProbeTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            var linkedToken = linkedCts.Token;

            try
            {
                while (!linkedToken.IsCancellationRequested)
                {
                    var outcome = await ReadOrIdleAsync(BracketedPasteProbeIdlePeriod, linkedToken);
                    if (outcome == TerminalReadOutcome.EndOfStream)
                    {
                        break;
                    }

                    if (outcome == TerminalReadOutcome.Idle && commandFinishedCount > 0)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            return commandFinishedCount == 1 && commandReadyAfterFinishCount >= 1;
        }
        finally
        {
            Parser.ShellIntegrationMarkerReceived -= HandleMarker;
        }
    }

    private static string BuildBracketedPasteProbe(ShellType shellType)
    {
        var nonce = Guid.NewGuid().ToString("N")[..8];
        return shellType switch
        {
            ShellType.PowerShell => $"[void]\"__EVERYWHERE_BP_PROBE_{nonce}_A\"\n[void]\"__EVERYWHERE_BP_PROBE_{nonce}_B\"",
            ShellType.Bash or ShellType.Zsh => $": __EVERYWHERE_BP_PROBE_{nonce}_A\n: __EVERYWHERE_BP_PROBE_{nonce}_B",
            _ => throw new ArgumentOutOfRangeException(nameof(shellType), shellType, null)
        };
    }
}
