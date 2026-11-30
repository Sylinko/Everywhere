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
                if (spillDirectory is null)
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

                value = new ToolContentResult
                {
                    Blocks = blocks.ToArray(),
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
                    .ConfigureAwait(false) is { } textSpill ?
                    new ToolContentResult { Blocks = [textSpill] } :
                    capturedText,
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
                        .ConfigureAwait(false) is { } jsonSpill ?
                        new ToolContentResult { Blocks = [jsonSpill] } :
                        capturedJson,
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
            using var stream = MemoryMarshal.TryGetArray(data, out var segment) && segment.Array is { } buffer ?
                new MemoryStream(buffer, segment.Offset, segment.Count, writable: false) :
                new MemoryStream(data.ToArray(), writable: false);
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

    private static async ValueTask<ToolContentResult> ApplyFallbackSpillAsync(
        ToolContentResult result,
        string workingDirectory,
        string? functionName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken
    )
    {
        if (result.Blocks.AsValueEnumerable().Any(static block => block is ToolContentBlock.SpillOutput))
        {
            return result;
        }

        var threshold = spillOptions.GetSpillThresholdTokens();
        var totalUtf8Bytes = 0;
        var hasTextBlocks = false;
        foreach (var block in result.Blocks)
        {
            if (block is ToolContentBlock.Text { Value.Length: > 0 } textBlock)
            {
                hasTextBlocks = true;
                totalUtf8Bytes += Encoding.UTF8.GetByteCount(textBlock.Value);
            }
        }

        if (!hasTextBlocks || totalUtf8Bytes <= threshold)
        {
            return result;
        }

        var totalTokens = 0;
        foreach (var block in result.Blocks)
        {
            if (block is ToolContentBlock.Text { Value.Length: > 0 } textBlock)
            {
                totalTokens += TokenHelper.EstimateTokenCount(textBlock.Value);
                if (totalTokens > threshold) break;
            }
        }

        if (totalTokens <= threshold)
        {
            return result;
        }

        var effectiveName = NormalizeSpillToolName(functionName);
        var hasSpilledIndividually = false;
        var updatedBlocks = new List<ToolContentBlock>(result.Blocks.Length);
        foreach (var block in result.Blocks)
        {
            if (block is ToolContentBlock.Text { Value.Length: > 0 } textBlock &&
                await TrySpillTextAsync(
                        textBlock.Value,
                        workingDirectory,
                        effectiveName,
                        spillOptions,
                        cancellationToken)
                    .ConfigureAwait(false) is { } blockSpill)
            {
                hasSpilledIndividually = true;
                updatedBlocks.Add(
                    blockSpill with
                    {
                        ProtocolDetails = textBlock.ProtocolDetails,
                        Properties = textBlock.Properties
                    });
            }
            else
            {
                updatedBlocks.Add(block);
            }
        }

        if (!hasSpilledIndividually)
        {
            // Multiple moderate text blocks summed past the threshold; coalesce them at the first text slot
            // while keeping non-text blocks in their original relative order.
            var combinedText = string.Join("\n", result.Blocks.OfType<ToolContentBlock.Text>().Select(static b => b.Value));
            await using var writer = new ToolOutputWriter(
                workingDirectory,
                $"Output from tool '{effectiveName}'",
                BuildSpillFileName(effectiveName, spillOptions),
                spillOptions);
            writer.Write(combinedText);
            var coalescedBlock = await writer.CompleteBlockAsync(cancellationToken).ConfigureAwait(false);
            updatedBlocks.Clear();
            var hasAddedCoalescedBlock = false;
            foreach (var block in result.Blocks)
            {
                if (block is not ToolContentBlock.Text)
                {
                    updatedBlocks.Add(block);
                }
                else if (!hasAddedCoalescedBlock)
                {
                    updatedBlocks.Add(coalescedBlock);
                    hasAddedCoalescedBlock = true;
                }
            }
        }

        return new ToolContentResult
        {
            Blocks = updatedBlocks.ToArray(),
            StructuredContent = result.StructuredContent,
            IsError = result.IsError,
            ProtocolMetadata = result.ProtocolMetadata
        };
    }

    private static async ValueTask<ToolContentBlock?> TrySpillTextAsync(
        string text,
        string workingDirectory,
        string? functionName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrEmpty(text)) return null;

        var threshold = spillOptions.GetSpillThresholdTokens();
        if (Encoding.UTF8.GetByteCount(text) <= threshold) return null;
        if (TokenHelper.EstimateTokenCount(text) <= threshold) return null;

        var effectiveName = NormalizeSpillToolName(functionName);
        await using var writer = new ToolOutputWriter(
            workingDirectory,
            $"Output from tool '{effectiveName}'",
            BuildSpillFileName(effectiveName, spillOptions),
            spillOptions);
        writer.Write(text);
        return await writer.CompleteBlockAsync(cancellationToken).ConfigureAwait(false);
    }
}
