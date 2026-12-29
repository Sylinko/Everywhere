using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Everywhere.Chat;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using Everywhere.Serialization;
using Everywhere.Storage;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Protocol;

namespace Everywhere.Harness;

/// <summary>
/// Converts a completed tool invocation result into durable application types before persistence.
/// </summary>
public static class ToolResultCapture
{
    /// <summary>
    /// Captures and normalizes a <see cref="ToolResultRecord"/>, storing any inline binary blobs and spilling
    /// unexpectedly oversized textual results into the workspace <c>.outputs</c> directory.
    /// </summary>
    public static async ValueTask<ToolResultRecord> CaptureAsync(
        ToolResultRecord result,
        IBlobStorage storage,
        CancellationToken cancellationToken,
        string? workingDirectory = null,
        ToolOutputSpillOptions? spillOptions = null
    )
    {
        var effectiveSpillOptions = spillOptions ?? ToolOutputSpillOptions.Default;
        var spillDirectory = !effectiveSpillOptions.IsUnlimited && !string.IsNullOrWhiteSpace(workingDirectory) ? workingDirectory : null;
        var files = default(List<ToolResultFile>);
        object? value;
        switch (result.Result)
        {
            case null or ChatFunctionResult or ChatAttachment:
            {
                return result;
            }
            case PromptNode promptNode:
            {
                if (spillDirectory is null)
                {
                    return result;
                }

                var spilled = await TrySpillTextAsync(
                        promptNode.ToString(),
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                return spilled is null ? result : result with { Result = new ToolContentResult { Blocks = [spilled] } };
            }
            case string text:
            {
                if (spillDirectory is null)
                {
                    return result;
                }

                var spilled = await TrySpillTextAsync(
                        text,
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                return spilled is null ? result : result with { Result = new ToolContentResult { Blocks = [spilled] } };
            }
            case ToolContentResult rich:
            {
                // Explicit writers have already captured these outputs. Only the batch-level
                // pass may need to shorten their previews once other results are known.
                if (spillDirectory is null || rich.Blocks.AsValueEnumerable().Any(static block => block is ToolContentBlock.SpillOutput))
                {
                    return result;
                }

                var spilledResult = await ApplyFallbackSpillAsync(
                        rich,
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken)
                    .ConfigureAwait(false);
                return ReferenceEquals(spilledResult, rich) ? result : result with { Result = spilledResult };
            }
            case JsonElement json when json.ValueKind != JsonValueKind.Undefined:
            {
                value = json.Clone();
                break;
            }
            case bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal:
            case JsonNode:
            {
                value = JsonSerializer.SerializeToElement(result.Result, result.Result.GetType());
                break;
            }
            case CallToolResult
            {
                Content: [TextContentBlock { Meta: null, Annotations: null } text],
                IsError: null,
                StructuredContent: null,
                Meta: null
            }:
            {
                value = text.Text;
                break;
            }
            case CallToolResult mcp:
            {
                var blocks = new List<ToolContentBlock>(mcp.Content.Count);
                foreach (var block in mcp.Content)
                {
                    blocks.Add(await CaptureMcpBlockAsync(block));
                }

                // Only project structuredContent as a fallback when content carries no text blocks,
                // avoiding duplicate tokens on standard MCP tools that mirror JSON in TextContent.
                if (!blocks.AsValueEnumerable().Any(static block => block is ToolContentBlock.Text) &&
                    mcp.StructuredContent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } structured)
                {
                    blocks.Add(new ToolContentBlock.Text(structured.GetRawText()));
                }

                value = new ToolContentResult
                {
                    Blocks = [.. blocks],
                    IsError = mcp.IsError,
                    StructuredContent = mcp.StructuredContent?.Clone(),
                    ProtocolMetadata = ToElement(mcp.Meta)
                };
                break;
            }
            case TextContent { AdditionalProperties: null, Annotations: null } text:
            {
                value = text.Text;
                break;
            }
            case AIContent content:
            {
                value = new ToolContentResult { Blocks = [await CaptureBlockAsync(content)] };
                break;
            }
            case IReadOnlyList<AIContent> contents:
            {
                var items = new ToolContentBlock[contents.Count];
                for (var i = 0; i < contents.Count; i++)
                {
                    items[i] = await CaptureBlockAsync(contents[i]);
                }

                value = new ToolContentResult { Blocks = items };
                break;
            }
            default:
            {
                // Structured POCO or dictionary returns (e.g. ask_user_question dictionary) serialize cleanly to JsonElement.
                value = JsonSerializer.SerializeToElement(result.Result, result.Result.GetType(), AIJsonUtilities.DefaultOptions);
                break;
            }
        }

        if (spillDirectory is not null)
        {
            value = value switch
            {
                string capturedText => await TrySpillTextAsync(
                        capturedText,
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken)
                    .ConfigureAwait(false) is { } textSpill
                    ? new ToolContentResult { Blocks = [textSpill] }
                    : capturedText,
                ToolContentResult capturedRich => await ApplyFallbackSpillAsync(
                        capturedRich,
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken)
                    .ConfigureAwait(false),
                JsonElement capturedJson when capturedJson.ValueKind != JsonValueKind.Undefined =>
                    await TrySpillTextAsync(
                            capturedJson.GetRawText(),
                            spillDirectory,
                            result.FunctionName,
                            effectiveSpillOptions,
                            cancellationToken)
                        .ConfigureAwait(false) is { } jsonSpill
                        ? new ToolContentResult { Blocks = [jsonSpill] }
                        : capturedJson,
                _ => value
            };
        }

        return result with { Result = value, Files = files?.ToArray() ?? [] };

        async ValueTask<ToolContentBlock> CaptureMcpBlockAsync(ContentBlock block)
        {
            var details = new JsonObject();
            if (block.Meta is not null) details["_meta"] = block.Meta.DeepClone();
            if (block.Annotations is not null) details["annotations"] = JsonSerializer.SerializeToNode(block.Annotations);

            ToolContentBlock captured;
            switch (block)
            {
                case TextContentBlock text:
                {
                    captured = new ToolContentBlock.Text(text.Text);
                    break;
                }
                case ImageContentBlock image:
                {
                    captured = await StoreFileAsync(image.DecodedData, image.MimeType);
                    break;
                }
                case AudioContentBlock audio:
                {
                    captured = await StoreFileAsync(audio.DecodedData, audio.MimeType);
                    break;
                }
                case EmbeddedResourceBlock { Resource: BlobResourceContents resource }:
                {
                    details["resourceUri"] = resource.Uri;
                    if (resource.Meta is not null) details["resourceMeta"] = resource.Meta.DeepClone();
                    captured = await StoreFileAsync(resource.DecodedData, resource.MimeType ?? "application/octet-stream");
                    break;
                }
                case ResourceLinkBlock link:
                {
                    captured = new ToolContentBlock.Uri(link.Uri, link.MimeType);
                    var linkDetails = JsonSerializer.SerializeToNode<ContentBlock>(link) as JsonObject
                        ?? throw new JsonException("Missing MCP resource link.");
                    linkDetails.Remove("uri");
                    linkDetails.Remove("mimeType");
                    return captured with { ProtocolDetails = ToElement(linkDetails) };
                }
                case EmbeddedResourceBlock { Resource: TextResourceContents resource }:
                {
                    details["resourceUri"] = resource.Uri;
                    details["resourceMimeType"] = resource.MimeType;
                    if (resource.Meta is not null) details["resourceMeta"] = resource.Meta.DeepClone();
                    captured = new ToolContentBlock.Text(resource.Text);
                    break;
                }
                default:
                {
                    throw new NotSupportedException($"MCP block '{block.Type}' has no registered representation.");
                }
            }

            return details.Count == 0 ? captured : captured with { ProtocolDetails = ToElement(details) };
        }

        async ValueTask<ToolContentBlock> CaptureBlockAsync(AIContent block)
        {
            var properties = MetadataDictionaryMessagePackFormatter.CaptureProperties(block.AdditionalProperties);
            ToolContentBlock captured = block switch
            {
                TextContent text => new ToolContentBlock.Text(text.Text),
                UriContent uri => new ToolContentBlock.Uri(uri.Uri.OriginalString, uri.MediaType),
                DataContent data => await StoreFileAsync(data.Data, data.MediaType),
                _ => throw new NotSupportedException($"Tool content '{block.GetType().Name}' has no registered representation.")
            };
            var details = block is DataContent { Name: { } name } ? ToElement(new JsonObject { ["name"] = name }) : null;
            return captured with { Properties = properties, ProtocolDetails = details };
        }

        async ValueTask<ToolContentBlock.File> StoreFileAsync(ReadOnlyMemory<byte> data, string mediaType)
        {
            using var stream = MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is { } buffer
                ? new MemoryStream(buffer, segment.Offset, segment.Count, writable: false)
                : new MemoryStream(data.ToArray(), writable: false);
            var blob = await storage.StorageBlobAsync(stream, mediaType, cancellationToken: cancellationToken);
            files ??= [];
            var index = files.FindIndex(file => file.Sha256 == blob.Sha256 && file.MimeType == mediaType);
            if (index >= 0) return new ToolContentBlock.File(index);

            var file = new ToolResultFile(blob.Sha256, mediaType)
            {
                Attachment =
                {
                    FilePath = blob.LocalPath,
                },
            };
            files.Add(file);
            return new ToolContentBlock.File(files.Count - 1);
        }
    }

    private static JsonElement? ToElement(JsonNode? node) =>
        node is null ? null : JsonSerializer.SerializeToElement(node);

    private static string NormalizeSpillToolName(string? functionName)
    {
        return string.IsNullOrWhiteSpace(functionName) ? "tool" : functionName;
    }

    private static string BuildSpillFileName(string effectiveName, ToolOutputSpillOptions spillOptions)
    {
        return $"{effectiveName}{spillOptions.GetNormalizedFileExtension()}";
    }

    internal static int CountTextTokens(ToolContentResult result, string workingDirectory)
    {
        return TokenHelper.EstimateTokenCount(GetTextProjection(result, workingDirectory));
    }

    private static string GetTextProjection(ToolContentResult result, string workingDirectory)
    {
        // Match the text-only connector, including resource links, JSON and separators.
        // Images remain in the result and are not charged as base64 text.
        return result.Blocks is [ToolContentBlock.Text single]
            ? single.Value
            : result.FormatNotificationText([], workingDirectory);
    }

    internal static async ValueTask<ToolContentResult> ApplyFallbackSpillAsync(
        ToolContentResult result,
        string workingDirectory,
        string? functionName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken)
    {
        if (spillOptions.IsUnlimited) return result;

        var budget = spillOptions.MaxInlineTokens;
        if (result.Blocks is [ToolContentBlock.SpillOutput existing])
        {
            // In particular, never write a second file from a terminal log's tail.
            return WithBlocks(result, [ToolOutputWriter.FitPreview(existing, workingDirectory, budget)]);
        }

        if (result.Blocks.Any(static block => block is ToolContentBlock.SpillOutput))
        {
            return FitMixedPreview(result, workingDirectory, budget);
        }

        // A later batch allocation may shorten even a link that fits now. Save the
        // complete text projection once, not just the blocks shortened on this pass.
        var combined = GetTextProjection(result, workingDirectory);
        var block = await TrySpillTextAsync(combined, workingDirectory, functionName, spillOptions, cancellationToken)
            .ConfigureAwait(false);
        if (block is null) return result;

        if (result.Blocks.All(static item => item is ToolContentBlock.Text { ProtocolDetails: null, Properties: null }))
        {
            return WithBlocks(result, [block]);
        }

        if (result.Blocks.Count(static item => item is not ToolContentBlock.File) == 1)
        {
            var index = Array.FindIndex(result.Blocks, static item => item is not ToolContentBlock.File);
            var source = result.Blocks[index];
            var updated = (ToolContentBlock[])result.Blocks.Clone();
            updated[index] = block with { ProtocolDetails = source.ProtocolDetails, Properties = source.Properties };
            return WithBlocks(result, updated);
        }

        // Keep each annotated block in its original slot beside its image. The shared
        // reference describes the whole text, not any one block's preview.
        ToolContentBlock notice = block is ToolContentBlock.SpillOutput spill
            ? spill with { HeadPreview = string.Empty, TailPreview = string.Empty }
            : new ToolContentBlock.Text("[Output truncated: file write failed.]");
        return FitMixedPreview(WithBlocks(result, [notice, .. MergePlainText(result.Blocks)]), workingDirectory, budget);
    }

    // Preview adjacent plain lines as one passage without crossing image or metadata boundaries.
    // Giving each search hit a token or two would turn the entire preview into ellipses.
    private static IEnumerable<ToolContentBlock> MergePlainText(ToolContentBlock[] blocks)
    {
        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is not ToolContentBlock.Text { ProtocolDetails: null, Properties: null } first)
            {
                yield return blocks[i];
                continue;
            }

            var passage = default(StringBuilder);
            while (i + 1 < blocks.Length && blocks[i + 1] is ToolContentBlock.Text { ProtocolDetails: null, Properties: null } next)
            {
                passage ??= new StringBuilder(first.Value);
                passage.Append('\n').Append(next.Value);
                i++;
            }

            yield return passage is null ? first : new ToolContentBlock.Text(passage.ToString());
        }
    }

    private static ToolContentResult WithBlocks(ToolContentResult result, ToolContentBlock[] blocks)
    {
        return new ToolContentResult
        {
            Blocks = blocks,
            StructuredContent = result.StructuredContent,
            IsError = result.IsError,
            ProtocolMetadata = result.ProtocolMetadata
        };
    }

    private static ToolContentResult FitMixedPreview(ToolContentResult result, string directory, int budget)
    {
        var excess = CountTextTokens(result, directory) - budget;
        if (excess <= 0) return result;

        var blocks = result.Blocks;
        var bodies = blocks.Select(block => block switch
        {
            ToolContentBlock.Text text => text.Value,
            ToolContentBlock.Uri uri => uri.Address,
            ToolContentBlock.Json json => json.Value.GetRawText(),
            ToolContentBlock.SpillOutput spill when spill.HeadPreview.Length > 0 || spill.TailPreview.Length > 0 =>
                ToolOutputWriter.FormatSpillBlock(spill, directory),
            _ => string.Empty
        }).ToArray();

        // Reserve image links when possible: unlike a text link, a shortened address
        // can no longer be sent as an image to a multimodal connector.
        var lengths = bodies.Select(static body => TokenHelper.EstimateTokenCount(body)).ToArray();
        var remaining = lengths.Sum();
        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is not ToolContentBlock.Uri uri ||
                uri.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true ||
                remaining - lengths[i] < excess)
            {
                continue;
            }

            remaining -= lengths[i];
            lengths[i] = 0;
        }

        // Keep intact blocks typed. Only shortened slots become text, never a
        // malformed URI or JSON value. Remeasure after token boundaries move.
        var preview = result;
        while (remaining > 0 && excess > 0)
        {
            remaining = Math.Max(0, remaining - excess);
            var allocations = ToolOutputBudget.Allocate(lengths, remaining);
            var updated = (ToolContentBlock[])blocks.Clone();
            for (var i = 0; i < blocks.Length; i++)
            {
                var tokens = allocations[i];
                if (tokens >= lengths[i]) continue;

                updated[i] = blocks[i] is ToolContentBlock.SpillOutput spill
                    ? ToolOutputWriter.FitPreview(spill, directory, tokens)
                    : new ToolContentBlock.Text(ShortenText(bodies[i], tokens))
                    {
                        ProtocolDetails = blocks[i].ProtocolDetails,
                        Properties = blocks[i].Properties
                    };
            }

            preview = WithBlocks(result, updated);
            excess = CountTextTokens(preview, directory) - budget;
        }

        return preview;
    }

    // The shared file reference or notification already explains how to recover
    // omitted text. Only shorten slots that exceeded their allocation.
    internal static string ShortenText(string text, int tokens)
    {
        if (tokens <= 0) return string.Empty;

        const string marker = "…";
        var remaining = tokens - TokenHelper.EstimateTokenCount(marker);
        var head = TokenHelper.TakeHeadTokens(text, remaining / 2);
        var tail = TokenHelper.TakeTailTokens(text, remaining - remaining / 2);
        return head + marker + tail;
    }

    internal static async ValueTask<ToolContentBlock?> TrySpillTextAsync(
        string text,
        string workingDirectory,
        string? functionName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(text) || spillOptions.IsUnlimited) return null;

        var threshold = spillOptions.GetSpillThresholdTokens();
        if (Encoding.UTF8.GetByteCount(text) <= threshold) return null;

        var tokens = TokenHelper.EstimateTokenCount(text);
        if (tokens <= threshold) return null;

        var effectiveName = NormalizeSpillToolName(functionName);
        await using var writer = new ToolOutputWriter(
            workingDirectory,
            $"Output from tool '{effectiveName}'",
            BuildSpillFileName(effectiveName, spillOptions),
            spillOptions);
        if (!writer.CanShortenResult(tokens)) return null;

        writer.Write(text);
        return await writer.CompleteBlockAsync(cancellationToken).ConfigureAwait(false);
    }
}
