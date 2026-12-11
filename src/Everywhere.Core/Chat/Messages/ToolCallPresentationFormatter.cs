using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Everywhere.Chat.Plugins;
using Everywhere.Harness;
using Everywhere.Prompting.Documents;

namespace Everywhere.Chat;

/// <summary>
/// Runtime-only formatted input and output details derived lazily for expanded tool-call rows
/// that did not emit custom <see cref="ChatPluginDisplayBlock"/> items.
/// </summary>
public sealed record ChatFunctionFallbackDetails(
    IReadOnlyList<ChatFunctionFallbackCodeBlock> Inputs,
    IReadOnlyList<ChatFunctionFallbackOutputItem> Outputs)
{
    /// <summary>
    /// Gets whether any formatted argument blocks are available to render.
    /// </summary>
    public bool HasInputs => Inputs.Count > 0;

    /// <summary>
    /// Gets whether any formatted output items are available to render.
    /// </summary>
    public bool HasOutputs => Outputs.Count > 0;
}

/// <summary>
/// Represents a bounded code-block payload shown in fallback tool details.
/// </summary>
public sealed record ChatFunctionFallbackCodeBlock(string Code, string Language, bool IsTruncated);

/// <summary>
/// Base type for lazily formatted fallback output items rendered inside <c>ChatFunctionDetailsTemplate</c>.
/// </summary>
public abstract record ChatFunctionFallbackOutputItem;

/// <summary>
/// Represents a text or JSON tool output block rendered with <c>md:CodeBlock</c>.
/// </summary>
public sealed record ChatFunctionFallbackCodeOutputItem(
    string Code,
    string Language,
    bool IsTruncated
) : ChatFunctionFallbackOutputItem;

/// <summary>
/// Represents a group of image attachments returned by a tool call.
/// </summary>
public sealed record ChatFunctionFallbackImagesOutputItem(
    IReadOnlyList<ChatFunctionFallbackImage> Images
) : ChatFunctionFallbackOutputItem;

/// <summary>
/// Represents a group of HTTP(S) URI links returned by a tool call.
/// </summary>
public sealed record ChatFunctionFallbackUrlsOutputItem(
    IReadOnlyList<ChatFunctionFallbackUrl> Urls
) : ChatFunctionFallbackOutputItem;

/// <summary>
/// Describes an image attachment item inside <see cref="ChatFunctionFallbackImagesOutputItem"/>.
/// </summary>
public sealed record ChatFunctionFallbackImage(FileAttachment Attachment, string DisplayName);

/// <summary>
/// Describes a link chip item inside <see cref="ChatFunctionFallbackUrlsOutputItem"/>.
/// </summary>
public sealed record ChatFunctionFallbackUrl(Uri Uri, string DisplayName);

/// <summary>
/// Formats tool-call arguments, outputs, previews, and error summaries for UI presentation
/// without duplicating persisted payloads.
/// </summary>
public static class ToolCallPresentationFormatter
{
    internal const int MaxPreviewLength = 120;
    internal const int MaxErrorSummaryLength = 200;
    internal const int MaxFormattedChars = 8192;

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Determines in O(N calls + M results) without allocating formatted strings whether
    /// fallback details exist for the given call and result records.
    /// </summary>
    public static bool HasFallbackDetails(
        ImmutableArray<ToolCallRecord> calls,
        ImmutableArray<ToolResultRecord> results)
    {
        if (!calls.IsDefaultOrEmpty)
        {
            foreach (var call in calls)
            {
                if (call.Arguments is { Count: > 0 })
                {
                    return true;
                }
            }
        }

        if (!results.IsDefaultOrEmpty)
        {
            foreach (var result in results)
            {
                if (result.Files.Length > 0 || HasRenderableResult(result.Result))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRenderableResult(object? result)
    {
        return result switch
        {
            null => false,
            string text => !string.IsNullOrWhiteSpace(text),
            VisualTextFunctionResult visualText => !string.IsNullOrWhiteSpace(visualText.Content),
            JsonElement json => json.ValueKind != JsonValueKind.Undefined,
            ToolContentResult rich =>
                rich.StructuredContent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } ||
                HasRenderableBlock(rich.Blocks),
            _ => true
        };
    }

    private static bool HasRenderableBlock(ToolContentBlock[] blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ToolContentBlock.Text text when string.IsNullOrWhiteSpace(text.Value):
                case ToolContentBlock.Uri uri when string.IsNullOrWhiteSpace(uri.Address):
                    continue;
                case ToolContentBlock.Json json when json.Value.ValueKind == JsonValueKind.Undefined:
                    continue;
                case ToolContentBlock.File:
                    continue; // Handled via result.Files.Length > 0.
                default:
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Formats tool arguments as bounded indented JSON for approval prompts and expanded input blocks.
    /// </summary>
    public static string? FormatArgumentsJson(IReadOnlyDictionary<string, object?>? arguments, out bool isTruncated)
    {
        isTruncated = false;
        if (arguments is null || arguments.Count == 0)
        {
            return null;
        }

        string rawJson;
        try
        {
            rawJson = JsonSerializer.Serialize(arguments, IndentedJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var fallback = new Dictionary<string, string?>(arguments.Count, StringComparer.Ordinal);
            foreach (var pair in arguments)
            {
                fallback[pair.Key] = pair.Value?.ToString();
            }

            rawJson = JsonSerializer.Serialize(fallback, IndentedJsonOptions);
        }

        return TruncateMultiline(rawJson, MaxFormattedChars, out isTruncated);
    }

    /// <summary>
    /// Builds lazily formatted input and output blocks for <see cref="ChatFunctionState.FallbackDetails"/>.
    /// </summary>
    public static ChatFunctionFallbackDetails? BuildFallbackDetails(
        ImmutableArray<ToolCallRecord> calls,
        ImmutableArray<ToolResultRecord> results)
    {
        var inputs = new List<ChatFunctionFallbackCodeBlock>();
        if (!calls.IsDefaultOrEmpty)
        {
            foreach (var call in calls)
            {
                if (FormatArgumentsJson(call.Arguments, out var isTruncated) is { Length: > 0 } json)
                {
                    inputs.Add(new ChatFunctionFallbackCodeBlock(json, "json", isTruncated));
                }
            }
        }

        var outputs = new List<ChatFunctionFallbackOutputItem>();
        if (!results.IsDefaultOrEmpty)
        {
            foreach (var result in results)
            {
                AppendResultItems(outputs, result);
            }
        }

        return inputs.Count == 0 && outputs.Count == 0
            ? null
            : new ChatFunctionFallbackDetails(inputs, outputs);
    }

    /// <summary>
    /// Extracts a concise single-line localized/direct error key from a <see cref="ToolContentResult"/>
    /// whose <see cref="ToolContentResult.IsError"/> flag is true.
    /// </summary>
    public static IDynamicLocaleKey CreateErrorMessageKey(ToolContentResult errorResult)
    {
        foreach (var block in errorResult.Blocks)
        {
            var candidate = block switch
            {
                ToolContentBlock.Text text => text.Value,
                ToolContentBlock.SpillOutput spill when !string.IsNullOrWhiteSpace(spill.HeadPreview) => spill.HeadPreview,
                ToolContentBlock.Json json => json.Value.GetRawText(),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var summary = NormalizeSingleLine(candidate, MaxErrorSummaryLength);
            if (summary.Length > 0)
            {
                return new DirectLocaleKey(summary);
            }
        }

        if (errorResult.StructuredContent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } structured)
        {
            var summary = NormalizeSingleLine(structured.GetRawText(), MaxErrorSummaryLength);
            if (summary.Length > 0)
            {
                return new DirectLocaleKey(summary);
            }
        }

        return new DynamicLocaleKey(LocaleKey.ChatFunctionDetails_ToolReturnedError);
    }

    /// <summary>
    /// Normalizes arbitrary text into a single line bounded to <paramref name="maxLength"/> characters.
    /// </summary>
    public static string NormalizeSingleLine(string text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        var isPendingSpace = false;
        var hasOverflow = false;

        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (builder.Length > 0)
                {
                    isPendingSpace = true;
                }

                continue;
            }

            if (isPendingSpace)
            {
                if (builder.Length + 1 >= maxLength)
                {
                    hasOverflow = true;
                    break;
                }

                builder.Append(' ');
                isPendingSpace = false;
            }

            if (builder.Length >= maxLength)
            {
                hasOverflow = true;
                break;
            }

            builder.Append(ch);
        }

        if (!hasOverflow)
        {
            return builder.ToString();
        }

        return TruncateSingleLine(builder.ToString(), maxLength, forceEllipsis: true);
    }

    private static void AppendResultItems(List<ChatFunctionFallbackOutputItem> outputs, ToolResultRecord result)
    {
        var pendingImages = new List<ChatFunctionFallbackImage>();
        var pendingUrls = new List<ChatFunctionFallbackUrl>();
        HashSet<int>? emittedFileIndices = null;

        void FlushImages()
        {
            if (pendingImages.Count == 0)
            {
                return;
            }

            outputs.Add(new ChatFunctionFallbackImagesOutputItem([.. pendingImages]));
            pendingImages.Clear();
        }

        void FlushUrls()
        {
            if (pendingUrls.Count == 0)
            {
                return;
            }

            outputs.Add(new ChatFunctionFallbackUrlsOutputItem([.. pendingUrls]));
            pendingUrls.Clear();
        }

        void FlushAttachments()
        {
            FlushImages();
            FlushUrls();
        }

        void AddTextOrJson(string? rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText))
            {
                return;
            }

            FlushAttachments();
            if (TryFormatJsonString(rawText, out var prettyJson, out var isJsonTruncated))
            {
                outputs.Add(new ChatFunctionFallbackCodeOutputItem(prettyJson, "json", isJsonTruncated));
                return;
            }

            var boundedText = TruncateMultiline(rawText.TrimEnd(), MaxFormattedChars, out var isTextTruncated);
            outputs.Add(new ChatFunctionFallbackCodeOutputItem(boundedText, "text", isTextTruncated));
        }

        void AddJsonElement(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Undefined)
            {
                return;
            }

            FlushAttachments();
            var formatted = JsonSerializer.Serialize(element, IndentedJsonOptions);
            var bounded = TruncateMultiline(formatted, MaxFormattedChars, out var isTruncated);
            outputs.Add(new ChatFunctionFallbackCodeOutputItem(bounded, "json", isTruncated));
        }

        void AddAttachment(ChatAttachment attachment)
        {
            if (attachment is FileAttachment fileAttachment && fileAttachment.IsImage)
            {
                FlushUrls();
                pendingImages.Add(new ChatFunctionFallbackImage(fileAttachment, GetAttachmentDisplayName(fileAttachment)));
                return;
            }

            AddTextOrJson(attachment.ToString());
        }

        switch (result.Result)
        {
            case null:
                break;
            case string text:
                AddTextOrJson(text);
                break;
            case PromptNode promptNode:
                AddTextOrJson(promptNode.ToString());
                break;
            case JsonElement json:
                AddJsonElement(json);
                break;
            case VisualTextFunctionResult visualText:
                AddTextOrJson(visualText.Content);
                break;
            case VisualAttachmentFunctionResult visualAttachment:
                AddAttachment(visualAttachment.Content);
                break;
            case ChatAttachment attachment:
                AddAttachment(attachment);
                break;
            case ToolContentResult rich:
            {
                var hasTextOrJsonOutput = false;
                foreach (var block in rich.Blocks)
                {
                    switch (block)
                    {
                        case ToolContentBlock.Text textBlock:
                        {
                            if (!string.IsNullOrWhiteSpace(textBlock.Value))
                            {
                                hasTextOrJsonOutput = true;
                            }

                            AddTextOrJson(textBlock.Value);
                            break;
                        }
                        case ToolContentBlock.Json jsonBlock:
                        {
                            hasTextOrJsonOutput = true;
                            AddJsonElement(jsonBlock.Value);
                            break;
                        }
                        case ToolContentBlock.SpillOutput spillBlock:
                        {
                            hasTextOrJsonOutput = true;
                            AddTextOrJson(ToolOutputWriter.FormatSpillBlock(spillBlock, workingDirectory: null));
                            break;
                        }
                        case ToolContentBlock.Uri uriBlock:
                        {
                            if (Uri.TryCreate(uriBlock.Address, UriKind.Absolute, out var uri) &&
                                uri.Scheme is "http" or "https")
                            {
                                FlushImages();
                                pendingUrls.Add(new ChatFunctionFallbackUrl(uri, uri.Host));
                            }
                            else
                            {
                                AddTextOrJson(uriBlock.Address);
                            }

                            break;
                        }
                        case ToolContentBlock.File fileBlock when (uint)fileBlock.Index < (uint)result.Files.Length:
                        {
                            emittedFileIndices ??= [];
                            emittedFileIndices.Add(fileBlock.Index);
                            AddAttachment(result.Files[fileBlock.Index].Attachment);
                            break;
                        }
                    }
                }

                if (!hasTextOrJsonOutput &&
                    rich.StructuredContent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } structured)
                {
                    AddJsonElement(structured);
                }

                break;
            }
            default:
            {
                try
                {
                    var serialized = JsonSerializer.SerializeToElement(result.Result, result.Result.GetType(), IndentedJsonOptions);
                    if (serialized.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        AddJsonElement(serialized);
                    }
                    else
                    {
                        AddTextOrJson(result.Result.ToString());
                    }
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException)
                {
                    AddTextOrJson(result.Result.ToString());
                }

                break;
            }
        }

        for (var i = 0; i < result.Files.Length; i++)
        {
            if (emittedFileIndices?.Contains(i) is true)
            {
                continue;
            }

            AddAttachment(result.Files[i].Attachment);
        }

        FlushAttachments();
    }

    private static string GetAttachmentDisplayName(FileAttachment attachment)
    {
        var header = attachment.HeaderKey.ToString();
        if (!string.IsNullOrWhiteSpace(header))
        {
            return header;
        }

        return Path.GetFileName(attachment.FilePath);
    }

    private static bool TryFormatJsonString(string text, out string formattedJson, out bool isTruncated)
    {
        formattedJson = string.Empty;
        isTruncated = false;

        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[0] is not ('{' or '['))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var pretty = JsonSerializer.Serialize(document.RootElement, IndentedJsonOptions);
            formattedJson = TruncateMultiline(pretty, MaxFormattedChars, out isTruncated);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string TruncateSingleLine(string text, int maxLength, bool forceEllipsis = false)
    {
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (!forceEllipsis && text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            return "...".Substring(0, maxLength);
        }

        var cut = AdjustSurrogateCut(text, maxLength - 3);
        return string.Concat(text.AsSpan(0, cut), "...");
    }

    private static string TruncateMultiline(string text, int maxChars, out bool isTruncated)
    {
        if (text.Length <= maxChars)
        {
            isTruncated = false;
            return text;
        }

        isTruncated = true;
        var cut = AdjustSurrogateCut(text, maxChars);
        return string.Concat(text.AsSpan(0, cut).TrimEnd(), "\n...");
    }

    private static int AdjustSurrogateCut(string text, int length)
    {
        if (length <= 0)
        {
            return 0;
        }

        if (length >= text.Length)
        {
            return text.Length;
        }

        return char.IsHighSurrogate(text[length - 1]) && char.IsLowSurrogate(text[length])
            ? length - 1
            : length;
    }
}
