using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Everywhere.Chat;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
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
            case string or PromptNode or ToolContentResult:
            {
                value = result.Result;
                break;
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
            case CallToolResult { Content: [TextContentBlock text], IsError: null } when !string.IsNullOrWhiteSpace(text.Text):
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
                if (!ToolContentResult.HasBody(blocks) &&
                    mcp.StructuredContent is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } structured)
                {
                    blocks.Add(new ToolContentBlock.Text(structured.GetRawText()));
                }

                value = new ToolContentResult
                {
                    Blocks = [.. blocks],
                    IsError = mcp.IsError
                };
                break;
            }
            case TextContent text:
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

        if (files is not null)
        {
            result = result with { Files = [.. files] };
        }

        if (spillDirectory is not null && value is ToolContentResult rich)
        {
            // A streaming writer already finalized its preview. Only a smaller
            // batch share may shorten it, without writing another file.
            if (!rich.Blocks.Any(static block => block is ToolContentBlock.SpillOutput))
            {
                value = await ApplyFallbackSpillAsync(
                        rich,
                        spillDirectory,
                        result.FunctionName,
                        effectiveSpillOptions,
                        cancellationToken,
                        result)
                    .ConfigureAwait(false);
            }
        }
        else if (spillDirectory is not null)
        {
            var text = value is JsonElement json ? json.GetRawText() : value.ToString() ?? string.Empty;
            var spilled = await TrySpillTextAsync(text, spillDirectory, result.FunctionName, effectiveSpillOptions, cancellationToken)
                .ConfigureAwait(false);
            if (spilled is not null)
            {
                value = new ToolContentResult { Blocks = [spilled] };
            }
        }

        return result with { Result = value };

        async ValueTask<ToolContentBlock> CaptureMcpBlockAsync(ContentBlock block)
        {
            return block switch
            {
                TextContentBlock text => new ToolContentBlock.Text(text.Text),
                ImageContentBlock image => await StoreFileAsync(image.DecodedData, image.MimeType),
                AudioContentBlock audio => await StoreFileAsync(audio.DecodedData, audio.MimeType),
                EmbeddedResourceBlock { Resource: BlobResourceContents resource } =>
                    await StoreFileAsync(resource.DecodedData, resource.MimeType ?? "application/octet-stream"),
                EmbeddedResourceBlock { Resource: TextResourceContents resource } => new ToolContentBlock.Text(resource.Text),
                ResourceLinkBlock link => new ToolContentBlock.Uri(link.Uri, link.MimeType),
                _ => throw new NotSupportedException($"MCP block '{block.Type}' has no registered representation.")
            };
        }

        async ValueTask<ToolContentBlock> CaptureBlockAsync(AIContent block)
        {
            return block switch
            {
                TextContent text => new ToolContentBlock.Text(text.Text),
                UriContent uri => new ToolContentBlock.Uri(uri.Uri.OriginalString, uri.MediaType),
                DataContent data => await StoreFileAsync(data.Data, data.MediaType),
                _ => throw new NotSupportedException($"Tool content '{block.GetType().Name}' has no registered representation.")
            };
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

    internal static int CountTextTokens(
        ToolContentResult result,
        string workingDirectory,
        ToolResultRecord? record = null,
        Func<string, string>? project = null)
    {
        if (result is { Blocks: [ToolContentBlock.Text single], IsError: not true })
        {
            return TokenHelper.EstimateTokenCount(project?.Invoke(single.Value) ?? single.Value);
        }

        // Block-capable connectors tokenize each caption separately, even without
        // images. Other connectors join the same text with newlines. Either can cost
        // more, and an image can fall back to text on a later request.
        var parts = new List<string>(result.Blocks.Length + (result.IsError is true ? 1 : 0));
        var separate = 0;
        foreach (var block in result.ProjectBlocks(record, workingDirectory))
        {
            var text = project?.Invoke(block.Text) ?? block.Text;
            parts.Add(text);
            separate = checked(separate + TokenHelper.EstimateTokenCount(text));
        }

        if (result.IsError is true)
        {
            parts.Add(ToolContentResult.ErrorNotice);
        }
        else if (parts.Count <= 1)
        {
            return separate;
        }

        return Math.Max(separate, TokenHelper.EstimateTokenCount(string.Join('\n', parts)));
    }

    internal static async ValueTask<ToolContentResult> ApplyFallbackSpillAsync(
        ToolContentResult result,
        string workingDirectory,
        string? functionName,
        ToolOutputSpillOptions spillOptions,
        CancellationToken cancellationToken,
        ToolResultRecord? record = null)
    {
        if (spillOptions.IsUnlimited) return result;

        var budget = spillOptions.MaxInlineTokens;
        if (result.Blocks.Any(static block => block is ToolContentBlock.SpillOutput))
        {
            return FitPreview(result, workingDirectory, budget, record);
        }

        var threshold = spillOptions.GetSpillThresholdTokens();
        var tokens = CountTextTokens(result, workingDirectory, record);
        if (tokens <= threshold) return result;

        // Coalescing adjacent passages can make the result fit without a file.
        // Never move text across an image.
        var merged = MergePlainText(result);
        if (!ReferenceEquals(merged, result))
        {
            result = merged;
            tokens = CountTextTokens(result, workingDirectory, record);
            if (tokens <= threshold) return result;
        }

        // A later batch allocation may shorten even a link that fits now. Save the
        // complete text projection once, not just the blocks shortened on this pass.
        var localReferences = record is { IsMcp: true, Files.Length: > 0 } ? record : null;
        var combined = localReferences is not null
            ? result.FormatLocalText(localReferences, workingDirectory)
            : result.FormatNotificationText([], workingDirectory);
        if (combined.Length == 0) return result;

        var block = await ToolOutputWriter.SpillResultAsync(
                combined,
                tokens,
                workingDirectory,
                functionName,
                spillOptions,
                cancellationToken)
            .ConfigureAwait(false);
        if (block is null) return result;

        // A local attachment path belongs in the output file, not in a durable preview.
        if (localReferences is null && result.Blocks.Count(static item => item is not ToolContentBlock.File) == 1)
        {
            var index = Array.FindIndex(result.Blocks, static item => item is not ToolContentBlock.File);
            var updated = (ToolContentBlock[])result.Blocks.Clone();
            updated[index] = block;
            return FitPreview(WithBlocks(result, updated), workingDirectory, budget, record);
        }

        // Keep each caption in its original slot beside its image. The shared
        // reference describes the whole text, not any one block's preview.
        ToolContentBlock notice = block is ToolContentBlock.SpillOutput spill
            ? spill with { HeadPreview = string.Empty, TailPreview = string.Empty }
            : new ToolContentBlock.Text("[Output truncated: file write failed.]");
        return FitPreview(WithBlocks(result, [notice, .. result.Blocks]), workingDirectory, budget, record);
    }

    // Preview adjacent plain lines as one passage without crossing image boundaries.
    // Giving each search hit a token or two would turn the entire preview into ellipses.
    internal static ToolContentResult MergePlainText(ToolContentResult result)
    {
        var merged = MergePassages(result.Blocks).ToArray();
        return merged.Length == result.Blocks.Length ? result : WithBlocks(result, merged);
    }

    private static IEnumerable<ToolContentBlock> MergePassages(ToolContentBlock[] blocks)
    {
        for (var i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is not ToolContentBlock.Text first)
            {
                yield return blocks[i];
                continue;
            }

            var passage = default(StringBuilder);
            while (i + 1 < blocks.Length && blocks[i + 1] is ToolContentBlock.Text next)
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
            IsError = result.IsError
        };
    }

    // Resize only from the captured result. The optional projection accounts for
    // notification delimiters without storing escaped text or changing source offsets.
    internal static ToolContentResult FitPreview(
        ToolContentResult result,
        string directory,
        int budget,
        ToolResultRecord? record,
        Func<string, string>? project = null)
    {
        if (result is { Blocks: [ToolContentBlock.SpillOutput existing], IsError: not true })
        {
            return WithBlocks(result, [ToolOutputWriter.FitPreview(existing, directory, budget, project)]);
        }

        var excess = CountTextTokens(result, directory, record, project) - budget;
        if (excess <= 0) return result;

        var blocks = result.Blocks;
        var bodies = new string[blocks.Length];
        var lengths = new int[blocks.Length];
        var remaining = 0;
        for (var i = 0; i < blocks.Length; i++)
        {
            bodies[i] = blocks[i] switch
            {
                ToolContentBlock.Text text => text.Value,
                ToolContentBlock.Uri uri => uri.Address,
                ToolContentBlock.Json json => json.Value.GetRawText(),
                ToolContentBlock.SpillOutput spill when spill.HeadPreview.Length > 0 || spill.TailPreview.Length > 0 =>
                    ToolOutputWriter.FormatSpillBlock(spill, directory),
                _ => string.Empty
            };
            lengths[i] = TokenHelper.EstimateTokenCount(bodies[i]);
            remaining = checked(remaining + lengths[i]);
        }

        // Prefer complete image links over shortened, unusable addresses.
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
                    ? ToolOutputWriter.FitPreview(spill, directory, tokens, project)
                    : new ToolContentBlock.Text(ShortenText(bodies[i], tokens));
            }

            preview = WithBlocks(result, updated);
            excess = CountTextTokens(preview, directory, record, project) - budget;
        }

        // Local paths are indivisible. If the references alone exceed the share,
        // leave them in the full output and spend the preview on the captions.
        if (excess > 0 && record?.IsMcp is true && blocks.Any(static block => block is ToolContentBlock.File))
        {
            var captions = blocks.AsValueEnumerable().Where(static block => block is not ToolContentBlock.File).ToArray();
            return FitPreview(WithBlocks(result, captions), directory, budget, record, project);
        }

        return preview;
    }

    // Charge the marker to the shortened slot. A caption with a shared recovery
    // notice only needs an ellipsis; a standalone result carries its own notice.
    internal static string ShortenText(string text, int tokens, string marker = "…")
    {
        if (tokens <= 0) return string.Empty;

        var remaining = tokens - TokenHelper.EstimateTokenCount(marker);
        if (remaining <= 0) return marker;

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

        return await ToolOutputWriter.SpillResultAsync(text, tokens, workingDirectory, functionName, spillOptions, cancellationToken)
            .ConfigureAwait(false);
    }
}
