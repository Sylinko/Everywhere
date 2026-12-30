using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Automation;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Messages;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Prompting.Documents;
using Everywhere.Skills;
using Everywhere.Statistics;
using Everywhere.Storage;
using Everywhere.StrategyEngine;
using Everywhere.Utilities;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;
using PromptTemplateRenderer = Everywhere.AI.Prompts.PromptTemplateRenderer;

namespace Everywhere.Chat;

public sealed partial class ChatService : IChatService, IToolApprovalReviewer
{
    private readonly IChatContextManager _chatContextManager;
    private readonly IChatPluginManager _chatPluginManager;
    private readonly IModelSessionFactory _modelSessionFactory;
    private readonly AssistantSpecializationResolver _assistantSpecializationResolver;
    private readonly IBlobStorage _blobStorage;
    private readonly Settings _settings;
    private readonly IPromptService _promptService;
    private readonly ISkillPromptProvider _skillPromptProvider;
    private readonly IModAttachmentRegistry _modAttachmentRegistry;
    private readonly IChatToolRulesetRegistry _toolRulesetRegistry;
    private readonly IStatisticsRecorder _statisticsRecorder;
    private readonly ChatVisualService _visualService;
    private readonly IVisualContextScanEffect _visualContextScanEffect;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<ChatService> _logger;
    private readonly AsyncLocal<Guid?> _currentTurnEventId = new();
    private readonly AsyncLocal<Guid?> _currentModelInvocationEventId = new();

    private readonly ActivitySource _activitySource = new(typeof(ChatService).FullName.NotNull(), App.Version);
    private readonly Meter _meter = new(typeof(ChatService).FullName.NotNull(), App.Version);
    private readonly Counter<int> _chatRequestsCounter;
    private readonly Counter<int> _chatTopicsCounter;
    private readonly Histogram<double> _timeToFirstTokenHistogram;
    private readonly Histogram<long> _inputTokensHistogram;
    private readonly Histogram<long> _cachedInputTokensHistogram;
    private readonly Histogram<long> _outputTokensHistogram;
    private readonly Histogram<long> _reasoningTokensHistogram;
    private readonly Counter<long> _toolCallsCounter;

    public ChatService(
        IChatContextManager chatContextManager,
        IChatPluginManager chatPluginManager,
        IModelSessionFactory modelSessionFactory,
        AssistantSpecializationResolver assistantSpecializationResolver,
        IBlobStorage blobStorage,
        Settings settings,
        IPromptService promptService,
        ISkillPromptProvider skillPromptProvider,
        IModAttachmentRegistry modAttachmentRegistry,
        IChatToolRulesetRegistry toolRulesetRegistry,
        IStatisticsRecorder statisticsRecorder,
        ChatVisualService visualService,
        IVisualContextScanEffect visualContextScanEffect,
        IServiceProvider serviceProvider,
        ILogger<ChatService> logger)
    {
        _chatContextManager = chatContextManager;
        _chatPluginManager = chatPluginManager;
        _modelSessionFactory = modelSessionFactory;
        _assistantSpecializationResolver = assistantSpecializationResolver;
        _blobStorage = blobStorage;
        _settings = settings;
        _promptService = promptService;
        _skillPromptProvider = skillPromptProvider;
        _modAttachmentRegistry = modAttachmentRegistry;
        _toolRulesetRegistry = toolRulesetRegistry;
        _statisticsRecorder = statisticsRecorder;
        _visualService = visualService;
        _visualContextScanEffect = visualContextScanEffect;
        _serviceProvider = serviceProvider;
        _logger = logger;

        _chatRequestsCounter = _meter.CreateCounter<int>("gen_ai.chat.requests");
        _chatTopicsCounter = _meter.CreateCounter<int>("gen_ai.chat.topics");
        _timeToFirstTokenHistogram = _meter.CreateHistogram<double>("gen_ai.request.ttft", "s");
        _inputTokensHistogram = _meter.CreateHistogram<long>("gen_ai.usage.input_tokens", "token");
        _cachedInputTokensHistogram = _meter.CreateHistogram<long>("gen_ai.usage.cached_input_tokens", "token");
        _outputTokensHistogram = _meter.CreateHistogram<long>("gen_ai.usage.output_tokens", "token");
        _reasoningTokensHistogram = _meter.CreateHistogram<long>("gen_ai.usage.reasoning_tokens", "token");
        _toolCallsCounter = _meter.CreateCounter<long>("gen_ai.tool.calls");
    }

    /// <inheritdoc />
    public Task<bool> SendMessageAsync(ChatContext chatContext, UserChatMessage message, Assistant? assistant)
    {
        EnsureDrainHook(chatContext);
        var chatData = chatContext.Data;
        return chatContext.TryStartAsync(
            () =>
            {
                // Publish the first node and initial title before consuming the composer's input.
                // Visual processing, statistics and generation remain outside this short operation.
                var shouldCreateTitle = !chatData.HasHistory && string.IsNullOrWhiteSpace(chatData.Metadata.Topic);
                var titleInput = shouldCreateTitle ? GetTitleInput(message) : null;
                var node = StartUserTurn(chatContext, message);
                chatData.Metadata.TouchUserMessage();
                if (titleInput is not null)
                {
                    chatData.Metadata.Rename(string.Join(" ", titleInput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
                }

                return (UserNode: node, TitleInput: titleInput, Summary: chatData.Metadata.Topic);
            },
            async (initialized, cancellationToken) =>
            {
                var (userNode, titleInput, summary) = initialized;
                using var activity = _activitySource.StartActivity();
                activity?.SetTag("chat.context.id", chatData.Metadata.Id);
                try
                {
                    await ExecuteUserTurnCoreAsync(
                        chatContext,
                        message,
                        userNode,
                        titleInput,
                        summary,
                        assistant,
                        StatisticsTurnKind.Send,
                        cancellationToken);
                }
                finally
                {
                    DisposeVisualAnchors(message);
                }

                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler(),
            inputMode: ChatInputDeliveryMode.Queue);
    }

    /// <inheritdoc />
    public async Task<bool> SubmitMessageAsync(
        ChatContext chatContext,
        UserChatMessage message,
        CustomAssistant? customAssistant,
        ChatInputDeliveryMode deliveryMode)
    {
        EnsureDrainHook(chatContext);

        if (!chatContext.IsBusy)
        {
            message.DeliveryMode = null;
            if (await SendMessageAsync(chatContext, message, customAssistant))
            {
                return true;
            }
        }
        else if (deliveryMode == ChatInputDeliveryMode.Steer && !chatContext.HasForegroundOperation)
        {
            if (await SendSteerInCurrentTurnAsync(chatContext, message, customAssistant))
            {
                return true;
            }
        }

        if (chatContext.Data.IsDisposed || !chatContext.Root.CanAcceptWork)
        {
            return false;
        }

        var effectiveMode = deliveryMode is ChatInputDeliveryMode.Queue or ChatInputDeliveryMode.Steer ? deliveryMode : ChatInputDeliveryMode.Queue;
        chatContext.PendingInputs.Enqueue(message, effectiveMode, customAssistant);
        await chatContext.DispatchAsync(() => chatContext.Data.Metadata.TouchUserMessage());
        return true;
    }

    private Task<bool> SendSteerInCurrentTurnAsync(
        ChatContext chatContext,
        UserChatMessage message,
        CustomAssistant? customAssistant)
    {
        message.DeliveryMode = ChatInputDeliveryMode.Steer;
        var chatData = chatContext.Data;
        return chatContext.TryStartAsync(
            () =>
            {
                var tail = chatData.SelectedNodes[^1];
                chatData.RecordPathChoices(tail);
                chatContext.PendingInputs.MarkSteerDelivered();
                var node = chatData.Append(tail, message);
                chatData.Metadata.TouchUserMessage();
                chatContext.PendingInputs.NotifySteerSubmitted();
                return node;
            },
            async (userNode, cancellationToken) =>
            {
                using var activity = _activitySource.StartActivity();
                activity?.SetTag("chat.context.id", chatData.Metadata.Id);
                try
                {
                    await ExecuteSteerUserNodeAsync(
                        chatContext,
                        message,
                        userNode,
                        customAssistant ?? _settings.Model.SelectedCustomAssistant,
                        cancellationToken);
                }
                finally
                {
                    DisposeVisualAnchors(message);
                }

                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler(),
            inputMode: ChatInputDeliveryMode.Steer);
    }

    /// <inheritdoc />
    public bool ResumePendingInputs(ChatContext chatContext)
    {
        EnsureDrainHook(chatContext);
        if (!chatContext.PendingInputs.ResumeDrain())
        {
            return false;
        }

        return StartPendingDrainOperation(chatContext, isUserInitiated: true);
    }

    /// <inheritdoc />
    public bool CanResume(ChatContext chatContext)
    {
        if (chatContext.IsBusy || chatContext.Data.IsDisposed)
        {
            return false;
        }

        return chatContext.PendingInputs.WaitingCount > 0 || GetResumeBoundary(chatContext.Data) is not null;
    }

    private static CompressionBoundary? GetResumeBoundary(ChatData data)
    {
        if (ChatData.GetResponseTail(data.SelectedNodes) is not { } tail) return null;

        var target = data.ContinuationTarget;
        if (tail.Message is UserChatMessage or BackgroundJobNotificationChatMessage ||
            (target is null && data.SelectedTurns.Count > 0))
        {
            return CompressionBoundary.Before(data.SelectedTurns.LastOrDefault()?.UserNode ?? tail);
        }

        if (target is { IsMessageLoaded: true, Message: AssistantChatMessage assistant } &&
            (assistant.IsCanceled || assistant.ErrorMessageKey is not null || assistant.FinishedAt == default))
        {
            return CompressionBoundary.Through(target);
        }

        return null;
    }

    /// <inheritdoc />
    public void Resume(ChatContext chatContext)
    {
        if (!CanResume(chatContext)) return;

        EnsureDrainHook(chatContext);
        chatContext.PendingInputs.ResumeDrain();
        var customAssistant = _settings.Model.SelectedCustomAssistant;
        chatContext.TryExecute(
            async cancellationToken =>
            {
                // A preceding branch choice can select a stored turn before its view has loaded it.
                var tail = chatContext.Data.SelectedNodes[^1];
                if (!tail.IsMessageLoaded)
                {
                    await chatContext.EnsureTurnLoadedAsync(tail.Turn, cancellationToken);
                }

                var boundary = GetResumeBoundary(chatContext.Data);
                if (boundary is null && chatContext.PendingInputs.WaitingCount == 0) return;

                await chatContext.DispatchAsync(() => chatContext.Data.Metadata.TouchUserMessage());
                await DrainPendingWorkAsync(
                    chatContext,
                    cancellationToken,
                    boundary is { } target ? (target, customAssistant) : null);
            },
            _logger.ToExceptionHandler());
    }

    /// <inheritdoc />
    public bool RemovePendingInput(ChatContext chatContext, Guid itemId)
    {
        if (!chatContext.PendingInputs.TryRemove(itemId, out var removed))
        {
            return false;
        }

        DisposeVisualAnchors(removed.Message);
        return true;
    }

    /// <inheritdoc />
    public void ClearPendingInputs(ChatContext chatContext)
    {
        foreach (var item in chatContext.PendingInputs.ClearAllUserItems())
        {
            DisposeVisualAnchors(item.Message);
        }
    }

    internal static void ClearQueuedInputs(ChatContext chatContext)
    {
        foreach (var item in chatContext.PendingInputs.ClearQueuedItems())
        {
            DisposeVisualAnchors(item.Message);
        }
    }

    /// <inheritdoc />
    public Task<bool> EditAsync(ChatContext chatContext, ChatMessageNode oldNode, UserChatMessage newMessage)
    {
        if (!oldNode.IsTurnStart)
        {
            throw new InvalidOperationException("Only turn-starting user messages can be edited.");
        }

        EnsureDrainHook(chatContext);
        var chatData = chatContext.Data;
        var customAssistant = _settings.Model.SelectedCustomAssistant;
        return chatContext.TryStartAsync(
            () =>
            {
                // A branch choice can be queued ahead of this edit. Reject a stale draft
                // here, in the same serial operation that would publish its new branch.
                if (!chatData.SelectedNodes.Contains(oldNode)) return null;

                var node = StartUserTurn(chatContext, newMessage, oldNode);
                chatData.Metadata.TouchUserMessage();
                return node;
            },
            async (userNode, cancellationToken) =>
            {
                using var activity = _activitySource.StartActivity();
                activity?.SetTag("chat.context.id", chatData.Metadata.Id);

                try
                {
                    await _visualService.AdvanceTurnAsync(chatContext.VisualState, cancellationToken);
                    userNode.StatisticsTurnEventId = await _statisticsRecorder.RecordTurnAsync(
                        chatData,
                        userNode,
                        StatisticsTurnKind.Edit,
                        cancellationToken);
                    using var turnScope = BeginStatisticsTurn(userNode.StatisticsTurnEventId);

                    if (customAssistant is null)
                    {
                        await chatContext.DispatchAsync(() => chatData.Append(userNode, CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
                        return;
                    }

                    var appendTailNode = await ProcessUserChatMessageAsync(chatContext, customAssistant, userNode, cancellationToken);

                    var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
                    var assistantNode = await chatContext.DispatchAsync(() => chatData.Append(appendTailNode, assistantChatMessage));

                    var systemPromptOverride = newMessage.As<UserStrategyChatMessage>()?.Strategy.SystemPrompt;
                    await GenerateAsync(
                        chatContext,
                        customAssistant,
                        assistantNode,
                        CompressionBoundary.Before(userNode),
                        systemPromptOverride: systemPromptOverride,
                        cancellationToken: cancellationToken);
                }
                finally
                {
                    DisposeVisualAnchors(newMessage);
                }

                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler(),
            requiresBranchChange: true);
    }

    public void Retry(ChatContext chatContext, ChatMessageNode node)
    {
        if (node.Message.Role != MEAI.ChatRole.Assistant)
        {
            throw new InvalidOperationException("Only assistant messages can be retried.");
        }

        EnsureDrainHook(chatContext);
        var branchTarget = ResolveRetryTarget(node);
        var chatData = chatContext.Data;
        var customAssistant = _settings.Model.SelectedCustomAssistant;

        chatContext.TryExecute(
            async cancellationToken =>
            {
                // Earlier branch choices have settled and this operation now owns the path.
                if (!chatData.SelectedNodes.Contains(node)) return;

                using var activity = _activitySource.StartActivity();
                activity?.SetTag("chat.context.id", chatData.Metadata.Id);

                await chatContext.DispatchAsync(() => chatContext.SetTurnApproval(branchTarget.Turn, CreateApprovalState(chatContext)));
                await _visualService.AdvanceTurnAsync(chatContext.VisualState, cancellationToken);
                await chatContext.DispatchAsync(() => chatData.Metadata.TouchUserMessage());
                if (customAssistant is null)
                {
                    await chatContext.DispatchAsync(() => chatData.CreateBranchOn(
                        branchTarget,
                        CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
                    return;
                }

                var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
                var userNode = branchTarget.Turn?.UserNode;
                var assistantNode = await chatContext.DispatchAsync(() => chatData.CreateBranchOn(branchTarget, assistantChatMessage));

                var turnEventId = await _statisticsRecorder.RecordTurnAsync(
                    chatData,
                    userNode,
                    StatisticsTurnKind.Retry,
                    cancellationToken);
                using var turnScope = BeginStatisticsTurn(turnEventId);

                await GenerateAsync(
                    chatContext,
                    customAssistant,
                    assistantNode,
                    CompressionBoundary.Before(userNode ?? assistantNode),
                    cancellationToken: cancellationToken);

                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler(),
            requiresBranchChange: true);
    }

    private static ChatMessageNode ResolveRetryTarget(ChatMessageNode node)
    {
        if (node.Turn is not { } turn)
        {
            return node;
        }

        var earliestAssistant = node;
        for (var current = node; current is not null && ReferenceEquals(current.Turn, turn); current = current.Parent)
        {
            if (current.MessageKind == ChatMessageKind.Assistant)
            {
                earliestAssistant = current;
            }
        }

        return earliestAssistant;
    }

    public void Continue(ChatContext chatContext, ChatMessageNode node)
    {
        if (node.Message.Role != MEAI.ChatRole.Assistant)
        {
            throw new InvalidOperationException("Only assistant messages can be continued.");
        }

        if (chatContext.IsBusy)
        {
            return;
        }

        EnsureDrainHook(chatContext);
        var chatData = chatContext.Data;
        var customAssistant = _settings.Model.SelectedCustomAssistant;

        chatContext.TryExecute(
            async cancellationToken =>
            {
                if (chatData.ContinuationTarget != node) return;
                await chatContext.DispatchAsync(() => chatData.Metadata.TouchUserMessage());
                await ContinueResponseAsync(
                    chatContext,
                    customAssistant,
                    CompressionBoundary.Through(node),
                    cancellationToken);
                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler());
    }

    private async Task ContinueResponseAsync(
        ChatContext chatContext,
        CustomAssistant? customAssistant,
        CompressionBoundary boundary,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        using var activity = _activitySource.StartActivity();
        activity?.SetTag("chat.context.id", chatData.Metadata.Id);

        var (assistantNode, turnEventId) = await chatContext.DispatchAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var tail = chatData.SelectedNodes[^1];
            chatData.RecordPathChoices(tail);
            chatContext.SetTurnApproval(tail.Turn, CreateApprovalState(chatContext));
            var message = customAssistant is null
                ? CreateCustomAssistantNotSelectedErrorAssistantChatMessage()
                : new AssistantChatMessage { IsBusy = true };
            return (chatData.Append(tail, message), tail.FindStatisticsTurnEventId());
        });

        if (customAssistant is null) return;

        using var turnScope = BeginStatisticsTurn(turnEventId);
        await GenerateAsync(
            chatContext,
            customAssistant,
            assistantNode,
            boundary,
            purpose: StatisticsModelInvocationPurpose.ContinueResponse,
            cancellationToken: cancellationToken);
    }

    public void CompactContext()
    {
        var chatContext = _chatContextManager.Current;
        if (chatContext.IsBusy)
        {
            return;
        }

        var chatData = chatContext.Data;
        var assistant = _settings.Model.SelectedCustomAssistant;

        chatContext.TryExecute(
            async cancellationToken =>
            {
                using var activity = _activitySource.StartActivity();
                activity?.SetTag("chat.context.id", chatData.Metadata.Id);

                var appendTailNode = await chatContext.DispatchAsync(() =>
                {
                    var tail = chatData.SelectedNodes[^1];
                    chatData.RecordPathChoices(tail);
                    return tail;
                });

                if (assistant is null)
                {
                    await chatContext.DispatchAsync(() => chatData.Append(
                        appendTailNode,
                        CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
                    return;
                }

                GenerationContext? generationContext = null;
                try
                {
                    generationContext = await CreateGenerationContextAsync(
                        chatContext,
                        appendTailNode,
                        assistant,
                        null,
                        cancellationToken,
                        isConversationTurn: false);
                    await chatContext.DispatchAsync(() => chatContext.GenerationContext = generationContext);
                    await EnsureVisualContextResetNoticeAsync(chatContext, generationContext, null, cancellationToken);
                    await CompactContextAsync(
                        chatContext,
                        generationContext,
                        ContextCompressionTrigger.Manual,
                        CompressionBoundary.Through(generationContext.AppendTailNode),
                        cancellationToken);
                }
                finally
                {
                    await chatContext.DispatchAsync(() =>
                    {
                        if (ReferenceEquals(chatContext.GenerationContext, generationContext))
                        {
                            chatContext.GenerationContext = null;
                        }
                    });
                    if (generationContext is not null)
                    {
                        await generationContext.DisposeAsync();
                    }
                }
            },
            _logger.ToExceptionHandler());
    }

    private void EnsureDrainHook(ChatContext chatContext)
    {
        chatContext.DrainRequested ??= TryAutoStartPendingDrain;
    }

    private async Task HandleBackgroundJobCompletedAsync(ChatBackgroundJob job, long hardCancelEpoch)
    {
        var targetContext = job.OwnerContext;
        if (job.ResultRecord?.Result is ChatAttachment attachment)
        {
            var (contents, output) = await targetContext.DispatchAsync(() =>
                ChatHistoryBuilder.CaptureAttachmentOutput(attachment, _modAttachmentRegistry));
            job.Output = output;
            if (attachment is ModAttachment or TextAttachment)
            {
                // Freeze the handler's output before the mod can unload. The job keeps its
                // lookup text; the wake needs the ordered blocks only when they carry media.
                var record = job.ResultRecord;
                job.ResultRecord = null;
                if (contents.Any(static part => part is MEAI.DataContent or MEAI.UriContent))
                {
                    try
                    {
                        job.ResultRecord = await ToolResultCapture.CaptureAsync(
                            record with { Result = contents },
                            _blobStorage,
                            CancellationToken.None,
                            targetContext.WorkingDirectory);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to capture attachment for job {JobId}.", job.JobId);
                        job.Output += "\nTool attachment unavailable.";
                    }
                }
            }
        }

        var notification = new ChatBackgroundJobNotification(
            job.JobId,
            job.ToolName,
            job.Label,
            job.IsSuccess,
            job.Output,
            job.ErrorMessage,
            job.FinishedAt ?? DateTimeOffset.UtcNow)
        {
            StoppedEpoch = job.IsAutoWakeSuppressed ? hardCancelEpoch : null,
            ResultRecord = job.ResultRecord,
            RenderPage = job.RenderPage
        };
        job.RenderPage = null;
        EnsureDrainHook(targetContext);
        targetContext.PendingInputs.EnqueueJobResult(notification, hardCancelEpoch);
    }

    private void TryAutoStartPendingDrain(ChatContext chatContext)
    {
        if (!chatContext.HasForegroundOperation) StartPendingDrainOperation(chatContext);
    }

    private bool StartPendingDrainOperation(ChatContext chatContext, bool isUserInitiated = false)
    {
        if (!chatContext.PendingInputs.HasPendingWork(canStartTurn: !chatContext.HasActiveBackgroundJobsForCurrentTurn))
        {
            return false;
        }

        return chatContext.TryExecute(
            async cancellationToken =>
            {
                if (isUserInitiated)
                {
                    await chatContext.DispatchAsync(() => chatContext.Data.Metadata.TouchUserMessage());
                }

                await DrainPendingWorkAsync(chatContext, cancellationToken);
            },
            _logger.ToExceptionHandler());
    }

    private async Task DrainPendingWorkAsync(
        ChatContext chatContext,
        CancellationToken cancellationToken,
        (CompressionBoundary Boundary, CustomAssistant? Assistant)? resume = null)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var (wakes, steers, queued) = chatContext.PendingInputs.TakeNext(
                canStartTurn: resume is null && !chatContext.HasActiveBackgroundJobsForCurrentTurn);

            if (wakes.Count > 0)
            {
                await ExecuteWakeTurnAsync(chatContext, wakes, cancellationToken);
                resume = null;
                continue;
            }

            if (steers.Count > 0)
            {
                // Selection is not delivery. A withdrawn or demoted Steer cannot replace the interrupted reply.
                if (await ExecuteSteersInCurrentTurnAsync(chatContext, steers, cancellationToken))
                {
                    resume = null;
                }

                continue;
            }

            if (resume is { } continuation)
            {
                await ContinueResponseAsync(chatContext, continuation.Assistant, continuation.Boundary, cancellationToken);
                resume = null;
                continue;
            }

            if (queued is null) break;

            try
            {
                await ExecuteQueuedUserTurnAsync(chatContext, queued, cancellationToken);
            }
            finally
            {
                DisposeVisualAnchors(queued.Message);
            }
        }
    }

    // Direct sends, edits and dequeued messages all enter the tree here. Take the default
    // before publishing the node, never when a message is merely waiting in the tray.
    private ChatMessageNode StartUserTurn(ChatContext chatContext, UserChatMessage message, ChatMessageNode? editedNode = null)
    {
        var approvalState = CreateApprovalState(chatContext);
        var node = editedNode is null
            ? chatContext.Data.StartTurn(message)
            : editedNode.Data.CreateBranchOn(editedNode, message);
        chatContext.SetTurnApproval(node.Turn, approvalState);
        return node;
    }

    private async Task ExecuteQueuedUserTurnAsync(
        ChatContext chatContext,
        ChatPendingInputItem item,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        var message = item.Message;
        var (userNode, titleInput, summary) = await chatContext.DispatchAsync(() =>
        {
            var shouldCreateTitle = !chatData.HasHistory && string.IsNullOrWhiteSpace(chatData.Metadata.Topic);
            var resolvedTitleInput = shouldCreateTitle ? GetTitleInput(message) : null;
            var appendedUser = StartUserTurn(chatContext, message);
            if (resolvedTitleInput is not null)
            {
                chatData.Metadata.Rename(
                    string.Join(" ", resolvedTitleInput.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
            }

            return (appendedUser, resolvedTitleInput, chatData.Metadata.Topic);
        });

        using var activity = _activitySource.StartActivity();
        activity?.SetTag("chat.context.id", chatData.Metadata.Id);

        await ExecuteUserTurnCoreAsync(
            chatContext,
            message,
            userNode,
            titleInput,
            summary,
            item.CustomAssistant ?? _settings.Model.SelectedCustomAssistant,
            StatisticsTurnKind.Send,
            cancellationToken);
    }

    private async Task RecordSteerAsync(ChatContext chatContext, ChatMessageNode userNode, CancellationToken cancellationToken)
    {
        // Record only delivered messages. A null result (statistics disabled or unavailable)
        // also replaces the previous ID so new work cannot be charged to an older request.
        userNode.StatisticsTurnEventId = await _statisticsRecorder.RecordTurnAsync(
            chatContext.Data,
            userNode,
            StatisticsTurnKind.Send,
            cancellationToken);
    }

    private async Task<ChatMessageNode> PrepareSteerAsync(
        ChatContext chatContext,
        ChatMessageNode userNode,
        CustomAssistant? assistant,
        CancellationToken cancellationToken)
    {
        try
        {
            await RecordSteerAsync(chatContext, userNode, cancellationToken);
            if (assistant is null) return userNode;

            using var turnScope = BeginStatisticsTurn(userNode.StatisticsTurnEventId);
            return await ProcessUserChatMessageAsync(chatContext, assistant, userNode, cancellationToken);
        }
        finally
        {
            DisposeVisualAnchors((UserChatMessage)userNode.Message);
        }
    }

    private async Task<bool> ExecuteSteersInCurrentTurnAsync(
        ChatContext chatContext,
        IReadOnlyList<ChatPendingInputItem> steers,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        var lastUserNode = default(ChatMessageNode);
        var lastAssistant = default(CustomAssistant);
        var firstInjectedNode = default(ChatMessageNode);
        foreach (var steer in steers)
        {
            var userNode = await chatContext.DispatchAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!chatContext.PendingInputs.TryTakeSteer(steer)) return null;

                var tail = chatData.SelectedNodes[^1];
                if (chatContext.CurrentApprovalState is null)
                {
                    // A resumed Steer reuses the tail's turn. Snapshot the default before Append publishes the message.
                    chatContext.SetTurnApproval(tail.Turn, CreateApprovalState(chatContext));
                }

                chatData.RecordPathChoices(tail);
                return chatData.Append(tail, steer.Message);
            });
            if (userNode is null) continue;

            firstInjectedNode ??= userNode;
            lastAssistant = steer.CustomAssistant ?? _settings.Model.SelectedCustomAssistant;
            lastUserNode = await PrepareSteerAsync(chatContext, userNode, lastAssistant, cancellationToken);
        }

        if (lastUserNode is null)
        {
            return false;
        }

        using var activity = _activitySource.StartActivity();
        activity?.SetTag("chat.context.id", chatData.Metadata.Id);
        if (lastAssistant is null)
        {
            await chatContext.DispatchAsync(() => chatData.Append(lastUserNode, CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
            return true;
        }

        var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
        var assistantNode = await chatContext.DispatchAsync(() => chatData.Append(lastUserNode, assistantChatMessage));
        using var generationScope = BeginStatisticsTurn(lastUserNode.FindStatisticsTurnEventId());
        await GenerateAsync(
            chatContext,
            lastAssistant,
            assistantNode,
            CompressionBoundary.Before(firstInjectedNode ?? lastUserNode),
            cancellationToken: cancellationToken);
        return true;
    }

    private async Task ExecuteSteerUserNodeAsync(
        ChatContext chatContext,
        UserChatMessage message,
        ChatMessageNode userNode,
        CustomAssistant? customAssistant,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        await RecordSteerAsync(chatContext, userNode, cancellationToken);
        using var turnScope = BeginStatisticsTurn(userNode.StatisticsTurnEventId);

        if (customAssistant is null)
        {
            await chatContext.DispatchAsync(() => chatData.Append(userNode, CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
            return;
        }

        var appendTailNode = await ProcessUserChatMessageAsync(chatContext, customAssistant, userNode, cancellationToken);
        var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
        var assistantNode = await chatContext.DispatchAsync(() => chatData.Append(appendTailNode, assistantChatMessage));
        var systemPromptOverride = message.As<UserStrategyChatMessage>()?.Strategy.SystemPrompt;
        await GenerateAsync(
            chatContext,
            customAssistant,
            assistantNode,
            CompressionBoundary.Before(userNode),
            systemPromptOverride: systemPromptOverride,
            cancellationToken: cancellationToken);
    }

    private async Task ExecuteUserTurnCoreAsync(
        ChatContext chatContext,
        UserChatMessage message,
        ChatMessageNode userNode,
        string? titleInput,
        string? summary,
        Assistant? assistant,
        StatisticsTurnKind turnKind,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        if (titleInput is { Length: > 0 } && assistant is not null && _settings.ChatWindow.AutomaticallyGenerateTitle)
        {
            chatContext
                .RunBackgroundAsync(
                    token => GenerateTopicAsync(assistant, titleInput, chatContext, summary, token),
                    CancellationToken.None)
                .Detach(_logger.ToExceptionHandler());
        }

        await _visualService.AdvanceTurnAsync(chatContext.VisualState, cancellationToken);
        userNode.StatisticsTurnEventId = await _statisticsRecorder.RecordTurnAsync(
            chatData,
            userNode,
            turnKind,
            cancellationToken);
        using var turnScope = BeginStatisticsTurn(userNode.StatisticsTurnEventId);

        if (assistant is null)
        {
            await chatContext.DispatchAsync(() => chatData.Append(userNode, CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
            return;
        }

        var appendTailNode = await ProcessUserChatMessageAsync(chatContext, assistant, userNode, cancellationToken);

        var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
        var assistantNode = await chatContext.DispatchAsync(() => chatData.Append(appendTailNode, assistantChatMessage));

        var systemPromptOverride = message.As<UserStrategyChatMessage>()?.Strategy.SystemPrompt;
        await GenerateAsync(
            chatContext,
            assistant,
            assistantNode,
            CompressionBoundary.Before(userNode),
            systemPromptOverride: systemPromptOverride,
            cancellationToken: cancellationToken);
    }

    private async Task ExecuteWakeTurnAsync(
        ChatContext chatContext,
        IReadOnlyList<ChatBackgroundJobNotification> wakes,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        var customAssistant = _settings.Model.SelectedCustomAssistant;

        // An idle wake appends its pages before GenerateAsync creates the receiving session.
        var contextLimit = customAssistant?.Configuration.ContextLimit ?? 0;
        var appended = await chatContext.DispatchAsync(() =>
            chatContext.AppendBackgroundJobNotifications(wakes, contextLimit));
        if (appended is not { } batch || !wakes.Any(static wake => wake.ShouldWakeModel))
        {
            return;
        }

        using var activity = _activitySource.StartActivity();
        activity?.SetTag("chat.context.id", chatData.Metadata.Id);

        await _visualService.AdvanceTurnAsync(chatContext.VisualState, cancellationToken);

        if (customAssistant is null)
        {
            await chatContext.DispatchAsync(() =>
                chatData.Append(batch.Last, CreateCustomAssistantNotSelectedErrorAssistantChatMessage()));
            return;
        }

        var assistantChatMessage = new AssistantChatMessage { IsBusy = true };
        var assistantNode = await chatContext.DispatchAsync(() => chatData.Append(batch.Last, assistantChatMessage));

        using var turnScope = BeginStatisticsTurn(batch.Last.FindStatisticsTurnEventId());
        await GenerateAsync(
            chatContext,
            customAssistant,
            assistantNode,
            CompressionBoundary.Before(batch.First),
            cancellationToken: cancellationToken);
    }

    private async Task<(
        AssistantChatMessage Message,
        ChatMessageNode Node,
        CompressionBoundary Boundary)?> InjectSteersAndWakesIfAnyAsync(
        ChatContext chatContext,
        GenerationContext generationContext,
        AssistantChatMessage currentAssistantMessage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (wakes, steers) = chatContext.PendingInputs.TakeForInjection();
        ChatMessageNode? firstInjectedNode = null;

        if (wakes.Count > 0)
        {
            await chatContext.DispatchAsync(() => AppendWakes(wakes));
        }

        foreach (var steer in steers)
        {
            var userNode = await chatContext.DispatchAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!chatContext.PendingInputs.TryTakeSteer(steer)) return null;

                if (firstInjectedNode is null && chatContext.PendingInputs.HasPendingWakes)
                {
                    AppendWakes(chatContext.PendingInputs.TakeAllWakeNotifications());
                }

                return Append(steer.Message);
            });
            if (userNode is null) continue;

            var assistant = steer.CustomAssistant ??
                generationContext.Assistant as CustomAssistant ?? _settings.Model.SelectedCustomAssistant;
            var processedTail = await PrepareSteerAsync(chatContext, userNode, assistant, cancellationToken);
            if (!ReferenceEquals(processedTail, userNode))
            {
                await chatContext.DispatchAsync(() => generationContext.AdvanceAppendTailNode(processedTail));
            }
        }

        if (firstInjectedNode is null) return null;

        var nextAssistantMessage = new AssistantChatMessage { IsBusy = true };
        var nextAssistantNode = await chatContext.DispatchAsync(() => generationContext.Append(nextAssistantMessage));
        return (nextAssistantMessage, nextAssistantNode, CompressionBoundary.Before(firstInjectedNode));

        void AppendWakes(IReadOnlyList<ChatBackgroundJobNotification> results)
        {
            var contextLimit = generationContext.Session.Configuration.ContextLimit;
            var messages = BackgroundJobNotificationChatMessage.CreateBatch(results, contextLimit, chatContext);
            foreach (var wake in messages)
            {
                Append(wake);
            }
        }

        // The selected steers can be paused, withdrawn or moved to Queue before
        // publication. Only seal this reply when a message actually joins the turn.
        ChatMessageNode Append(ChatMessage message)
        {
            if (firstInjectedNode is null)
            {
                currentAssistantMessage.FinishedAt = DateTimeOffset.UtcNow;
                currentAssistantMessage.IsBusy = false;
            }

            var node = generationContext.Append(message);
            firstInjectedNode ??= node;
            return node;
        }
    }

    private static AssistantChatMessage CreateCustomAssistantNotSelectedErrorAssistantChatMessage() =>
        new()
        {
            ErrorMessageKey = new DynamicLocaleKey(LocaleKey.ChatService_Error_CustomAssistantNotSelected),
            FinishedAt = DateTimeOffset.UtcNow,
        };

    private async Task<ChatMessageNode> ProcessUserChatMessageAsync(
        ChatContext chatContext,
        Assistant assistant,
        ChatMessageNode userNode,
        CancellationToken cancellationToken)
    {
        var chatData = chatContext.Data;
        var userChatMessage = (UserChatMessage)userNode.Message;
        var appendTailNode = userNode;
        using var activity = _activitySource.StartActivity();
        activity?.SetTag("chat.context.id", chatData.Metadata.Id);

        await PrepareModAttachmentsAsync(chatContext, userNode, userChatMessage, cancellationToken);

        var visualElementAttachments = userChatMessage
            .Attachments
            .AsValueEnumerable()
            .OfType<VisualElementAttachment>()
            .ToArray();
        await RecordImageAttachmentStatisticsAsync(chatData, userChatMessage);
        if (visualElementAttachments.Length == 0) return appendTailNode;

        var analyzingContextMessage = new ActionChatMessage(
            TablerIconKind.ListSearch,
            LocaleKey.ActionChatMessage_Header_AnalyzingContext)
        {
            IsBusy = true
        };

        try
        {
            appendTailNode = await chatContext.DispatchAsync(() => chatData.Append(userNode, analyzingContextMessage));

            var approximateTokenLimit = ((assistant as CustomAssistant)?.VisualContextLengthLimit ?? VisualContextLengthLimit.Balanced).ToTokenLimit();
            var validAttachments = new List<VisualElementAttachment>(visualElementAttachments.Length);
            var anchors = new List<RemoteVisualAnchor>(visualElementAttachments.Length);
            foreach (var attachment in visualElementAttachments)
            {
                if (!attachment.IsElementValid || attachment.Anchor is not { } anchor) continue;

                var destinationAnchor = await _visualService.MoveAnchorAsync(
                    chatContext.VisualState,
                    anchor,
                    cancellationToken: cancellationToken);
                if (!ReferenceEquals(anchor, destinationAnchor))
                {
                    await chatContext.DispatchAsync(() => attachment.ReplaceAnchor(anchor, destinationAnchor));
                }

                validAttachments.Add(attachment);
                anchors.Add(destinationAnchor);
            }

            if (anchors.Count == 0) return appendTailNode;

            using var scanScope = _visualContextScanEffect.Begin(cancellationToken);
            var (visualContextId, response) = await _visualService.BuildAnchorsAsync(
                chatContext.VisualState,
                anchors,
                new VisualQueryRequest(),
                targetTokenBudget: approximateTokenLimit,
                scanScope: scanScope,
                cancellationToken: cancellationToken);
            scanScope.Complete();
            await chatContext.DispatchAsync(() =>
            {
                validAttachments[0].Content = new PromptText(response.Content);
                for (var index = 1; index < validAttachments.Count; index++)
                {
                    validAttachments[index].Content = null;
                }

                if (response.RepresentedTargetCount > 0)
                {
                    userChatMessage.VisualContextId = visualContextId;
                }

                userNode.NotifyMessageChanged(isDurable: true);
            });

            await _statisticsRecorder.RecordVisualContextAsync(
                new StatisticsVisualContextDraft(
                    _currentTurnEventId.Value,
                    chatData.Metadata.Id,
                    StatisticsVisualContextSource.AutomaticAttachmentProcessing,
                    ElementCount: response.RepresentedTargetCount),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            ex = ChatExceptionNormalizer.Handle(ex, null);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message.Trim());
            await chatContext.DispatchAsync(() => analyzingContextMessage.ErrorMessageKey = ex.GetFriendlyMessage());
            _logger.LogError(ex, "Error analyzing visual tree");
        }
        finally
        {
            await chatContext.DispatchAsync(() =>
            {
                analyzingContextMessage.FinishedAt = DateTimeOffset.UtcNow;
                analyzingContextMessage.IsBusy = false;
            });
        }

        return appendTailNode;
    }

    private async Task PrepareModAttachmentsAsync(
        ChatContext chatContext,
        ChatMessageNode userNode,
        UserChatMessage userChatMessage,
        CancellationToken cancellationToken)
    {
        var modAttachments = userChatMessage.Attachments.AsValueEnumerable().OfType<ModAttachment>().ToArray();
        if (modAttachments.Length == 0)
        {
            return;
        }

        List<(ModAttachment Attachment, ModAttachmentPrepareContext Context)>? pendingUpdates = null;
        foreach (var attachment in modAttachments)
        {
            if (!_modAttachmentRegistry.TryGetHandler(attachment.TypeId, out var handler))
            {
                continue;
            }

            var prepareContext = new ModAttachmentPrepareContext(chatContext, attachment);
            try
            {
                await handler.PrepareAsync(attachment, prepareContext, cancellationToken);
                if (prepareContext.HasChanges)
                {
                    (pendingUpdates ??= []).Add((attachment, prepareContext));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to prepare mod attachment {TypeId}", attachment.TypeId);
            }
        }

        if (pendingUpdates is not { Count: > 0 })
        {
            return;
        }

        await chatContext.DispatchAsync(() =>
        {
            foreach (var (attachment, prepareContext) in pendingUpdates)
            {
                prepareContext.ApplyTo(attachment);
            }

            userNode.NotifyMessageChanged(isDurable: true);
        });
    }

    private string? GetModAttachmentSummary(ModAttachment attachment)
    {
        if (!_modAttachmentRegistry.TryGetHandler(attachment.TypeId, out var handler))
        {
            return null;
        }

        try
        {
            return handler.GetSummaryText(attachment);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to get summary text for mod attachment {TypeId}", attachment.TypeId);
            return null;
        }
    }

    private static void DisposeVisualAnchors(UserChatMessage message)
    {
        foreach (var attachment in message.Attachments.OfType<VisualElementAttachment>()) attachment.Dispose();
    }

    private async Task<(IServiceProvider Services, IChatPluginScope? Scope)> BuildRunServicesAsync(
        ModelSession session,
        ChatContext chatContext,
        ChatMessageNode appendTailNode,
        Assistant assistant,
        CancellationToken cancellationToken)
    {
        using var activity = _activitySource.StartActivity();

        var services = new ServiceCollection();
        services.AddSingleton<IChatService>(this);
        services.AddSingleton(session.ChatClient);
        services.AddSingleton(session);
        services.AddSingleton(_chatContextManager);
        services.AddSingleton(chatContext);
        services.AddSingleton(assistant);

        // An outstanding consent card uses the same defaults and local acknowledgement
        // as the toolbar, even after its foreground generation has finished.
        services.AddSingleton(_settings);
        services.AddSingleton(_ => _serviceProvider.GetRequiredService<PersistentState>());

        services.AddTransient<IChatPluginDisplaySink>(static x =>
            (x.GetRequiredService<ChatContext>().GenerationContext?.FunctionCallContext.Value ?? FunctionCallContext.Current)?.DisplaySink ??
            throw new InvalidOperationException($"No {nameof(IChatPluginDisplaySink)} is available in current function call context."));
        services.AddTransient<IChatPluginUserInterface>(static x =>
            x.GetRequiredService<ChatContext>().GenerationContext?.FunctionCallContext.Value ??
            FunctionCallContext.Current ??
            throw new InvalidOperationException($"No {nameof(IChatPluginUserInterface)} is available in current function call context."));
        services.AddTransient<IChatPluginExecutionContext>(static x =>
            x.GetRequiredService<ChatContext>().GenerationContext?.FunctionCallContext.Value ??
            FunctionCallContext.Current ??
            throw new InvalidOperationException($"No {nameof(IChatPluginExecutionContext)} is available in current function call context."));
        services.AddTransient<IStorageProvider>(_ =>
            _serviceProvider.GetService<ChatWindow>()?.StorageProvider ?? App.StorageProvider);

        IChatPluginScope? chatPluginScope = null;
        var customAssistant = assistant as CustomAssistant;
        if (session.Configuration.SupportsToolCall && (customAssistant?.IsToolCallEnabled ?? true))
        {
            var toolRulesets = _toolRulesetRegistry.BuildRulesets(
                new ChatToolRulesetContext(session.Configuration, chatContext, appendTailNode, customAssistant));

            chatPluginScope = await _chatPluginManager.CreateScopeAsync(
                session.Configuration,
                chatContext,
                appendTailNode,
                toolRulesets,
                cancellationToken);
            services.AddSingleton(chatPluginScope);
            activity?.SetTag("plugins.count", chatPluginScope.Plugins.Count);
        }

        return (services.BuildServiceProvider(), chatPluginScope);
    }

    private GenerationApprovalState CreateApprovalState(ChatContext chatContext)
    {
        return chatContext.InheritedApprovalState ?? new GenerationApprovalState(_settings.Plugin.ApprovalMode);
    }

    private async Task<GenerationContext> CreateGenerationContextAsync(
        ChatContext chatContext,
        ChatMessageNode appendTailNode,
        Assistant assistant,
        string? systemPromptOverride,
        CancellationToken cancellationToken,
        bool isConversationTurn = true)
    {
        var approvalState = chatContext.CurrentApprovalState ?? CreateApprovalState(chatContext);
        var session = _modelSessionFactory.Create(assistant);
        IServiceProvider? runServices = null;
        try
        {
            if (appendTailNode.Turn is { } turn)
            {
                await chatContext.EnsureTurnLoadedAsync(turn, cancellationToken);
            }

            var (services, pluginScope) = await BuildRunServicesAsync(session, chatContext, appendTailNode, assistant, cancellationToken);
            runServices = services;
            cancellationToken.ThrowIfCancellationRequested();

            var customAssistant = assistant as CustomAssistant;
            var toolCallStatus = !session.Configuration.SupportsToolCall ? ToolCallStatus.NotSupported :
                customAssistant?.IsToolCallEnabled == false ? ToolCallStatus.Disabled : ToolCallStatus.Enabled;
            var promptRenderer = new ScopedPromptRenderer(
                SystemPromptPlaceholderSource.Shared,
                new PromptPlaceholderContext(
                    SkillsPromptResolver: () => _skillPromptProvider.GetPrompt(toolCallStatus),
                    WorkingDirectoryResolver: () => chatContext.WorkingDirectory));

            string systemPromptTemplate;
            if (systemPromptOverride is null)
            {
                var promptId = customAssistant?.SystemPromptId ?? Guid.Empty;
                var resolvedPrompt = await _promptService.GetPromptAsync(promptId, cancellationToken) ?? _promptService.DefaultPrompt;
                systemPromptTemplate = resolvedPrompt.Template;
            }
            else
            {
                systemPromptTemplate = systemPromptOverride;
            }

            return new GenerationContext(
                services,
                session,
                pluginScope,
                promptRenderer,
                promptRenderer.RenderSystemPrompt(systemPromptTemplate),
                session.Configuration.InputModalities,
                customAssistant is not null
                    ? ContextUsageSnapshot.NormalizeCompressionThresholdPercentage(customAssistant.ContextCompressionThreshold)
                    : ContextUsageSnapshot.DefaultCompressionThresholdPercentage,
                customAssistant?.MaxContextRounds ?? -1,
                approvalState,
                isConversationTurn,
                appendTailNode,
                assistant);
        }
        catch
        {
            if (runServices is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (runServices is IDisposable disposable)
            {
                disposable.Dispose();
            }

            session.Dispose();
            throw;
        }
    }

    public async Task<ChatGenerationResult> GenerateAsync(
        ChatContext chatContext,
        Assistant assistant,
        ChatMessageNode assistantNode,
        CompressionBoundary compressionBoundary,
        string? systemPromptOverride = null,
        bool enableNotifications = true,
        StatisticsModelInvocationPurpose purpose = StatisticsModelInvocationPurpose.ChatResponse,
        CancellationToken cancellationToken = default)
    {
        var chatData = chatContext.Data;
        var assistantChatMessage = (AssistantChatMessage)assistantNode.Message;
        Activity? activity = null;
        GenerationContext? generationContext = null;
        var previousTurnEventId = _currentTurnEventId.Value;
        var previousModelInvocationEventId = _currentModelInvocationEventId.Value;
        assistantNode.StatisticsTurnEventId = previousTurnEventId;
        try
        {
            generationContext = await CreateGenerationContextAsync(chatContext, assistantNode, assistant, systemPromptOverride, cancellationToken);
            await chatContext.DispatchAsync(() => chatContext.GenerationContext = generationContext);
            var session = generationContext.Session;
            activity = _activitySource.StartChatActivity("chat", session.Configuration);
            activity?.SetTag("id", chatData.Metadata.Id);
            var hasAttemptedAutomaticCompaction = false;
            var hasAttemptedContextLengthRecovery = false;

            await EnsureVisualContextResetNoticeAsync(chatContext, generationContext, assistantChatMessage, cancellationToken);

            if (assistantChatMessage.HasOutputContent) compressionBoundary = CompressionBoundary.Through(assistantNode);

            if (await ResolvePendingAutomaticCompressionTriggerAsync(chatContext, generationContext.ContextCompressionThreshold, cancellationToken) is
                { } compressionTrigger)
            {
                hasAttemptedAutomaticCompaction = true;
                var compacted = await CompactContextAsync(
                    chatContext,
                    generationContext,
                    compressionTrigger,
                    compressionBoundary,
                    cancellationToken);
                if (!compacted.HasAppliedSummary && compressionTrigger == ContextCompressionTrigger.ContextLengthRecovery)
                {
                    return new ChatGenerationResult(assistantChatMessage, compacted.Error);
                }
            }

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await EnsureVisualContextResetNoticeAsync(chatContext, generationContext, assistantChatMessage, cancellationToken);

                var selection = await ChatHistoryBuilder.SelectContextMessagesAsync(
                    chatContext,
                    generationContext.GetPath(),
                    generationContext.MaxContextRounds,
                    session.Configuration.ContextLimit,
                    cancellationToken);

                ModelInvocationResult invocationResult;
                try
                {
                    invocationResult = await RequestWithImageRecoveryAsync(
                        chatContext,
                        generationContext,
                        selection.Messages,
                        async history =>
                        {
                            var currentScope = session.Configuration.SupportsToolCall
                                ? generationContext.PluginScope
                                : null;
                            var resolvedPrefix = await chatContext.DispatchAsync(() => chatContext.PrefixState.Apply(
                                history,
                                currentScope,
                                new ContextPrefixIdentity(
                                    session.Dialect,
                                    session.Configuration.ModelId,
                                    session.Configuration.SupportsToolCall,
                                    selection.ActiveSummaryNodeId,
                                    selection.WindowStartNodeId),
                                DateTimeOffset.UtcNow));
                            return await GetStreamingChatMessageContentsAsync(
                                generationContext,
                                chatContext,
                                resolvedPrefix.History,
                                resolvedPrefix.Tools,
                                assistantChatMessage,
                                purpose,
                                cancellationToken);
                        },
                        cancellationToken);
                }
                catch (Exception ex) when (!hasAttemptedContextLengthRecovery && IsContextLengthExceeded(ex, session))
                {
                    hasAttemptedContextLengthRecovery = true;
                    if (assistantChatMessage.HasOutputContent) compressionBoundary = CompressionBoundary.Through(assistantNode);
                    var compacted = await CompactContextAsync(
                        chatContext,
                        generationContext,
                        ContextCompressionTrigger.ContextLengthRecovery,
                        compressionBoundary,
                        cancellationToken);
                    if (!compacted.HasAppliedSummary) return new ChatGenerationResult(assistantChatMessage, compacted.Error);

                    await chatContext.DispatchAsync(() =>
                    {
                        assistantChatMessage.FinishedAt = DateTimeOffset.UtcNow;
                        assistantChatMessage.IsBusy = false;
                        assistantChatMessage = new AssistantChatMessage { IsBusy = true };
                        assistantNode = generationContext.Append(assistantChatMessage);
                    });
                    continue;
                }

                await chatContext.ReportContextUsageAsync(
                    invocationResult.Usage,
                    session.Configuration.ModelId,
                    session.Configuration.ContextLimit);

                _currentModelInvocationEventId.Value = invocationResult.InvocationId;
                if (invocationResult.FunctionCalls.Count > 0)
                {
                    if (chatContext.PendingInputs.HasReadySteers)
                    {
                        await AppendSkippedFunctionCallsAsync(generationContext, chatContext, assistantChatMessage, invocationResult);
                    }
                    else
                    {
                        await InvokeFunctionsAsync(
                            generationContext,
                            chatContext,
                            assistantChatMessage,
                            invocationResult,
                            cancellationToken);
                    }
                }

                // Advance only after all tool calls from this response have their results.
                if (assistantChatMessage.HasOutputContent) compressionBoundary = CompressionBoundary.Through(assistantNode);

                var shouldCompact = !hasAttemptedAutomaticCompaction &&
                    chatContext.ContextUsage.Snapshot.HasReachedCompressionThreshold(
                        generationContext.ContextCompressionThreshold);
                var hasAppliedSummary = false;
                if (shouldCompact)
                {
                    hasAttemptedAutomaticCompaction = true;
                    var compacted = await CompactContextAsync(
                        chatContext,
                        generationContext,
                        ContextCompressionTrigger.Automatic,
                        compressionBoundary,
                        cancellationToken);
                    hasAppliedSummary = compacted.HasAppliedSummary;
                    if (!hasAppliedSummary)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }

                var injection = await InjectSteersAndWakesIfAnyAsync(
                    chatContext,
                    generationContext,
                    assistantChatMessage,
                    cancellationToken);
                if (injection is { } next)
                {
                    // Update the caller's execution flow, not the generation shared
                    // with tools that are still running under their original event.
                    _currentTurnEventId.Value = next.Node.StatisticsTurnEventId;
                    assistantChatMessage = next.Message;
                    assistantNode = next.Node;
                    compressionBoundary = next.Boundary;
                    continue;
                }

                if (invocationResult.FunctionCalls.Count > 0)
                {
                    if (hasAppliedSummary)
                    {
                        await chatContext.DispatchAsync(() =>
                        {
                            assistantChatMessage.FinishedAt = DateTimeOffset.UtcNow;
                            assistantChatMessage.IsBusy = false;
                            assistantChatMessage = new AssistantChatMessage { IsBusy = true };
                            assistantNode = generationContext.Append(assistantChatMessage);
                        });
                    }

                    continue;
                }

                if (invocationResult.CompletionInput is { } input &&
                    chatContext is RootChatContext root &&
                    !cancellationToken.IsCancellationRequested)
                {
                    QueueTurnCompletion(root, generationContext, assistantNode, input);
                }

                break;
            }

            if (enableNotifications)
            {
                WeakReferenceMessenger.Default.Send(
                    new FlashChatWindowMessage(assistantChatMessage.Items.LastOrDefault()?.As<AssistantChatMessageTextSpan>()?.Content));
            }
        }
        catch (OperationCanceledException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            await chatContext.DispatchAsync(() => assistantChatMessage.IsCanceled = true);
            throw;
        }
        catch (Exception ex)
        {
            ex = ChatExceptionNormalizer.Handle(ex, generationContext?.Session, new ChatRequestFailureContext(cancellationToken));
            _logger.LogError(ex, "Error generating chat response");
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message.Trim());

            var friendlyMessage = ex.GetFriendlyMessage();
            await chatContext.DispatchAsync(() =>
            {
                assistantChatMessage.Error = ex;
                assistantChatMessage.ErrorMessageKey = friendlyMessage;
            });

            if (enableNotifications) WeakReferenceMessenger.Default.Send(new FlashChatWindowMessage(friendlyMessage.ToString()));
        }
        finally
        {
            _currentTurnEventId.Value = previousTurnEventId;
            _currentModelInvocationEventId.Value = previousModelInvocationEventId;
            await chatContext.DispatchAsync(() =>
            {
                assistantChatMessage.FinishedAt = DateTimeOffset.UtcNow;
                assistantChatMessage.IsBusy = false;
                if (ReferenceEquals(chatContext.GenerationContext, generationContext)) chatContext.GenerationContext = null;
            });
            if (generationContext is not null)
            {
                await generationContext.DisposeAsync();
            }

            activity?.Dispose();
        }

        return new ChatGenerationResult(assistantChatMessage, assistantChatMessage.Error);
    }

    private async ValueTask EnsureVisualContextResetNoticeAsync(
        ChatContext chatContext,
        GenerationContext generationContext,
        AssistantChatMessage? assistantChatMessage,
        CancellationToken cancellationToken)
    {
        var selection = await ChatHistoryBuilder.SelectContextMessagesAsync(
            chatContext,
            generationContext.GetPath(),
            generationContext.MaxContextRounds,
            generationContext.Session.Configuration.ContextLimit,
            cancellationToken);
        var referencedContextIds = VisualContextReferenceTracker.GetActiveContextIds(selection.Messages);
        if (referencedContextIds.Count == 0) return;

        var currentVisualContextId = await _visualService.GetCurrentContextIdAsync(chatContext.VisualState, cancellationToken);
        if (referencedContextIds.All(id => id == currentVisualContextId)) return;

        var resetMessage = new VisualContextResetChatMessage(ChatVisualService.ResetNotice, currentVisualContextId);
        if (assistantChatMessage is null)
        {
            await chatContext.DispatchAsync(() => generationContext.Append(resetMessage));
            return;
        }

        await chatContext.DispatchAsync(() => assistantChatMessage.AddSpan(new AssistantChatMessageVisualContextResetSpan(resetMessage)));
    }

    private static bool IsContextLengthExceeded(Exception exception, ModelSession session) =>
        ChatExceptionNormalizer.GetFinalFailure(ChatExceptionNormalizer.Handle(exception, session))
            is HandledChatException.InvalidRequest.ContextLengthExceeded;

    private async Task<ModelInvocationResult> GetStreamingChatMessageContentsAsync(
        GenerationContext generationContext,
        ChatContext chatContext,
        IList<MEAI.ChatMessage> chatHistory,
        IList<MEAI.AITool>? toolDeclarations,
        AssistantChatMessage assistantChatMessage,
        StatisticsModelInvocationPurpose purpose,
        CancellationToken cancellationToken)
    {
        var session = generationContext.Session;
        var chatData = chatContext.Data;
        var callingToolsActivity = default(IDisposable);
        var span = default(AssistantChatMessageSpan);
        var (checkpointCount, checkpointMetadata) = await chatContext.DispatchAsync(() =>
            (assistantChatMessage.Count, assistantChatMessage.Metadata));

        var assembler = new ResponseAssembler(
            session.Dialect,
            openVisibleBuffer: (isReasoning, block) =>
            {
                if (isReasoning)
                {
                    var reasoningSpan = block.BoundSpan as AssistantChatMessageReasoningSpan ?? OpenSpan<AssistantChatMessageReasoningSpan>();
                    block.BoundSpan = reasoningSpan;
                    return reasoningSpan.ReasoningMarkdownBuilder;
                }

                var textSpan = block.BoundSpan as AssistantChatMessageTextSpan ?? OpenSpan<AssistantChatMessageTextSpan>();
                block.BoundSpan = textSpan;
                return textSpan.ContentMarkdownBuilder;
            },
            onBlockUpdated: block =>
            {
                if (block.BoundSpan is null && block is { IsReasoning: true, Metadata.Count: > 0 })
                {
                    block.BoundSpan = OpenSpan<AssistantChatMessageReasoningSpan>();
                }

                if (block is { BoundSpan: { } boundSpan, Metadata.Count: > 0 })
                {
                    boundSpan.Metadata = block.Metadata;
                }
            });

        var chatOptions = session.CreateChatOptions(
            tools: toolDeclarations,
            toolMode: toolDeclarations is { Count: > 0 } ? MEAI.ChatToolMode.Auto : null);

        await using var statistics = new RequestStatistics(
            this,
            session,
            chatData.Metadata.Id,
            assistantChatMessage.Owner?.Id,
            purpose,
            usage => chatContext.DispatchAsync(() => assistantChatMessage.UsageDetails.Accumulate(usage)));
        var retryActivity = default(IBusyActivity);

        try
        {
            var streamRequest = session.StreamRequestAsync(
                [.. chatHistory],
                chatOptions,
                cancellationToken: cancellationToken);
            await foreach (var update in streamRequest)
            {
                var hasFunctionCallUpdates = update is ChatRequestUpdate.Content callUpdate && session.HasToolCallUpdate(callUpdate.Value);
                var hasGeneratedOutput = update is ChatRequestUpdate.Content output && (HasGeneratedOutput(output.Value) || hasFunctionCallUpdates);
                await statistics.HandleAsync(update, hasGeneratedOutput, cancellationToken);
                if (hasGeneratedOutput)
                {
                    await chatContext.DispatchAsync(() => retryActivity?.Dispose());
                    retryActivity = null;
                }

                switch (update)
                {
                    case ChatRequestUpdate.AttemptFailed failed:
                    {
                        var isImageLimitFailure = IsImageRecoveryFailure(failed.Failure.Exception) &&
                            chatHistory.Any(static message => message.Contents.Any(static item => item is MEAI.DataContent or MEAI.UriContent));
                        if (failed.RetryDelay is not null || isImageLimitFailure)
                        {
                            await chatContext.DispatchAsync(() =>
                            {
                                // Only this request's provisional spans are removed. Previously completed
                                // tool cycles and their results remain on the same message.
                                assistantChatMessage.TruncateSpans(checkpointCount);
                                assistantChatMessage.Metadata = checkpointMetadata;
                                span = null;
                                assembler.Reset();
                                callingToolsActivity?.Dispose();
                                callingToolsActivity = null;
                                if (failed.RetryDelay is not null)
                                {
                                    retryActivity = UpdateRequestRetry(
                                        chatData,
                                        assistantChatMessage,
                                        session.RequestMaxRetries,
                                        retryActivity,
                                        failed);
                                }
                            });
                        }

                        continue;
                    }
                    case ChatRequestUpdate.Content content:
                    {
                        var streamingContent = content.Value;
                        var images = new Dictionary<MEAI.DataContent, FileAttachment>(ReferenceEqualityComparer.Instance);
                        foreach (var item in streamingContent.Contents)
                        {
                            if (item is not MEAI.DataContent dataContent ||
                                dataContent.Data.IsEmpty ||
                                string.IsNullOrEmpty(dataContent.MediaType) ||
                                !FileUtilities.IsOfCategory(dataContent.MediaType, FileTypeCategory.Image) ||
                                (dataContent.AdditionalProperties?.TryGetValue("thumbnail", out var isThumbnail) is true && isThumbnail is not false))
                            {
                                continue;
                            }

                            using var memoryStream = new MemoryStream(dataContent.Data.ToArray());
                            var blob = await _blobStorage.StorageBlobAsync(
                                memoryStream,
                                dataContent.MediaType,
                                cancellationToken: cancellationToken);
                            images[dataContent] = new FileAttachment(
                                new DynamicLocaleKey(string.Empty),
                                blob.LocalPath,
                                blob.Sha256,
                                blob.MimeType);
                        }

                        await chatContext.DispatchAsync(() =>
                        {
                            foreach (var item in streamingContent.Contents)
                            {
                                assembler.AppendItem(item);
                                if (item is MEAI.DataContent dataItem && images.TryGetValue(dataItem, out var attachment))
                                {
                                    assembler.EndBlock();
                                    var imageSpan = OpenSpan<AssistantChatMessageImageSpan>();
                                    imageSpan.ImageOutput = attachment;
                                }
                            }

                            assembler.ApplyBoundary(streamingContent);

                            if (callingToolsActivity is null && hasFunctionCallUpdates)
                            {
                                callingToolsActivity = chatData.StartActivity(
                                    TablerIconKind.Hammer,
                                    new DynamicLocaleKey(LocaleKey.ChatContext_BusyMessage_CallingTools),
                                    removeAfterCompletion: true,
                                    owner: assistantChatMessage);
                            }
                        });

                        break;
                    }
                }
            }

            await statistics.CompleteAsync();
        }
        catch (OperationCanceledException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            await statistics.CancelAsync();
            throw;
        }
        finally
        {
            await chatContext.DispatchAsync(() =>
            {
                retryActivity?.Dispose();
                span?.FinishedAt ??= DateTimeOffset.UtcNow;
                callingToolsActivity?.Dispose();
            });
        }

        var completionInput = default(TurnCompletionInput);
        if (TurnCompleted is not null &&
            chatContext is RootChatContext &&
            purpose is StatisticsModelInvocationPurpose.ChatResponse or StatisticsModelInvocationPurpose.ContinueResponse &&
            assembler.FunctionCalls.Count == 0 &&
            HasVisibleReply(assistantChatMessage, checkpointCount))
        {
            completionInput = new TurnCompletionInput(chatHistory, toolDeclarations, checkpointCount);
        }

        return new ModelInvocationResult(
            assembler.FunctionCalls,
            statistics.AttemptUsage,
            statistics.AttemptInvocationId,
            completionInput);

        TSpan OpenSpan<TSpan>() where TSpan : AssistantChatMessageSpan, new()
        {
            span?.FinishedAt = DateTimeOffset.UtcNow;
            var next = new TSpan();
            span = next;
            assistantChatMessage.AddSpan(next);
            return next;
        }
    }

    private async Task<(ToolResultRecord Record, Exception? Error)> InvokeFunctionAsync(
        ModelSession session,
        MEAI.FunctionCallContent content,
        FunctionCallContext context,
        ChatPluginDisplayBlock? displayBlock,
        CancellationToken cancellationToken)
    {
        var pluginName = context.ChatPlugin.Key;
        using var activity = _activitySource.StartChatActivity("execute_tool", session.Configuration);
        activity?.SetTag("gen_ai.tool.plugin", pluginName);
        activity?.SetTag("gen_ai.tool.name", content.Name);
        activity?.SetTag("gen_ai.tool.input", content.Arguments?.ToString());
        var toolInvocationId = Guid.CreateVersion7();
        var toolStartedAt = DateTimeOffset.UtcNow;
        var toolStatus = StatisticsToolInvocationStatus.Success;
        await _statisticsRecorder.StartToolInvocationAsync(
            new StatisticsToolInvocationDraft(
                toolInvocationId,
                context.TurnEventId,
                _currentModelInvocationEventId.Value,
                context.ChatContext.Data.Metadata.Id,
                pluginName,
                content.Name,
                toolStartedAt),
            cancellationToken);

        _toolCallsCounter.Add(
            1,
            new KeyValuePair<string, object?>("gen_ai.tool.plugin", pluginName),
            new KeyValuePair<string, object?>("gen_ai.tool.name", content.Name),
            new KeyValuePair<string, object?>("gen_ai.tool.is_mcp", context.ChatPlugin is McpChatPluginSnapshot));

        ToolResultRecord record;
        var error = default(Exception);
        try
        {
            var permissionKey = context.PermissionKey;
            var consentDecision = await ProcessConsentAsync(permissionKey);
            switch (consentDecision.Kind)
            {
                case ConsentDecisionKind.AlwaysAllow:
                {
                    _settings.Plugin.ToolBypassApprovalRulesets[permissionKey] = true;
                    break;
                }
                case ConsentDecisionKind.AllowSession:
                {
                    context.ChatContext.ToolBypassApprovalRulesets[permissionKey] = true;
                    break;
                }
                case ConsentDecisionKind.Deny:
                {
                    await AppendFallbackDisplayBlockAsync();
                    toolStatus = context.ApprovalFailure is null ? StatisticsToolInvocationStatus.Denied : StatisticsToolInvocationStatus.Error;
                    return (new ToolResultRecord(
                        content.Name,
                        pluginName,
                        content.CallId,
                        new ToolContentResult
                        {
                            IsError = true,
                            Blocks = [new ToolContentBlock.Text(consentDecision.FormatReason("Tool execution was denied by approval."))]
                        }), null);
                }
                case ConsentDecisionKind.Custom when
                    consentDecision.CustomOption?.Key is ToolConsentOption.BypassPluginApproval:
                {
                    ToolBypassApprovalPolicy.SetPluginRule(_settings.Plugin.ToolBypassApprovalRulesets, context.ChatPlugin, true);
                    break;
                }
                case ConsentDecisionKind.Custom:
                {
                    throw new InvalidOperationException("Unknown custom tool-consent option.");
                }
            }

            // A receipt alone must not turn a queued, denied or canceled call into approval history.
            await context.ChatContext.DispatchAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.FunctionCallChatMessage.IsUnstarted = false;
            });

            // Give a stalled MCP request back to the model without timing the approval dialog
            // or releasing the call's execution position. Do not abort or retry the RPC.
            using var requestBudget = context.ChatFunction is McpChatFunction
                ? context.BeginForegroundBudget(TimeSpan.FromSeconds(60))
                : null;
            var completed = await context.Binding.InvokeAsync(context.Services, content, cancellationToken);
            record = await CaptureResultAsync(new ToolResultRecord(content.Name, pluginName, completed.CallId, completed.Result));
            if (context.ApprovalFailure is not null || record.Result is ToolContentResult { IsError: true })
            {
                toolStatus = StatisticsToolInvocationStatus.Error;
            }
            else if (context.HasApprovalDenied)
            {
                toolStatus = StatisticsToolInvocationStatus.Denied;
            }
        }
        catch (Exception ex)
        {
            toolStatus = ex is OperationCanceledException || cancellationToken.IsCancellationRequested ? StatisticsToolInvocationStatus.Canceled :
                context.ApprovalFailure is not null ? StatisticsToolInvocationStatus.Error :
                context.HasApprovalDenied ? StatisticsToolInvocationStatus.Denied :
                StatisticsToolInvocationStatus.Error;
            var isCallerCancellation = IsCallerCancellation(ex, cancellationToken);
            ex = HandledFunctionInvokingException.Handle(ex);
            if (!isCallerCancellation)
            {
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                _logger.LogError(ex, "Error invoking tool '{FunctionName}'", content.Name);
            }

            error = ex;
            await AppendFallbackDisplayBlockAsync();
            var errorText = context.IsUserCanceled ? "Tool execution was canceled by the user." : $"Error: {ex.Message}";
            record = new ToolResultRecord(content.Name, pluginName, content.CallId, new PromptTokenLimit(4096, errorText));
            if (context.PartialOutput is { } partial)
            {
                try
                {
                    record = await CaptureResultAsync(record with { Result = partial });
                }
                catch (Exception captureError) when (captureError is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(captureError, "Failed to save partial output for tool '{FunctionName}'", content.Name);
                }
            }
        }
        finally
        {
            await _statisticsRecorder.CompleteToolInvocationAsync(
                toolInvocationId,
                toolStatus,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        }

        return (record, error);

        // Stop cancels the invocation, not persistence of a returned result or explicit
        // partial output. Canceling the final flush would leave a file without its record.
        ValueTask<ToolResultRecord> CaptureResultAsync(ToolResultRecord result)
        {
            var options = context.ChatFunction.OutputSpillOptions;
            if (context.OutputTracker.HasCreatedWriters)
            {
                options = ToolOutputSpillOptions.Unlimited;
            }
            else if (context.PartialOutput is not null && options == ToolOutputSpillOptions.Default)
            {
                options = ToolOutputSpillOptions.Tail;
            }

            return ToolResultCapture.CaptureAsync(
                result,
                _blobStorage,
                CancellationToken.None,
                context.ChatContext.WorkingDirectory,
                context.GetSpillOptions(options));
        }

        Task AppendFallbackDisplayBlockAsync()
        {
            if (displayBlock is null) return Task.CompletedTask;
            return context.ChatContext.DispatchAsync(() =>
            {
                if (context.FunctionCallChatMessage.DisplaySink.Items.Count == 0)
                {
                    context.FunctionCallChatMessage.DisplaySink.AppendBlock(displayBlock);
                }
            });
        }

        Task<ConsentDecision> ProcessConsentAsync(string permissionKey)
        {
            if (context.ApprovalMode == ToolApprovalMode.FullAccess) return Task.FromResult(ConsentDecision.AllowOnce);
            if (!_settings.Plugin.ToolBypassApprovalRulesets.TryGetValue(permissionKey, out var isPermissionGranted))
            {
                isPermissionGranted = context.IsPermissionGranted;
            }

            if (isPermissionGranted)
            {
                return Task.FromResult(ConsentDecision.AllowOnce);
            }

            var request = new PermissionConsentRequest(context.ChatFunction);
            if (context.ChatFunction.PermissionConsentHook?.Invoke(context, request) is { } isAllowed)
            {
                return Task.FromResult(isAllowed ? ConsentDecision.AllowOnce : ConsentDecision.Deny());
            }

            if (context.ApprovalMode == ToolApprovalMode.Auto) return ReviewOuterConsentAsync();
            return context.WaitForUserInputAsync(() => context.ChatContext.UserInterfaceBroker.HandleConsentRequestAsync(
                request.HeaderKey,
                displayBlock,
                request.RememberMasks,
                request.CustomOptions,
                context.CreateConsentReviewHandler(new ToolApprovalScope("Tool invocation"), cancellationToken),
                cancellationToken));
        }

        async Task<ConsentDecision> ReviewOuterConsentAsync()
        {
            var review = await context.ReviewApprovalAsync(new ToolApprovalScope("Tool invocation"), cancellationToken);
            return review.IsAllowed ? ConsentDecision.AllowOnce : ConsentDecision.Deny(review.FormatReason());
        }
    }

    private string GetTitleInput(UserChatMessage message)
    {
        var parts = new List<string>();
        if (message is UserStrategyChatMessage strategyMessage)
        {
            parts.Add(strategyMessage.Strategy.NameKey.ToString() ?? string.Empty);
        }

        parts.Add(message.Content.SafeSubstring(0, 1024));
        foreach (var attachment in message.Attachments)
        {
            var text = attachment switch
            {
                TextSelectionAttachment selection => selection.Text,
                TextAttachment textAttachment => textAttachment.Text,
                ModAttachment modAttachment => GetModAttachmentSummary(modAttachment) ?? modAttachment.HeaderKey.ToString() ?? string.Empty,
                _ => attachment.HeaderKey.ToString() ?? string.Empty
            };
            parts.Add(text.SafeSubstring(0, 1024));
        }

        return string.Join("\n", parts.Where(static part => !string.IsNullOrWhiteSpace(part))).SafeSubstring(0, 2048);
    }

    private async Task GenerateTopicAsync(
        Assistant assistant,
        string userMessage,
        ChatContext chatContext,
        string? expectedTopic,
        CancellationToken cancellationToken)
    {
        var metadata = chatContext.Data.Metadata;
        ModelSession? session = null;
        Activity? activity = null;
        try
        {
            var titleAssistant = _assistantSpecializationResolver.Resolve(_settings.SystemAssistant.TitleGenerationAssistant, assistant);
            session = _modelSessionFactory.Create(titleAssistant);
            _chatTopicsCounter.Add(1, GetModelTag(session.Configuration.ModelId));
            activity = _activitySource.StartChatActivity("generate_topic", session.Configuration);
            var language = _settings.Display.Language.ToEnglishName();
            activity?.SetTag("id", metadata.Id);
            activity?.SetTag("user_message.length", userMessage.Length);
            activity?.SetTag("system_language", language);

            var chatHistory = new List<MEAI.ChatMessage>
            {
                new(MEAI.ChatRole.System, DefaultPrompts.TitleGeneratorSystemPrompt),
                new(
                    MEAI.ChatRole.User,
                    ScopedPromptRenderer.RenderPrompt(
                        DefaultPrompts.TitleGeneratorUserPrompt,
                        key => key switch
                        {
                            "UserMessage" => userMessage.SafeSubstring(0, 2048),
                            SystemPromptPlaceholderSource.SystemLanguageName => language,
                            _ => null
                        })),
            };
            var response = await ReadResponseAsync(
                session,
                chatHistory,
                session.CreateChatOptions(),
                metadata.Id,
                null,
                StatisticsModelInvocationPurpose.TopicGeneration,
                null,
                null,
                cancellationToken);
            var titleBuilder = new StringBuilder(response.Text);

            ReadOnlySpan<char> punctuationChars = ['.', ',', '!', '?', '。', '，', '！', '？'];
            titleBuilder.Length = Math.Min(100, titleBuilder.Length);
            for (var i = titleBuilder.Length - 1; i >= 0; i--)
            {
                if (char.IsWhiteSpace(titleBuilder[i]) || punctuationChars.Contains(titleBuilder[i])) continue;
                if (i > 0 && char.IsHighSurrogate(titleBuilder[i - 1]) && char.IsLowSurrogate(titleBuilder[i]))
                {
                    i--;
                }

                titleBuilder.Length = i + 1;
                break;
            }

            await chatContext.DispatchAsync(() =>
            {
                if (metadata.Topic == expectedTopic && titleBuilder.Length > 0)
                {
                    metadata.Rename(titleBuilder.ToString());
                }
            });
            activity?.SetTag("topic.length", metadata.Topic?.Length ?? 0);
        }
        catch (OperationCanceledException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            activity?.SetStatus(ActivityStatusCode.Error, "Operation canceled by caller");
        }
        catch (Exception ex)
        {
            ex = ChatExceptionNormalizer.Handle(ex, session, new ChatRequestFailureContext(cancellationToken));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            _logger.LogError(ex, "Failed to generate chat title");
        }
        finally
        {
            activity?.Dispose();
            session?.Dispose();
        }
    }

    private async Task RecordToolInvocationAsync(
        ChatData chatData,
        MEAI.FunctionCallContent content,
        ChatPlugin? plugin,
        StatisticsToolInvocationStatus status,
        CancellationToken cancellationToken)
    {
        var invocationId = Guid.CreateVersion7();
        var startedAt = DateTimeOffset.UtcNow;
        await _statisticsRecorder.StartToolInvocationAsync(
            new StatisticsToolInvocationDraft(
                invocationId,
                _currentTurnEventId.Value,
                _currentModelInvocationEventId.Value,
                chatData.Metadata.Id,
                plugin?.Key,
                content.Name,
                startedAt),
            cancellationToken);
        await _statisticsRecorder.CompleteToolInvocationAsync(
            invocationId,
            status,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
    }

    private async Task RecordImageAttachmentStatisticsAsync(ChatData chatData, UserChatMessage userChatMessage)
    {
        var imageAttachments = userChatMessage.Attachments
            .AsValueEnumerable()
            .OfType<FileAttachment>()
            .Where(static x => x.IsImage)
            .ToArray();
        if (imageAttachments.Length == 0) return;

        await _statisticsRecorder.RecordVisualContextAsync(
            new StatisticsVisualContextDraft(
                _currentTurnEventId.Value,
                chatData.Metadata.Id,
                StatisticsVisualContextSource.ImageAttachment,
                ImageCount: imageAttachments.Length),
            CancellationToken.None);
    }

    private IDisposable BeginStatisticsTurn(Guid? turnEventId)
    {
        var previousTurnEventId = _currentTurnEventId.Value;
        _currentTurnEventId.Value = turnEventId;
        return Disposable.Create(() => _currentTurnEventId.Value = previousTurnEventId);
    }

    #region Telemetry

    private void RecordChatUsageMetrics(ChatUsageDetails usageDetails, string? modelId)
    {
        var tag = GetModelTag(modelId);
        if (usageDetails.InputTokenCount > 0) _inputTokensHistogram.Record(usageDetails.InputTokenCount, tag);
        if (usageDetails.CachedInputTokenCount > 0) _cachedInputTokensHistogram.Record(usageDetails.CachedInputTokenCount, tag);
        if (usageDetails.OutputTokenCount > 0) _outputTokensHistogram.Record(usageDetails.OutputTokenCount, tag);
        if (usageDetails.ReasoningTokenCount > 0) _reasoningTokensHistogram.Record(usageDetails.ReasoningTokenCount, tag);
    }

    private static KeyValuePair<string, object?> GetModelTag(string? modelId) => new("gen_ai.request.model", modelId);

    #endregion

    private sealed record ModelInvocationResult(
        IReadOnlyList<MEAI.FunctionCallContent> FunctionCalls,
        ChatUsageDetails Usage,
        Guid InvocationId,
        TurnCompletionInput? CompletionInput
    );

    private sealed class ScopedPromptRenderer(
        IPromptPlaceholderSource promptPlaceholderSource,
        PromptPlaceholderContext promptPlaceholderContext
    ) : IPromptRenderer
    {
        public static string RenderPrompt(string prompt, Func<string, string?> resolver)
        {
            return PromptTemplateRenderer.Render(prompt, resolver);
        }

        public string RenderSystemPrompt(string prompt)
        {
            return PromptTemplateRenderer.Render(prompt, promptPlaceholderSource, promptPlaceholderContext);
        }

        public string RenderStrategyUserPrompt(string strategyBody, string? userInput, PreprocessorResult? preprocessorResult)
        {
            var strategySource = new CompositePromptPlaceholderSource(
            [
                StrategyPromptPlaceholderSource.Instance,
                promptPlaceholderSource
            ]);
            var strategyContext = promptPlaceholderContext with
            {
                Argument = userInput,
                Variables = preprocessorResult?.Variables
            };
            var renderedStrategy = RenderPrompt(
                strategyBody,
                key => strategySource.TryResolve(key, strategyContext, out var value) ? value : null);

            if (string.IsNullOrEmpty(userInput))
            {
                return renderedStrategy;
            }

            return new StringBuilder(renderedStrategy)
                .AppendLine()
                .AppendLine("<UserRequestStart>")
                .Append(userInput)
                .ToString();
        }
    }
}
