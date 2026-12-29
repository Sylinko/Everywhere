using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;
using Everywhere.Common;
using Everywhere.Utilities;

namespace Everywhere.Chat.Plugins.BuiltIn.FileSystem;

/// <summary>
/// Handles local text files, including encoding-aware reads and searches.
/// </summary>
public sealed class TextFileHandler : LocalFileHandler
{
    protected override async ValueTask<bool> CanHandleLocalAsync(string path, FileSystemInfo fileSystemInfo, CancellationToken cancellationToken)
    {
        if (fileSystemInfo is DirectoryInfo) return false;
        if (fileSystemInfo is FileInfo { Exists: false }) return true;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, ReadOnlyFileShare);
        return await EncodingDetector.DetectEncodingAsync(stream, cancellationToken: cancellationToken) is not null;
    }

    /// <inheritdoc />
    public override ValueTask<FileReadResult> ReadAsync(FileHandlerContext context, int offset, int limit, CancellationToken cancellationToken)
    {
        return ReadPageAsync(context, offset, limit, 1, int.MaxValue, cancellationToken);
    }

    /// <inheritdoc />
    internal override async ValueTask<FileReadResult> ReadPageAsync(
        FileHandlerContext context,
        int offset,
        int limit,
        int column,
        int maxChars,
        CancellationToken cancellationToken)
    {
        var file = EnsureFile(context);
        if (file.Length > 100L * 1024 * 1024)
        {
            throw new HandledException(
                new NotSupportedException(
                    $"The file '{file.FullName}' is larger than 100 MiB, so the read operation is not supported."),
                new FormattedDynamicLocaleKey(
                    LocaleKey.BuiltInChatPlugin_FileSystem_ReadFile_FileTooLarge_ErrorMessage,
                    100));
        }

        await using var stream = Open(context, FileMode.Open, FileAccess.Read, ReadOnlyFileShare);
        var encoding = await EncodingDetector.DetectEncodingAsync(stream, cancellationToken: cancellationToken) ??
            throw new HandledException(
                new InvalidDataException(
                    $"The file '{context.Path}' is not recognized as a text file, so it cannot be read as text."),
                LocaleKey.BuiltInChatPlugin_FileSystem_ReadFile_BinaryFile_ErrorMessage);

        // Keep a single decoder across blocks. Byte offsets cannot identify UTF-16 columns
        // in a variable-width encoding, even when we only need to skip the prefix.
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        const int blockSize = 8192;
        using var buffer = MemoryPool<char>.Shared.Rent(blockSize);
        var startLine = Math.Max(1, offset);
        var actualLimit = Math.Clamp(limit, 1, 2000);
        var currentLine = 1;
        var charsToSkip = ToZeroBasedOffset(column);
        var remaining = maxChars;
        var items = new List<FileReadResult.Item>();
        var line = new StringBuilder();
        var hasOpenLine = false;
        var shouldSkipLineFeed = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = await reader.ReadAsync(buffer.Memory[..blockSize], cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                if (hasOpenLine) CompleteLine();
                return CreateResult(hasMore: false);
            }

            var block = buffer.Memory.Span[..count];
            while (!block.IsEmpty)
            {
                // Pair CRLF before checking for another line, even if CR ended the last block.
                if (shouldSkipLineFeed)
                {
                    shouldSkipLineFeed = false;
                    if (block[0] == '\n')
                    {
                        block = block[1..];
                        continue;
                    }
                }

                if (items.Count == actualLimit || (remaining == 0 && !hasOpenLine))
                {
                    return CreateResult(hasMore: true);
                }

                var end = block.IndexOfAny('\r', '\n');
                if (currentLine >= startLine)
                {
                    var part = end < 0 ? block : block[..end];
                    var skipped = Math.Min(charsToSkip, part.Length);
                    charsToSkip -= skipped;
                    part = part[skipped..];
                    if (part.Length > remaining)
                    {
                        // Only split a line when it cannot fit on a page by itself. Otherwise
                        // the next page starts with this entire line.
                        if (items.Count > 0) return CreateResult(hasMore: true);

                        line.Append(part[..remaining]);
                        if (char.IsHighSurrogate(line[^1])) line.Length--;
                        items.Add(new FileReadResult.Item(line.ToString(), UnitCount: 0));
                        return CreateResult(hasMore: true);
                    }

                    line.Append(part);
                    remaining -= part.Length;
                }

                if (end < 0)
                {
                    hasOpenLine = true;
                    break;
                }

                CompleteLine();
                shouldSkipLineFeed = block[end] == '\r';
                block = block[(end + 1)..];
            }
        }

        void CompleteLine()
        {
            if (currentLine >= startLine)
            {
                items.Add(new FileReadResult.Item(line.ToString()));
                line.Clear();
                charsToSkip = 0;
            }

            currentLine++;
            hasOpenLine = false;
        }

        FileReadResult CreateResult(bool hasMore)
        {
            return new FileReadResult
            {
                Items = items,
                Offset = startLine,
                FirstColumn = Math.Max(1, column),
                Unit = "line",
                Total = hasMore ? null : currentLine - 1,
                HasMore = hasMore
            };
        }
    }

    public override async ValueTask<FileContentSearchResult> SearchContentAsync(
        FileHandlerContext context,
        Regex searchPattern,
        CancellationToken cancellationToken)
    {
        var file = EnsureFile(context);
        if (file.Length > 10L * 1024 * 1024) return new FileContentSearchResult([], LimitHit: true);

        await using var stream = Open(context, FileMode.Open, FileAccess.Read, ReadOnlyFileShare);
        var encoding = await EncodingDetector.DetectEncodingAsync(stream, cancellationToken: cancellationToken);
        if (encoding is null) return new FileContentSearchResult([]);
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        var content = await reader.ReadToEndAsync(cancellationToken);
        return FindMatches(file.FullName, content, searchPattern, cancellationToken);
    }
}