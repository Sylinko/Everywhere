using System.Text.Json;
using Everywhere.Chat;
using Everywhere.Prompting;
using MessagePack;
using Microsoft.Extensions.AI;

namespace Everywhere.Harness;

/// <summary>
/// The ordered, replayable output of a tool. Protocol envelopes are consumed at capture time.
/// </summary>
[MessagePackObject(AllowPrivate = true)]
public sealed partial class ToolContentResult
{
    internal const string ErrorNotice = "The tool reported an error.";

    [Key(0)]
    public required ToolContentBlock[] Blocks { get; init; }

    // Old clients also stored the serialized JSON at key 1. Keep it only when a
    // blank caption left that field as the sole readable result. Key 3 is retired.
    [Key(1)]
    private string? LegacyStructuredContent
    {
        get => null;
        init
        {
            if (string.IsNullOrWhiteSpace(value) || value == "null" || HasBody(Blocks)) return;

            Blocks = [.. Blocks, new ToolContentBlock.Text(TokenHelper.Omit(value))];
        }
    }

    [Key(2)]
    public bool? IsError { get; init; }

    internal static bool HasBody(IEnumerable<ToolContentBlock> blocks)
    {
        return blocks.Any(static block => block is ToolContentBlock.Json or ToolContentBlock.SpillOutput ||
            block is ToolContentBlock.Text text && !string.IsNullOrWhiteSpace(text.Value));
    }

    internal static ToolContentResult PartialText(string text)
    {
        return new ToolContentResult
        {
            Blocks = [new ToolContentBlock.Text(text)],
            IsError = true
        };
    }

    /// <summary>
    /// Renders public content for export without exposing protocol details or local paths.
    /// </summary>
    public string GetPublicText(IReadOnlyList<ToolResultFile> files)
    {
        return FormatBlocks(files, includeErrorNotice: true, workingDirectory: null);
    }

    /// <summary>
    /// Renders content blocks for background job notifications without an appended export notice.
    /// </summary>
    public string FormatNotificationText(IReadOnlyList<ToolResultFile> files, string? workingDirectory = null)
    {
        return FormatBlocks(files, includeErrorNotice: false, workingDirectory: workingDirectory);
    }

    // Local output files and live job lookups can expose paths. Portable history
    // and exports keep only the file manifest and resolve it on the receiving device.
    internal string FormatLocalText(ToolResultRecord record, string workingDirectory)
    {
        if (!record.IsMcp || record.Files.Length == 0) return FormatNotificationText(record.Files, workingDirectory);

        return ProjectBlocks(record, workingDirectory).AsValueEnumerable().Select(static block => block.Text).JoinToString('\n');
    }

    // Measuring and replaying an MCP result only need its references, never image bytes.
    internal IEnumerable<ModelBlock> ProjectBlocks(ToolResultRecord? record, string? workingDirectory)
    {
        var files = record?.Files ?? [];
        var isMcp = record?.IsMcp is true;
        foreach (var block in Blocks)
        {
            if (block is ToolContentBlock.File file)
            {
                if ((uint)file.Index >= (uint)files.Length) continue;

                var attachment = files[file.Index].Attachment;
                if (!attachment.IsImage)
                {
                    yield return new ModelBlock($"Tool attachment: {attachment.MimeType}");
                    continue;
                }

                var fallback = string.IsNullOrEmpty(attachment.FilePath)
                    ? "Tool image unavailable on this device."
                    : isMcp
                        ? $"Image ({attachment.MimeType}, view_image): {attachment.FilePath}"
                        : "Tool image omitted.";
                yield return new ModelBlock(fallback, Image: attachment);
                continue;
            }

            if (FormatText(block, workingDirectory) is not { Length: > 0 } text) continue;

            if (block is ToolContentBlock.Uri uri)
            {
                yield return new ModelBlock(text, RemoteImage: TryCreateRemoteImage(uri));
                continue;
            }

            yield return new ModelBlock(text);
        }
    }

    private static UriContent? TryCreateRemoteImage(ToolContentBlock.Uri uri)
    {
        if (uri.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
            !Uri.TryCreate(uri.Address, UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        try
        {
            return new UriContent(address, uri.MediaType);
        }
        catch (ArgumentException)
        {
            // MCP can supply a media type rejected by UriContent. Keep the link as text
            // when measuring pending results and when replaying already stored ones.
            return null;
        }
    }

    private static string? FormatText(ToolContentBlock block, string? workingDirectory)
    {
        return block switch
        {
            ToolContentBlock.Text text => text.Value,
            ToolContentBlock.Uri uri => uri.Address,
            ToolContentBlock.Json json => json.Value.GetRawText(),
            ToolContentBlock.SpillOutput spill => ToolOutputWriter.FormatSpillBlock(spill, workingDirectory),
            _ => null
        };
    }

    private string FormatBlocks(IReadOnlyList<ToolResultFile> files, bool includeErrorNotice, string? workingDirectory)
    {
        var lines = new List<string>();
        foreach (var block in Blocks)
        {
            if (block is ToolContentBlock.File file && (uint)file.Index < (uint)files.Count)
            {
                lines.Add($"[Attachment: {files[file.Index].MimeType}]");
            }
            else if (FormatText(block, workingDirectory) is { } text)
            {
                lines.Add(text);
            }
        }

        if (includeErrorNotice && IsError is true)
        {
            lines.Add(ErrorNotice);
        }

        return string.Join("\n", lines);
    }

    internal readonly record struct ModelBlock(
        string Text,
        FileAttachment? Image = null,
        UriContent? RemoteImage = null
    );
}

/// <summary>
/// Permanent content block identifiers within a rich tool result.
/// </summary>
public enum ToolContentBlockKind
{
    Text = 0,
    File = 1,
    Uri = 2,
    Json = 3,
    SpillOutput = 4
}

/// <summary>
/// Represents a numbered block within a <see cref="ToolContentResult"/>.
/// Binary content indexes the enclosing result's file manifest.
/// </summary>
[MessagePackFormatter(typeof(Serialization.ToolContentBlockFormatter))]
public abstract record ToolContentBlock
{
    public sealed record Text(string Value) : ToolContentBlock;

    public sealed record File(int Index) : ToolContentBlock;

    public sealed record Uri(string Address, string? MediaType) : ToolContentBlock;

    public sealed record Json(JsonElement Value) : ToolContentBlock;

    public sealed record SpillOutput(
        string RelativePath,
        string Description,
        string HeadPreview,
        string TailPreview,
        long TotalBytes,
        long TotalChars,
        ToolOutputRetentionMode RetentionMode
    ) : ToolContentBlock;
}
