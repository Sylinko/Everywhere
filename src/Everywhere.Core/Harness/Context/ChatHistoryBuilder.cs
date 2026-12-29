using System.Security;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Harness.Providers.Gemini;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using Serilog;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Harness;

/// <summary>
/// Builds MEAI <see cref="MEAI.ChatMessage"/> sequences from durable <see cref="ChatMessage"/> histories.
/// </summary>
public static partial class ChatHistoryBuilder
{
    // Retain useful recent user instructions after compression while bounding their contribution
    // to the next prompt. The absolute cap and context-relative cap trade off continuity against
    // keeping enough room for the system prompt, tools, summary, and the next response.
    private const int MaximumRetainedUserMessageTokens = 20_000;
    private const double RetainedUserMessageContextRatio = 0.1d;
    private const string RetainedUserMessageOmissionMarker = "[... older content omitted from retained user message ...]";
    private const string ImageOffloadNotice =
        "Image omitted to fit the request. If needed, use view_image on the path, with fewer images or a smaller crop.";
    private const string AccompanyingImageNotice = "See the accompanying tool image.";
    private const string ToolAttachmentsStart = "<ExtraToolCallResultAttachments>";
    private const string ToolAttachmentsEnd = "</ExtraToolCallResultAttachments>";

    public static async ValueTask<IList<MEAI.ChatMessage>> BuildChatHistoryAsync(
        IPromptRenderer promptRenderer,
        string systemPrompt,
        IReadOnlyList<ChatMessage> chatMessages,
        int maxContextRounds,
        Modalities supportedModalities,
        IModAttachmentRegistry? modAttachmentRegistry = null,
        CancellationToken cancellationToken = default)
    {
        var selectedMessages = SelectContextMessages(chatMessages, maxContextRounds);
        return await BuildSelectedChatHistoryAsync(
            promptRenderer,
            systemPrompt,
            selectedMessages,
            supportedModalities,
            modAttachmentRegistry: modAttachmentRegistry,
            cancellationToken: cancellationToken);
    }

    public static async ValueTask<IList<MEAI.ChatMessage>> BuildChatHistoryAsync(
        IPromptRenderer promptRenderer,
        string systemPrompt,
        IReadOnlyList<ChatMessageNode> chatNodes,
        int maxContextRounds,
        Modalities supportedModalities,
        int declaredContextLimit,
        IModAttachmentRegistry? modAttachmentRegistry = null,
        CancellationToken cancellationToken = default)
    {
        var selectedMessages = SelectContextMessages(chatNodes, maxContextRounds, declaredContextLimit);
        var offloadedImages = chatNodes
            .AsValueEnumerable()
            .Select(node => node.Message)
            .OfType<ChatImageOffloadMessage>()
            .SelectMany(message => message.Images)
            .ToHashSet();
        var input = await BuildModelInputAsync(
            promptRenderer,
            systemPrompt,
            selectedMessages,
            supportedModalities,
            offloadedImages,
            modAttachmentRegistry: modAttachmentRegistry,
            cancellationToken: cancellationToken);
        return input.History;
    }

    /// <summary>
    /// Captures provider input in the owning execution domain, then reads only captured attachment
    /// paths. Detached message consumers may omit the context when they own their input exclusively.
    /// </summary>
    public static async ValueTask<IList<MEAI.ChatMessage>> BuildSelectedChatHistoryAsync(
        IPromptRenderer promptRenderer,
        string systemPrompt,
        IReadOnlyList<ChatMessage> selectedMessages,
        Modalities supportedModalities,
        ChatContext? context = null,
        IModAttachmentRegistry? modAttachmentRegistry = null,
        CancellationToken cancellationToken = default)
    {
        var input = await BuildModelInputAsync(
            promptRenderer,
            systemPrompt,
            selectedMessages,
            supportedModalities,
            offloadedImages: null,
            context: context,
            modAttachmentRegistry: modAttachmentRegistry,
            cancellationToken: cancellationToken);
        return input.History;
    }

    public static async ValueTask<ChatModelInput> BuildModelInputAsync(
        IPromptRenderer promptRenderer,
        string systemPrompt,
        IReadOnlyList<ChatMessage> selectedMessages,
        Modalities supportedModalities,
        IReadOnlySet<ChatImageOccurrence>? offloadedImages,
        ChatContext? context = null,
        IModAttachmentRegistry? modAttachmentRegistry = null,
        CancellationToken cancellationToken = default)
    {
        return await CaptureModelInputAsync(
            promptRenderer,
            systemPrompt,
            selectedMessages,
            supportedModalities,
            offloadedImages,
            context,
            modAttachmentRegistry: modAttachmentRegistry,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Captures provider-ready MEAI messages and image occurrences directly from durable conversation spans,
    /// scoping cryptographic reasoning continuation metadata to matching dialects.
    /// </summary>
    public static async ValueTask<ChatModelInput> CaptureModelInputAsync(
        IPromptRenderer promptRenderer,
        string systemPrompt,
        IReadOnlyList<ChatMessage> selectedMessages,
        Modalities supportedModalities,
        IReadOnlySet<ChatImageOccurrence>? offloadedImages,
        ChatContext? context = null,
        string? targetDialect = null,
        bool supportsToolResultBlocks = false,
        IModAttachmentRegistry? modAttachmentRegistry = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (chatHistory, pendingImages) = context is null ? Capture() : await context.DispatchAsync(Capture).ConfigureAwait(false);
        return await ResolveImagesAsync(chatHistory, pendingImages, cancellationToken).ConfigureAwait(false);

        (List<MEAI.ChatMessage> History, List<PendingMedia> Images) Capture()
        {
            var history = new List<MEAI.ChatMessage>
            {
                new(MEAI.ChatRole.System, systemPrompt)
            };
            var images = new List<PendingMedia>();
            foreach (var message in selectedMessages)
            {
                history.AddRange(
                    CaptureChatMessageContents(
                        promptRenderer,
                        message,
                        supportedModalities.SupportsImage,
                        offloadedImages,
                        images,
                        targetDialect,
                        supportsToolResultBlocks,
                        context,
                        modAttachmentRegistry));
            }

            return (history, images);
        }
    }

    // The same assistant node can contain several tool cycles. Everything before the
    // last request's checkpoint is already in its history, including earlier images.
    internal static async ValueTask<IList<MEAI.ChatMessage>> CaptureAssistantReplyAsync(
        ChatContext context,
        GenerationContext generation,
        AssistantChatMessage message,
        int firstSpanIndex,
        CancellationToken cancellationToken)
    {
        var images = new List<PendingMedia>();
        var reply = await context.DispatchAsync(() => CaptureChatMessageContents(
            generation.PromptRenderer,
            message,
            generation.InputModalities.SupportsImage,
            null,
            images,
            generation.Session.Dialect,
            generation.Session.SupportsToolResultBlocks,
            context,
            null,
            firstSpanIndex).ToList()).ConfigureAwait(false);
        return (await ResolveImagesAsync(reply, images, cancellationToken).ConfigureAwait(false)).History;
    }

    private static async ValueTask<ChatModelInput> ResolveImagesAsync(
        List<MEAI.ChatMessage> chatHistory,
        List<PendingMedia> pendingImages,
        CancellationToken cancellationToken)
    {
        var sent = new List<ChatImageOccurrence>(pendingImages.Count);
        foreach (var media in pendingImages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (media is not PendingImage pending)
            {
                sent.Add(media.Occurrence);
                continue;
            }

            try
            {
                var prepared = pending.Image;
                byte[] bytes;
                var mimeType = prepared.MimeType;
                var originalWidth = pending.OriginalWidth;
                var originalHeight = pending.OriginalHeight;
                if (prepared.IsSnapshot)
                {
                    await using var stream = File.OpenRead(prepared.Path);
                    var length = stream.Length;
                    if (length is <= 0 or > ChatImage.MaximumEncodedBytes)
                    {
                        throw new InvalidDataException("The stored image is empty or exceeds the prepared image size limit.");
                    }

                    bytes = new byte[(int)length];
                    await stream.ReadExactlyAsync(bytes, cancellationToken);
                }
                else
                {
                    var image = ChatImage.Read(prepared.Path);
                    bytes = image.Bytes;
                    mimeType = image.MimeType;
                    if (image.Width != image.OriginalWidth || image.Height != image.OriginalHeight)
                    {
                        originalWidth = image.OriginalWidth;
                        originalHeight = image.OriginalHeight;
                    }

                    prepared = prepared with { MimeType = mimeType, Width = image.Width, Height = image.Height };
                }

                pending.Provide(DescribeImage(prepared, originalWidth, originalHeight, "Image follows."), bytes, mimeType);
                sent.Add(pending.Occurrence);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                pending.Omit(DescribeImage(pending.Image, pending.OriginalWidth, pending.OriginalHeight, "Image not available."));
                Log.ForContext(typeof(ChatHistoryBuilder)).Debug(error, "Could not prepare contextual image {Path}", pending.Image.Path);
            }
        }

        return new ChatModelInput(chatHistory, sent);
    }

    /// <summary>
    /// Reconstructs a <see cref="MEAI.TextReasoningContent"/> from span text and persisted <see cref="ReasoningMetadata"/>.
    /// </summary>
    internal static MEAI.TextReasoningContent? CreateReasoningContent(
        string? text,
        MetadataDictionary metadata,
        string? targetDialect = null)
    {
        var spanDialect = metadata.TryGetValue(ReasoningMetadata.DialectKey, out var rawDialect) ? rawDialect as string : null;
        var protectedData = metadata.TryGetValue(ReasoningMetadata.ProtectedDataKey, out var rawProtected) ? rawProtected as string : null;
        if (protectedData is null && metadata.TryGetValue("ProtectedData", out var legacyProtected) &&
            legacyProtected is string { Length: > 0 } legacyValue)
        {
            // Backward compatibility for Anthropic reasoning spans persisted before dialect-scoped metadata.
            protectedData = legacyValue;
            spanDialect ??= AnthropicModelSession.DialectName;
        }

        var isRedacted = metadata.TryGetValue(ReasoningMetadata.IsRedactedKey, out var rawRedacted) && rawRedacted is true;
        var itemId = metadata.TryGetValue(ReasoningMetadata.ItemIdKey, out var rawItemId) ? rawItemId as string : null;
        var geminiStep = metadata.TryGetValue(ReasoningMetadata.GeminiStepKey, out var rawGeminiStep) ? rawGeminiStep : null;

        if (targetDialect is null || string.Equals(spanDialect, targetDialect, StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(protectedData) && !isRedacted && geminiStep is null)
            {
                return null;
            }

            MEAI.AdditionalPropertiesDictionary? additional = null;
            if (!string.IsNullOrEmpty(spanDialect))
            {
                (additional ??= [])[ReasoningMetadata.DialectKey] = spanDialect;
            }

            if (!string.IsNullOrEmpty(itemId))
            {
                (additional ??= [])["reasoningItemId"] = itemId;
            }

            if (isRedacted)
            {
                (additional ??= [])[ReasoningMetadata.IsRedactedKey] = true;
            }

            if (geminiStep is not null)
            {
                (additional ??= [])[ReasoningMetadata.GeminiStepKey] = geminiStep;
            }

            return new MEAI.TextReasoningContent(text)
            {
                ProtectedData = protectedData,
                AdditionalProperties = additional
            };
        }

        // Plain-text reasoning dialects can receive readable summaries without foreign cryptographic tokens.
        if (targetDialect is OpenAIModelSession.DialectName or "mistral" or OllamaModelSession.DialectName &&
            !isRedacted &&
            !string.IsNullOrEmpty(text))
        {
            return new MEAI.TextReasoningContent(text);
        }

        return null;
    }

    public static IReadOnlyList<ChatMessage> SelectContextMessages(
        IReadOnlyList<ChatMessage> chatMessages,
        int maxContextRounds)
    {
        var compressionIndex = FindLastSuccessfulCompressionIndex(chatMessages);
        if (compressionIndex < 0)
        {
            var startIndex = ResolveStartIndex(chatMessages, maxContextRounds, 0);
            return chatMessages
                .AsValueEnumerable()
                .Skip(startIndex)
                .Where(static message => message is not (ContextCompressionChatMessage or RootChatMessage or ChatImageOffloadMessage))
                .ToArray();
        }

        var suffixStartIndex = ResolveStartIndex(chatMessages, maxContextRounds, compressionIndex + 1);
        List<ChatMessage> result =
        [
            with(chatMessages.Count - suffixStartIndex + 1),
            chatMessages[compressionIndex],
            .. chatMessages
                .Skip(suffixStartIndex)
                .Where(static message => message is not (ContextCompressionChatMessage or RootChatMessage or ChatImageOffloadMessage)),
        ];
        return result;
    }

    public static IReadOnlyList<ChatMessage> SelectContextMessages(
        IReadOnlyList<ChatMessageNode> chatNodes,
        int maxContextRounds,
        int declaredContextLimit)
    {
        return SelectContextMessages(chatNodes, maxContextRounds, declaredContextLimit, out _);
    }

    /// <summary>
    /// Selects the active summary, optional retained user text, and the uncompressed suffix.
    /// Reports whether the round limit omitted history from this selection, so compression can
    /// distinguish a checkpoint of the active context from a summary of the entire prefix.
    /// </summary>
    public static IReadOnlyList<ChatMessage> SelectContextMessages(
        IReadOnlyList<ChatMessageNode> chatNodes,
        int maxContextRounds,
        int declaredContextLimit,
        out bool wasHistoryTrimmed)
    {
        var compressionIndex = FindLastSuccessfulCompressionIndex(chatNodes, out var anchorIndex);
        if (compressionIndex < 0)
        {
            var filteredNodes = chatNodes
                .AsValueEnumerable()
                .Where(static node => node.Message is not (ContextCompressionChatMessage or RootChatMessage or ChatImageOffloadMessage))
                .ToArray();
            var startIndex = ResolveStartIndex(filteredNodes, maxContextRounds, 0);
            wasHistoryTrimmed = startIndex > 0;
            return filteredNodes.AsValueEnumerable().Skip(startIndex).Select(static node => node.Message).ToArray();
        }

        var suffixNodes = chatNodes
            .AsValueEnumerable()
            .Skip(anchorIndex + 1)
            .Where(static node => node.Message is not (ContextCompressionChatMessage or RootChatMessage or ChatImageOffloadMessage))
            .ToArray();
        var suffixStartIndex = ResolveStartIndex(suffixNodes, maxContextRounds, 0);
        wasHistoryTrimmed = suffixStartIndex > 0;
        var retainedUserMessages = SelectRetainedUserMessages(chatNodes, anchorIndex, declaredContextLimit);
        List<ChatMessage> result =
        [
            with(retainedUserMessages.Count + suffixNodes.Length - suffixStartIndex + 1),
            .. retainedUserMessages,
            chatNodes[compressionIndex].Message,
            .. suffixNodes.Skip(suffixStartIndex).Select(static node => node.Message),
        ];
        return result;
    }

    private static int FindLastSuccessfulCompressionIndex(IReadOnlyList<ChatMessage> chatMessages)
    {
        for (var i = chatMessages.Count - 1; i >= 0; i--)
        {
            if (chatMessages[i] is ContextCompressionChatMessage { HasSummary: true }) return i;
        }

        return -1;
    }

    private static int FindLastSuccessfulCompressionIndex(IReadOnlyList<ChatMessageNode> chatNodes, out int anchorIndex)
    {
        for (var compressionIndex = chatNodes.Count - 1; compressionIndex >= 0; compressionIndex--)
        {
            if (chatNodes[compressionIndex].Message is not ContextCompressionChatMessage { HasSummary: true } compression)
            {
                continue;
            }

            anchorIndex = compression.CoveredThroughNodeId == Guid.Empty ? -1 : FindNodeIndex(chatNodes, compression.CoveredThroughNodeId);
            if (compression.CoveredThroughNodeId != Guid.Empty && anchorIndex < 0) continue;
            if (anchorIndex < compressionIndex) return compressionIndex;
        }

        anchorIndex = -1;
        return -1;
    }

    private static int FindNodeIndex(IReadOnlyList<ChatMessageNode> chatNodes, Guid nodeId)
    {
        for (var i = 0; i < chatNodes.Count; i++)
        {
            if (chatNodes[i].Id == nodeId) return i;
        }

        return -1;
    }

    private static List<ChatMessage> SelectRetainedUserMessages(IReadOnlyList<ChatMessageNode> chatNodes, int anchorIndex, int declaredContextLimit)
    {
        var tokenBudget = declaredContextLimit > 0 ?
            Math.Min(MaximumRetainedUserMessageTokens, (int)(declaredContextLimit * RetainedUserMessageContextRatio)) :
            0;
        if (tokenBudget <= 0 || anchorIndex < 0) return [];

        var remainingTokens = tokenBudget;
        var retainedMessages = new List<ChatMessage>();
        for (var i = anchorIndex; i >= 0 && remainingTokens > 0; i--)
        {
            if (chatNodes[i].Message is not UserChatMessage userMessage) continue;

            var estimatedTokens = TokenHelper.EstimateTokenCount(userMessage.Content);
            if (estimatedTokens <= remainingTokens)
            {
                retainedMessages.Add(new UserChatMessage(userMessage.Content, []));
                remainingTokens -= estimatedTokens;
                continue;
            }

            var retainedContent = TokenHelper.Omit(userMessage.Content, remainingTokens, RetainedUserMessageOmissionMarker);
            if (!string.IsNullOrWhiteSpace(retainedContent))
            {
                retainedMessages.Add(new UserChatMessage(retainedContent, []));
            }

            break;
        }

        retainedMessages.Reverse();
        return retainedMessages;
    }

    private static int ResolveStartIndex(IReadOnlyList<ChatMessageNode> chatNodes, int maxContextRounds, int minimumIndex)
    {
        if (chatNodes.Count == 0 || maxContextRounds <= -1)
        {
            return minimumIndex;
        }

        var matchedUserRounds = 0;

        for (var i = chatNodes.Count - 1; i >= minimumIndex; i--)
        {
            if (!IsTurnStartNode(chatNodes[i]))
            {
                continue;
            }

            matchedUserRounds++;
            if (matchedUserRounds - 1 == maxContextRounds)
            {
                return i;
            }
        }

        return minimumIndex;
    }

    private static int ResolveStartIndex(IReadOnlyList<ChatMessage> chatMessages, int maxContextRounds, int minimumIndex)
    {
        if (chatMessages.Count == 0 || maxContextRounds <= -1)
        {
            return minimumIndex;
        }

        var matchedUserRounds = 0;

        for (var i = chatMessages.Count - 1; i >= minimumIndex; i--)
        {
            var message = chatMessages[i];
            var isTurnStart = message.Owner is { } owner ?
                IsTurnStartNode(owner) :
                IsTurnStartMessage(message);
            if (!isTurnStart)
            {
                continue;
            }

            matchedUserRounds++;
            if (matchedUserRounds - 1 == maxContextRounds)
            {
                return i;
            }
        }

        return minimumIndex;
    }

    private static bool IsTurnStartNode(ChatMessageNode node) =>
        node.Turn is not null ? node.IsTurnStart : IsTurnStartMessage(node.Message);

    private static bool IsTurnStartMessage(ChatMessage message) =>
        message is UserChatMessage { DeliveryMode: not ChatInputDeliveryMode.Steer } or UserActionChatMessage;

    private static IEnumerable<MEAI.ChatMessage> CaptureChatMessageContents(
        IPromptRenderer promptRenderer,
        ChatMessage chatMessage,
        bool canSendImages,
        IReadOnlySet<ChatImageOccurrence>? offloadedImages,
        List<PendingMedia> pendingImages,
        string? targetDialect,
        bool supportsToolResultBlocks,
        ChatContext? context,
        IModAttachmentRegistry? modAttachmentRegistry,
        int firstSpanIndex = 0)
    {
        var workingDirectory = context?.WorkingDirectory;
        switch (chatMessage)
        {
            case BackgroundJobNotificationChatMessage wake:
            {
                // The handoff already paired the tool call. Replay its settled completion
                // as one user message; only a live receiver can use a web delta.
                var record = wake.ResultRecord;
                var delta = wake.GetIncrementalOutput(context);
                if (record is null && delta is null)
                {
                    yield return new MEAI.ChatMessage(wake.Role, wake.ToString());
                    break;
                }

                var nodeId = wake.Owner?.Id ?? Guid.Empty;
                var imageIndex = 0;
                var pending = pendingImages.Count;
                var header = wake.FormatHeader();
                var items = new List<MEAI.AIContent> { new MEAI.TextContent(header + "\n\n") };
                if ((delta?.Content ?? record?.Result) is ToolContentResult rich)
                {
                    if (!string.IsNullOrWhiteSpace(wake.ErrorMessage)) items.Add(new MEAI.TextContent(wake.ErrorMessage));
                    CaptureBlocks(items, rich, record, null, nodeId, 0, ref imageIndex);
                }
                else
                {
                    items.Add(new MEAI.TextContent(wake.Body));
                    if (record?.Result is ChatFunctionResult result)
                    {
                        CaptureResultAttachments(result, items, nodeId, 0, ref imageIndex, record.CallId);
                    }
                }

                if (delta is { } incremental)
                {
                    items.Add(new MEAI.TextContent(incremental.Reference));
                }

                // Reserve the header slot before capturing images: pending image callbacks
                // address the original list by index. Text-only connectors get a single body.
                if (pending == pendingImages.Count)
                {
                    var body = JoinText(items, 1);
                    var text = BackgroundJobNotificationChatMessage.FormatForModel(header, BackgroundJobNotificationChatMessage.EscapeBody(body));
                    yield return new MEAI.ChatMessage(wake.Role, text);
                    break;
                }

                foreach (var text in items.AsValueEnumerable().Skip(1).OfType<MEAI.TextContent>())
                {
                    text.Text = BackgroundJobNotificationChatMessage.EscapeBody(text.Text);
                }

                items.Add(new MEAI.TextContent("\n</background-job>"));
                yield return new MEAI.ChatMessage(wake.Role, items);
                break;
            }
            case AssistantChatMessage assistantChatMessage:
            {
                var items = new List<MEAI.AIContent>();
                var spans = assistantChatMessage.Items;
                var nodeId = assistantChatMessage.Owner?.Id ?? Guid.Empty;
                for (var spanIndex = firstSpanIndex; spanIndex < spans.Count; spanIndex++)
                {
                    var span = spans[spanIndex];
                    switch (span)
                    {
                        case AssistantChatMessageTextSpan { Content: { Length: > 0 } content }:
                        {
                            items.Add(new MEAI.TextContent(content));
                            break;
                        }
                        case AssistantChatMessageReasoningSpan reasoningSpan:
                        {
                            if (CreateReasoningContent(reasoningSpan.ReasoningOutput, reasoningSpan.Metadata, targetDialect) is { } reasoning)
                            {
                                items.Add(reasoning);
                            }

                            break;
                        }
                        case AssistantChatMessageImageSpan { ImageOutput: { } imageOutput }:
                        {
                            AddImage(items, imageOutput, new ChatImageOccurrence(nodeId, spanIndex, 0));
                            break;
                        }
                        case AssistantChatMessageVisualContextResetSpan resetSpan:
                        {
                            if (items.Count > 0)
                            {
                                yield return new MEAI.ChatMessage(MEAI.ChatRole.Assistant, items);
                                items = [];
                            }

                            yield return new MEAI.ChatMessage(resetSpan.Message.Role, resetSpan.Message.Content);
                            break;
                        }
                        case AssistantChatMessageFunctionCallSpan { Items: { Count: > 0 } functionCalls }:
                        {
                            var spanDialect = span.Metadata.TryGetValue(ReasoningMetadata.DialectKey, out var rawSpanDialect) ?
                                rawSpanDialect as string :
                                null;
                            foreach (var call in functionCalls.SelectMany(static function => function.Calls))
                            {
                                items.Add(CaptureFunctionCall(call, spanDialect));
                            }

                            yield return new MEAI.ChatMessage(MEAI.ChatRole.Assistant, items);
                            items = [];

                            var resultItems = new List<MEAI.AIContent>();
                            var imageItems = new List<MEAI.AIContent>();
                            var imageIndex = 0;
                            foreach (var functionCall in functionCalls)
                            {
                                foreach (var call in functionCall.Calls)
                                {
                                    var callId = call.Id;
                                    if (callId.IsNullOrEmpty())
                                    {
                                        throw new InvalidOperationException("Function CallId cannot be null or empty.");
                                    }

                                    var resultContent = functionCall.Results.AsValueEnumerable().FirstOrDefault(r => r.CallId == callId);
                                    var persistedResult = resultContent?.Result;
                                    if (resultContent is not null)
                                    {
                                        // Render prompt nodes now; neither the result container nor a mutable
                                        // attachment may be read again after asynchronous file loading begins.
                                        var modelResult = GetToolResultValue(persistedResult);
                                        var capturedResult = modelResult switch
                                        {
                                            ToolContentResult rich => ProjectToolContent(
                                                rich,
                                                resultContent,
                                                imageItems,
                                                nodeId,
                                                spanIndex,
                                                ref imageIndex),
                                            ModAttachment modAttachment => DescribeModAttachmentToolResult(modAttachment, modAttachmentRegistry),
                                            _ => modelResult,
                                        };
                                        resultItems.Add(new MEAI.FunctionResultContent(callId, capturedResult));
                                    }
                                    else
                                    {
                                        resultItems.Add(
                                            new MEAI.FunctionResultContent(
                                                callId,
                                                $"Error: No result found for function call ID '{callId}'. " +
                                                "The tool may have been interrupted before returning (for example due to an error, cancellation, or host restart), " +
                                                "so partial side effects may already exist. Verify state before retrying."));
                                    }

                                    CaptureResultAttachments(persistedResult, imageItems, nodeId, spanIndex, ref imageIndex, callId);
                                }
                            }

                            yield return new MEAI.ChatMessage(MEAI.ChatRole.Tool, resultItems);

                            // Some connectors accept only text in tool results. Keep the tool
                            // cycle intact, then supply its image blocks in a user message.
                            if (imageItems.Count > 0)
                            {
                                imageItems.Insert(0, new MEAI.TextContent(ToolAttachmentsStart));
                                imageItems.Add(new MEAI.TextContent(ToolAttachmentsEnd));
                                yield return new MEAI.ChatMessage(MEAI.ChatRole.User, imageItems);
                            }

                            break;
                        }
                    }
                }

                if (items.Count > 0)
                {
                    yield return new MEAI.ChatMessage(MEAI.ChatRole.Assistant, items);
                }

                break;
            }
            case UserChatMessage userChatMessage:
            {
                var items = new List<MEAI.AIContent>();
                foreach (var chatAttachment in userChatMessage.Attachments.AsValueEnumerable().ToArray())
                {
                    CaptureAttachment(chatAttachment, items, modAttachmentRegistry);
                }

                if (userChatMessage is UserStrategyChatMessage { Strategy.Body: { Length: > 0 } strategyBody } userStrategyMessage)
                {
                    var renderedContent = promptRenderer.RenderStrategyUserPrompt(
                        strategyBody,
                        userChatMessage.Content,
                        userStrategyMessage.PreprocessorResult);
                    items.Add(new MEAI.TextContent(renderedContent));
                }
                else if (userChatMessage.Content.Length > 0)
                {
                    items.Add(new MEAI.TextContent(userChatMessage.Content));
                }

                yield return new MEAI.ChatMessage(MEAI.ChatRole.User, items);
                break;
            }
            case ContextCompressionChatMessage { HasSummary: true } compression:
            {
                yield return new MEAI.ChatMessage(MEAI.ChatRole.User, compression.ToString());
                break;
            }
            case { Role.Value: "system" or "user" or "developer" or "tool" } when chatMessage.ToString() is { Length: > 0 } content:
            {
                yield return new MEAI.ChatMessage(chatMessage.Role, content);
                break;
            }
        }

        void CaptureResultAttachments(
            object? result,
            List<MEAI.AIContent> imageItems,
            Guid nodeId,
            int spanIndex,
            ref int imageIndex,
            string? callId)
        {
            if (result is ChatFunctionResult structured)
            {
                foreach (var (file, view) in GetResultImages(structured))
                {
                    AddImage(imageItems, file, new ChatImageOccurrence(nodeId, spanIndex, imageIndex++), callId, view);
                }
            }
            else if (result is ChatAttachment attachment and not FileAttachment)
            {
                CaptureAttachment(attachment, imageItems, modAttachmentRegistry);
            }
        }

        object ProjectToolContent(
            ToolContentResult rich,
            ToolResultRecord record,
            List<MEAI.AIContent> imageItems,
            Guid nodeId,
            int spanIndex,
            ref int imageIndex)
        {
            var parts = new ModelToolContent(rich.Blocks.Length, rich.IsError is true);
            CaptureBlocks(parts, rich, record, imageItems, nodeId, spanIndex, ref imageIndex);
            if (supportsToolResultBlocks && (parts.Count > 0 || parts.IsError)) return parts;
            if (rich.IsError is true) parts.Add(new MEAI.TextContent(ToolContentResult.ErrorNotice));
            return JoinText(parts, 0);
        }

        static string JoinText(List<MEAI.AIContent> parts, int startIndex)
        {
            if (parts.Count == startIndex + 1 && parts[startIndex] is MEAI.TextContent single)
            {
                return single.Text;
            }

            return parts.AsValueEnumerable()
                .Skip(startIndex)
                .OfType<MEAI.TextContent>()
                .Select(static part => part.Text)
                .JoinToString('\n');
        }

        void CaptureBlocks(
            List<MEAI.AIContent> parts,
            ToolContentResult rich,
            ToolResultRecord? record,
            List<MEAI.AIContent>? imageItems,
            Guid nodeId,
            int spanIndex,
            ref int imageIndex)
        {
            var isWake = imageItems is null;
            var isMcp = record?.IsMcp is true;
            foreach (var block in rich.ProjectBlocks(record, workingDirectory))
            {
                // Keep the image slots used by older offload records, even though
                // MCP images now require an explicit view_image call.
                if (block.RemoteImage is { } remote && (supportsToolResultBlocks || isWake) && canSendImages)
                {
                    var occurrence = new ChatImageOccurrence(nodeId, spanIndex, imageIndex++);
                    if (!isMcp && offloadedImages?.Contains(occurrence) != true)
                    {
                        parts.Add(remote);
                        pendingImages.Add(new RemoteImage(occurrence));
                        continue;
                    }
                }

                if (block.Image is not { } attachment)
                {
                    parts.Add(new MEAI.TextContent(block.Text));
                    continue;
                }

                var position = new ChatImageOccurrence(nodeId, spanIndex, imageIndex++);
                if (isMcp || string.IsNullOrEmpty(attachment.FilePath))
                {
                    parts.Add(new MEAI.TextContent(block.Text));
                    continue;
                }

                if (!supportsToolResultBlocks && imageItems is not null)
                {
                    parts.Add(new MEAI.TextContent(AccompanyingImageNotice));
                    AddImage(imageItems, attachment, position, record?.CallId);
                    continue;
                }

                var index = parts.Count;
                parts.Add(new MEAI.TextContent(block.Text));
                if (!canSendImages || offloadedImages?.Contains(position) == true) continue;

                var image = new ImageReference(attachment.FilePath, attachment.MimeType, false, null, null, record?.CallId, null);
                pendingImages.Add(
                    new PendingImage(
                        image,
                        position,
                        null,
                        null,
                        (_, bytes, mime) => parts[index] = new MEAI.DataContent(bytes, mime),
                        _ => parts[index] = new MEAI.TextContent("Tool image unavailable.")));
            }
        }

        void AddImage(
            List<MEAI.AIContent> target,
            FileAttachment file,
            ChatImageOccurrence occurrence,
            string? callId = null,
            ViewImageItem.Success? view = null)
        {
            var image = CaptureImageReference(file, callId, view);
            var originalWidth = view?.OriginalWidth;
            var originalHeight = view?.OriginalHeight;
            if (!canSendImages)
            {
                target.Add(
                    new MEAI.TextContent(
                        DescribeImage(
                            image,
                            originalWidth,
                            originalHeight,
                            "Image not provided: this model does not accept image input.")));
                return;
            }

            if (offloadedImages?.Contains(occurrence) == true)
            {
                target.Add(new MEAI.TextContent(DescribeImage(image, originalWidth, originalHeight, ImageOffloadNotice)));
                return;
            }

            var placeholder = new MEAI.TextContent(string.Empty);
            target.Add(placeholder);
            pendingImages.Add(new PendingImage(image, occurrence, originalWidth, originalHeight, Provide, Omit));

            void Provide(string description, byte[] bytes, string mimeType)
            {
                var index = target.IndexOf(placeholder);
                target[index] = new MEAI.TextContent(description);
                target.Insert(index + 1, new MEAI.DataContent(bytes, mimeType));
            }

            void Omit(string description)
            {
                target[target.IndexOf(placeholder)] = new MEAI.TextContent(description);
            }
        }
    }

    private static MEAI.FunctionCallContent CaptureFunctionCall(ToolCallRecord call, string? spanDialect)
    {
        var callId = call.Id ?? string.Empty;
        var arguments = call.Arguments is null ? null : new Dictionary<string, object?>(call.Arguments);
        var callDialect = call.Metadata is not null && call.Metadata.TryGetValue(ReasoningMetadata.DialectKey, out var rawDialect) ?
            rawDialect as string :
            spanDialect;
        var thoughtSignature = call.Metadata is not null &&
            call.Metadata.TryGetValue(ReasoningMetadata.ThoughtSignatureKey, out var rawSignature) ?
            rawSignature as string :
            null;
        if (string.IsNullOrEmpty(callDialect) && !string.IsNullOrEmpty(thoughtSignature))
        {
            // Legacy chat-v2 Gemini tool calls stored thoughtSignature without a dialect tag.
            callDialect = GeminiGenerateContentClient.DialectName;
        }

        MEAI.AdditionalPropertiesDictionary? additional = null;
        if (!string.IsNullOrEmpty(callDialect))
        {
            (additional ??= [])[ReasoningMetadata.DialectKey] = callDialect;
        }

        if (!string.IsNullOrEmpty(thoughtSignature))
        {
            (additional ??= [])[ReasoningMetadata.ThoughtSignatureKey] = thoughtSignature;
        }

        return new MEAI.FunctionCallContent(callId, call.FunctionName, arguments)
        {
            AdditionalProperties = additional
        };
    }

    // The job lookup must expose the same text that may be shortened in its notification.
    internal static (List<MEAI.AIContent> Contents, string Output) CaptureAttachmentOutput(
        ChatAttachment attachment,
        IModAttachmentRegistry registry)
    {
        var contents = new List<MEAI.AIContent>();
        CaptureAttachment(attachment, contents, registry);
        var output = string.Join('\n', contents.Select(static part => part switch
        {
            MEAI.TextContent text => text.Text,
            MEAI.UriContent uri => uri.Uri.OriginalString,
            MEAI.DataContent data => $"[Attachment: {data.MediaType}]",
            _ => string.Empty
        }));
        return (contents, string.IsNullOrWhiteSpace(output) ? attachment.HeaderKey.ToString() ?? string.Empty : output);
    }

    private static void CaptureAttachment(
        ChatAttachment chatAttachment,
        List<MEAI.AIContent> contents,
        IModAttachmentRegistry? modAttachmentRegistry)
    {
        switch (chatAttachment)
        {
            case TextSelectionAttachment textSelection:
            {
                var incompleteAttribute = textSelection.IsTextIncomplete ? " incomplete=\"true\"" : string.Empty;
                contents.Add(
                    new MEAI.TextContent(
                        $"""
                         <Attachment type="text-selection"{incompleteAttribute}>
                         <Text>
                         {textSelection.Text}
                         </Text>
                         <AssociatedElement>
                         {textSelection.Content?.ToString() ?? "omitted due to duplicate"}
                         </AssociatedElement>
                         </Attachment>
                         """));
                break;
            }
            case VisualElementAttachment visualElement:
            {
                contents.Add(
                    new MEAI.TextContent(
                        $"""
                         <Attachment type="visual-element">
                         {visualElement.Content?.ToString() ?? "omitted due to duplicate"}
                         </Attachment>
                         """));
                break;
            }
            case TextAttachment text:
            {
                contents.Add(
                    new MEAI.TextContent(
                        $"""
                         <Attachment type="text">
                         {text.Text}
                         </Attachment>
                         """));
                break;
            }
            case FileAttachment file:
            {
                contents.Add(new MEAI.TextContent(DescribeFile(file)));
                break;
            }
            case ModAttachment modAttachment:
            {
                var produced = new List<MEAI.AIContent>();
                if (modAttachmentRegistry?.TryGetHandler(modAttachment.TypeId, out var handler) is true)
                {
                    try
                    {
                        handler.BuildModelContent(modAttachment, produced);
                    }
                    catch (Exception ex)
                    {
                        Log.ForContext(typeof(ChatHistoryBuilder))
                            .Warning(ex, "Failed to build model content for mod attachment {TypeId}", modAttachment.TypeId);
                        produced.Clear();
                    }
                }

                if (produced.Count > 0)
                {
                    contents.AddRange(produced);
                }
                else if (!string.IsNullOrWhiteSpace(modAttachment.FallbackPrompt))
                {
                    contents.Add(new MEAI.TextContent(ModAttachment.FormatFallbackPrompt(modAttachment.TypeId, modAttachment.FallbackPrompt)));
                }

                break;
            }
        }
    }

    // Each call sends its own summary. All accompanying content shares one user message.
    internal static List<string> CaptureModToolResultText(IReadOnlyList<ModAttachment> attachments, IModAttachmentRegistry registry)
    {
        var texts = new List<string>(attachments.Count);
        var contents = new List<MEAI.AIContent>();
        foreach (var attachment in attachments)
        {
            texts.Add(DescribeModAttachmentToolResult(attachment, registry));
            CaptureAttachment(attachment, contents, registry);
        }

        if (contents.Count == 0) return texts;

        texts.Add(ToolAttachmentsStart);
        foreach (var part in contents)
        {
            if (part is MEAI.TextContent text) texts.Add(text.Text);
        }
        texts.Add(ToolAttachmentsEnd);
        return texts;
    }

    private static string DescribeModAttachmentToolResult(ModAttachment modAttachment, IModAttachmentRegistry? modAttachmentRegistry)
    {
        if (modAttachmentRegistry?.TryGetHandler(modAttachment.TypeId, out var handler) is true)
        {
            try
            {
                if (handler.GetSummaryText(modAttachment) is { Length: > 0 } summary)
                {
                    return summary;
                }
            }
            catch (Exception ex)
            {
                Log.ForContext(typeof(ChatHistoryBuilder))
                    .Warning(ex, "Failed to summarize tool result mod attachment {TypeId}", modAttachment.TypeId);
            }
        }

        return modAttachment.ToString();
    }

    private static string DescribeFile(FileAttachment file)
    {
        return $"""
                <Attachment type="file" name="{SecurityElement.Escape(Path.GetFileName(file.FilePath))}" path="{SecurityElement.Escape(file.FilePath)}" mimeType="{SecurityElement.Escape(file.MimeType)}" description="{SecurityElement.Escape(file.Description)}">
                File reference only. Use the relevant tool to inspect it if needed.
                </Attachment>
                """;
    }

    // Batch budgeting and history must use the same text for native results. In particular,
    // a screenshot contributes a file reference here as well as its separate image description.
    internal static object? GetToolResultValue(object? result)
    {
        var value = result is ChatFunctionResult structured ? structured.Value : result;
        return value switch
        {
            PromptNode prompt => prompt.ToString(),
            FileAttachment file => DescribeFile(file),
            _ => value
        };
    }

    // Reserve descriptions that are sent outside the tool body, without reading image bytes.
    internal static IEnumerable<string> GetImageDescriptions(ToolResultRecord record, bool supportsToolResultBlocks)
    {
        if (!supportsToolResultBlocks && record is { IsMcp: false, Result: ToolContentResult rich })
        {
            foreach (var block in rich.Blocks.OfType<ToolContentBlock.File>())
            {
                if ((uint)block.Index >= (uint)record.Files.Length) continue;
                var file = record.Files[block.Index].Attachment;
                if (!file.IsImage || string.IsNullOrEmpty(file.FilePath)) continue;

                yield return AccompanyingImageNotice;
                yield return DescribeImage(CaptureImageReference(file, record.CallId, null), null, null, ImageOffloadNotice);
            }
        }

        if (record.Result is not ChatFunctionResult result) yield break;
        foreach (var (file, view) in GetResultImages(result))
        {
            var image = CaptureImageReference(file, record.CallId, view);
            yield return DescribeImage(image, view?.OriginalWidth, view?.OriginalHeight, ImageOffloadNotice);
        }
    }

    private static IEnumerable<(FileAttachment File, ViewImageItem.Success? View)> GetResultImages(ChatFunctionResult result)
    {
        if (result is ViewImageFunctionResult images)
        {
            foreach (var view in images.Items.OfType<ViewImageItem.Success>())
            {
                yield return (view.Preview, view);
            }
        }
        else if (result is VisualAttachmentFunctionResult { Content: { IsImage: true } screenshot })
        {
            yield return (screenshot, null);
        }
    }

    private static ImageReference CaptureImageReference(FileAttachment file, string? callId, ViewImageItem.Success? view)
    {
        return new ImageReference(file.FilePath, file.MimeType, view is not null, view?.Width, view?.Height, callId, view?.SourcePath);
    }

    private static string DescribeImage(ImageReference image, int? originalWidth, int? originalHeight, string status)
    {
        var dimensions = image is { Width: { } width, Height: { } height } ? $" pixels=\"{width}x{height}\"" : string.Empty;
        var original = originalWidth is { } ow && originalHeight is { } oh ? $" originalPixels=\"{ow}x{oh}\"" : string.Empty;
        var source = image.SourcePath is { } path ? $" sourcePath=\"{SecurityElement.Escape(path)}\"" : string.Empty;
        var call = image.CallId is { } id ? $" callId=\"{SecurityElement.Escape(id)}\"" : string.Empty;
        return $"""
                <Image path="{SecurityElement.Escape(image.Path)}" mimeType="{SecurityElement.Escape(image.MimeType)}"{source}{call}{dimensions}{original}>
                {SecurityElement.Escape(status)}
                </Image>
                """;
    }

    private sealed record ImageReference(
        string Path,
        string MimeType,
        bool IsSnapshot,
        int? Width,
        int? Height,
        string? CallId,
        string? SourcePath
    );

    private abstract record PendingMedia(ChatImageOccurrence Occurrence);

    private sealed record RemoteImage(ChatImageOccurrence Occurrence) : PendingMedia(Occurrence);

    // The placeholder connects the captured position with its disk read without revisiting live messages.
    private sealed record PendingImage(
        ImageReference Image,
        ChatImageOccurrence Occurrence,
        int? OriginalWidth,
        int? OriginalHeight,
        Action<string, byte[], string> Provide,
        Action<string> Omit
    ) : PendingMedia(Occurrence);
}

public sealed record ChatModelInput(IList<MEAI.ChatMessage> History, IReadOnlyList<ChatImageOccurrence> SentImages);
