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
        List<int>? textBlockIndices = null;
        for (var i = 0; i < result.Blocks.Length; i++)
        {
            if (result.Blocks[i] is ToolContentBlock.Text { Value.Length: > 0 } textBlock)
            {
                (textBlockIndices ??= []).Add(i);
                totalUtf8Bytes += Encoding.UTF8.GetByteCount(textBlock.Value);
            }
        }

        if (textBlockIndices is null || totalUtf8Bytes <= threshold)
        {
            return result;
        }

        var textEntries = new (int BlockIndex, int Tokens)[textBlockIndices.Count];
        var totalTokens = 0;
        for (var i = 0; i < textBlockIndices.Count; i++)
        {
            var blockIndex = textBlockIndices[i];
            var textBlock = (ToolContentBlock.Text)result.Blocks[blockIndex];
            var tokens = TokenHelper.EstimateTokenCount(textBlock.Value);
            textEntries[i] = (blockIndex, tokens);
            totalTokens += tokens;
        }

        if (totalTokens <= threshold)
        {
            return result;
        }

        // Allocate the aggregate inline token budget via water-filling: keep small blocks intact first
        // and divide remaining budget evenly among larger blocks, preserving original block order and metadata.
        Array.Sort(textEntries, static (left, right) => left.Tokens.CompareTo(right.Tokens));
        var remainingBudget = Math.Max(1, spillOptions.MaxInlineTokens);
        var perBlockBudget = 1;
        var spillStartIndex = textEntries.Length;
        for (var i = 0; i < textEntries.Length; i++)
        {
            var remainingCount = textEntries.Length - i;
            var fairShare = remainingBudget / remainingCount;
            if (textEntries[i].Tokens <= fairShare)
            {
                remainingBudget -= textEntries[i].Tokens;
                continue;
            }

            perBlockBudget = Math.Max(1, fairShare);
            spillStartIndex = i;
            break;
        }

        if (spillStartIndex >= textEntries.Length)
        {
            return result;
        }

        var effectiveName = NormalizeSpillToolName(functionName);
        var perBlockOptions = spillOptions with { MaxInlineTokens = perBlockBudget, SpillThresholdTokens = perBlockBudget };
        var updatedBlocks = (ToolContentBlock[])result.Blocks.Clone();
        var hasSpilledAny = false;
        for (var i = spillStartIndex; i < textEntries.Length; i++)
        {
            var (blockIndex, tokens) = textEntries[i];
            if (tokens <= perBlockBudget)
            {
                continue;
            }

            var textBlock = (ToolContentBlock.Text)updatedBlocks[blockIndex];
            var spilledBlock = await SpillTextCoreAsync(
                    textBlock.Value,
                    workingDirectory,
                    effectiveName,
                    perBlockOptions,
                    cancellationToken)
                .ConfigureAwait(false);
            if (spilledBlock is ToolContentBlock.SpillOutput)
            {
                hasSpilledAny = true;
                updatedBlocks[blockIndex] = spilledBlock with
                {
                    ProtocolDetails = textBlock.ProtocolDetails,
                    Properties = textBlock.Properties
                };
            }
        }

        if (!hasSpilledAny)
        {
            return result;
        }

        return new ToolContentResult
        {
            Blocks = updatedBlocks,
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

        return await SpillTextCoreAsync(
                text,
                workingDirectory,
                NormalizeSpillToolName(functionName),
                spillOptions,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<ToolContentBlock> SpillTextCoreAsync(
        string text,
        string workingDirectory,
        string effectiveName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken
    )
    {
        await using var writer = new ToolOutputWriter(
            workingDirectory,
            $"Output from tool '{effectiveName}'",
            BuildSpillFileName(effectiveName, spillOptions),
            spillOptions);
        writer.Write(text);
        return await writer.CompleteBlockAsync(cancellationToken).ConfigureAwait(false);
    }
}
