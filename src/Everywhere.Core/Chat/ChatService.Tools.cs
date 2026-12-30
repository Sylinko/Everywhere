using System.Text;
using System.Text.Json;
using Everywhere.Chat.Plugins;
using Everywhere.Harness;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using Everywhere.Statistics;
using Microsoft.Extensions.Logging;
using Tabler.Avalonia;
using MEAI = Microsoft.Extensions.AI;

namespace Everywhere.Chat;

partial class ChatService
{
    private async Task InvokeFunctionsAsync(
        GenerationContext generationContext,
        ChatContext chatContext,
        AssistantChatMessage assistant,
        ModelInvocationResult invocation,
        CancellationToken cancellationToken
    )
    {
        var session = generationContext.Session;
        var scope = generationContext.PluginScope;
        var (span, batch) = CreateToolBatch(generationContext, invocation.FunctionCalls);

        // Publish the complete, ordered batch before any side effects. Results and
        // transient previews update their own slots; completion never reorders them.
        await chatContext.DispatchAsync(() => assistant.AddSpan(span));

        var activeBackgroundLock = new Lock();
        var activeBackgroundableContexts = new List<FunctionCallContext>();

        void HandleSteerRequestedInternal()
        {
            FunctionCallContext[] snapshot;
            using (activeBackgroundLock.EnterScope())
            {
                if (activeBackgroundableContexts.Count == 0) return;
                snapshot = [.. activeBackgroundableContexts];
            }

            foreach (var activeContext in snapshot)
            {
                activeContext.TryMoveToBackground();
            }
        }

        var hardCancelEpoch = chatContext.HardCancelEpoch;
        var hasCompletedExecution = false;
        chatContext.PendingInputs.SteerRequested += HandleSteerRequestedInternal;
        try
        {
            // Control is the escape hatch even when a blocked ordinary call appears first
            // in this very response. The published span keeps the provider's original order.
            foreach (var item in batch)
            {
                if (item.Mode == ToolExecutionMode.Control) await RunAsync(item);
            }

            for (var start = 0; start < batch.Count;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chatContext.PendingInputs.HasReadySteers)
                {
                    await MarkRemainingToolsSkippedAsync(chatContext, batch, start);
                    break;
                }

                if (batch[start].Mode == ToolExecutionMode.Control)
                {
                    start++;
                    continue;
                }

                if (!chatContext.ToolExecutionTail.IsCompleted)
                {
                    var remaining = new List<ToolInvocation>();
                    for (var i = start; i < batch.Count; i++)
                    {
                        var item = batch[i];
                        if (item.Mode == ToolExecutionMode.Control) continue;
                        if (item.Binding is null) await RunAsync(item);
                        else remaining.Add(item);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (chatContext.PendingInputs.HasReadySteers)
                    {
                        await MarkRemainingToolsSkippedAsync(chatContext, batch, start);
                    }
                    else if (remaining.Count > 0)
                    {
                        await QueueToolsAsync(chatContext, generationContext, remaining, hardCancelEpoch);
                    }

                    break;
                }

                start = await RunToolSliceAsync(batch, start, RunAsync);
            }

            hasCompletedExecution = true;
        }
        finally
        {
            chatContext.PendingInputs.SteerRequested -= HandleSteerRequestedInternal;
            try
            {
                // Resume reuses the published results. Finalize their shared previews once,
                // even if Stop interrupted the batch before all calls could start.
                if (batch.Count > 1)
                {
                    var limits = ToolOutputSpillOptions.Default.ForContext(session.Configuration.ContextLimit);
                    await ApplyBatchOutputBudgetAsync(chatContext, batch, limits, session.SupportsToolResultBlocks);
                }
            }
            catch (Exception ex) when (!hasCompletedExecution)
            {
                // Preserve the cancellation or failure already leaving the execution loop.
                _logger.LogWarning(ex, "Failed to finalize output for an interrupted tool batch.");
            }
            finally
            {
                await chatContext.DispatchAsync(() =>
                {
                    foreach (var item in batch)
                    {
                        Finish(item.Message);
                    }

                    span.FinishedAt = DateTimeOffset.UtcNow;
                });
            }
        }

        async Task RunAsync(ToolInvocation item)
        {
            var (call, message, binding, suggestions) = item;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (chatContext.PendingInputs.HasReadySteers)
                {
                    await chatContext.DispatchAsync(() =>
                    {
                        message.AddResult(CreateSteerSkippedResult(call, binding));
                        Finish(message);
                    });
                    return;
                }

                if (binding is null)
                {
                    var reason = new StringBuilder(scope is null ? "Tool calling is disabled by the user" : $"Tool '{call.Name}' is not available.");
                    if (suggestions is { Count: > 0 })
                    {
                        reason.Append(" Did you mean:");
                        foreach (var name in suggestions)
                        {
                            reason.Append(' ').AppendLine(name);
                        }
                    }

                    await chatContext.DispatchAsync(() =>
                    {
                        message.Icon = TablerIconKind.X;
                        var errorKey = scope is null
                            ? LocaleKey.HandledFunctionInvokingException_FunctionCallingDisabled
                            : LocaleKey.HandledFunctionInvokingException_FunctionNotFound;
                        message.ErrorMessageKey = new FormattedDynamicLocaleKey(errorKey, new DirectLocaleKey(call.Name));
                        message.AddResult(new ToolResultRecord(call.Name, null, call.CallId, reason.ToString()));
                    });
                    var status = scope is null ? StatisticsToolInvocationStatus.Disabled : StatisticsToolInvocationStatus.NotFound;
                    await RecordToolInvocationAsync(chatContext.Data, call, null, status, cancellationToken);
                    return;
                }

                // A nested invocation must deliver its tool result to the subagent before
                // manage_subagent returns. Only the root has an independent wake loop.
                var supportsBackgrounding = binding.Function.SupportsBackgrounding && chatContext is RootChatContext;
                var jobCts = chatContext.Root.CreateBackgroundCancellationTokenSource();
                var transferredToBackground = false;
                FunctionCallContext? context = null;
                CancellationTokenRegistration foregroundRegistration = default;

                void CancelExecution()
                {
                    try
                    {
                        // ReSharper disable once AccessToDisposedClosure
                        jobCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The invocation finished while a cancellation callback was in flight.
                    }
                }

                try
                {
                    // The invocation captures approval mode on entry, not when the batch was registered.
                    context = await chatContext.DispatchAsync(() =>
                    {
                        var created = CreateCallContext(item, binding, generationContext, chatContext, supportsBackgrounding, jobCts.Token);
                        created.EnableUserCancellation(CancelExecution);
                        return created;
                    });

                    if (supportsBackgrounding)
                    {
                        using (activeBackgroundLock.EnterScope())
                        {
                            activeBackgroundableContexts.Add(context);
                        }
                    }

                    // A steer during context construction has no active handler to signal yet.
                    // Even a tool that cannot detach must not start a stale operation.
                    if (chatContext.PendingInputs.HasReadySteers)
                    {
                        await chatContext.DispatchAsync(() => message.AddResult(CreateSteerSkippedResult(call, binding)));
                        return;
                    }

                    foregroundRegistration = cancellationToken.Register(() =>
                    {
                        if (context.TryCancelForeground()) CancelExecution();
                    });

                    using var ambient = generationContext.EnterFunctionCallContext(context);
                    var friendly = binding.Function.BeforeCallHook?.Invoke(call);
                    var executionTask = InvokeFunctionAsync(session, call, context, friendly, jobCts.Token);
                    if (supportsBackgrounding)
                    {
                        var completedTask = await Task.WhenAny(executionTask, context.BackgroundMovedTask);
                        if (!executionTask.IsCompleted && (completedTask != executionTask || context.IsBackgrounded))
                        {
                            transferredToBackground = true;

                            // A soft foreground cancellation no longer owns this call. Hard Stop
                            // must still reach it while the snapshot is being produced or spilled.
                            chatContext.Canceled += CancelExecution;
                            if (chatContext.HardCancelEpoch != hardCancelEpoch) CancelExecution();
                            await foregroundRegistration.DisposeAsync();

                            var activeContext = context;
                            var hasGenerationHold = generationContext.TryRetainBackgroundHold();
                            var delivery = new BackgroundToolDelivery(this, activeContext, hardCancelEpoch);
                            var handoff = await delivery.CaptureHandoffAsync();

                            async Task<(ToolResultRecord Record, Exception? Error)> TrackDetachedExecutionAsync()
                            {
                                try
                                {
                                    var result = await executionTask.ConfigureAwait(false);
                                    if (activeContext.PartialOutput is not null ||
                                        (result.Error is null && result.Record.Result is not ToolContentResult { IsError: true }))
                                    {
                                        await delivery.CaptureCompletionAsync(result.Record).ConfigureAwait(false);
                                    }

                                    return result;
                                }
                                finally
                                {
                                    await activeContext.DisposeAsync().ConfigureAwait(false);
                                    if (hasGenerationHold)
                                    {
                                        await generationContext.ReleaseBackgroundHoldAsync().ConfigureAwait(false);
                                    }
                                }
                            }

                            var ownerTurn = message.Owner?.Turn ?? generationContext.AppendTailNode.Turn;
                            var tracked = TrackDetachedExecutionAsync();
                            var job = await chatContext.Root.BackgroundJobs.RegisterDetachedJobAsync(
                                chatContext,
                                ownerTurn,
                                call.Name,
                                BuildBackgroundJobLabel(call, binding),
                                message,
                                tracked,
                                jobCts,
                                delivery,
                                activeContext.OutputTracker);
                            if (chatContext.HardCancelEpoch != hardCancelEpoch)
                            {
                                job.RequestStop(shouldSuppressAutoWake: true);
                            }

                            var orderRelease = activeContext.WaitForOrderReleaseAsync(tracked);
                            var header = delivery.FormatHandoffHeader(job);
                            item.Handoff = (header, handoff);
                            var handoffMessage = FormatHandoff(header, handoff, chatContext.WorkingDirectory);

                            await activeContext.DetachPresentationAsync();
                            await chatContext.DispatchAsync(() =>
                            {
                                // Publish the barrier with its receipt, even if a sibling fails or
                                // cancels the foreground slice. Only foreground handoffs advance it.
                                if (!orderRelease.IsCompleted)
                                {
                                    var tail = chatContext.ToolExecutionTail;
                                    chatContext.ToolExecutionTail = tail.IsCompleted ? orderRelease : Task.WhenAll(tail, orderRelease);
                                }

                                message.AddResult(new ToolResultRecord(call.Name, binding.Plugin.Key, call.CallId, handoffMessage));
                                Finish(message, isForegroundCanceled: false);
                            });
                            return;
                        }

                        context.TryCompleteForeground();
                    }

                    var result = await executionTask;
                    if (result.Error is null) item.RenderPage = context.RenderPage;
                    await chatContext.DispatchAsync(() =>
                    {
                        message.AddResult(result.Record);
                        if (result.Error is { } error)
                        {
                            message.ErrorMessageKey ??= error.GetFriendlyMessage();
                        }
                        else if (result.Record.Result is ToolContentResult { IsError: true } errorContent)
                        {
                            message.ErrorMessageKey ??= ToolCallPresentationFormatter.CreateErrorMessageKey(errorContent);
                        }
                    });
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally
                {
                    if (supportsBackgrounding && context is not null)
                    {
                        using (activeBackgroundLock.EnterScope())
                        {
                            activeBackgroundableContexts.Remove(context);
                        }
                    }

                    if (transferredToBackground)
                    {
                        chatContext.Canceled -= CancelExecution;
                    }
                    else
                    {
                        await foregroundRegistration.DisposeAsync();
                        jobCts.Dispose();
                        if (context is not null)
                        {
                            await context.DisposeAsync();
                        }
                    }
                }
            }
            finally
            {
                await chatContext.DispatchAsync(() => Finish(message));
            }
        }

        void Finish(FunctionCallChatMessage message, bool isForegroundCanceled = true)
        {
            if (!message.IsBusy) return;
            message.FinishedAt = DateTimeOffset.UtcNow;
            message.IsBusy = false;
            if (isForegroundCanceled && cancellationToken.IsCancellationRequested)
            {
                message.ErrorMessageKey ??= new DynamicLocaleKey(LocaleKey.FriendlyExceptionMessage_OperationCanceled);
            }
        }
    }

    private FunctionCallContext CreateCallContext(
        ToolInvocation item,
        ToolBinding binding,
        GenerationContext generation,
        ChatContext chat,
        bool supportsBackgrounding,
        CancellationToken token)
    {
        return new FunctionCallContext(
            generation.Services,
            chat,
            binding,
            item.Message,
            item.Call,
            _settings.Plugin.ToolBypassApprovalRulesets,
            generation,
            this,
            supportsBackgrounding,
            token)
        {
            ApprovalHistoryTail = item.ApprovalHistoryTail,
            QueuedJob = item.QueuedJob,
            TurnEventId = _currentTurnEventId.Value
        };
    }

    private static async Task<int> RunToolSliceAsync(List<ToolInvocation> batch, int start, Func<ToolInvocation, Task> run)
    {
        var end = start + 1;
        if (batch[start].Mode == ToolExecutionMode.Shared)
        {
            while (end < batch.Count && batch[end].Mode == ToolExecutionMode.Shared)
            {
                end++;
            }
        }

        if (end == start + 1)
        {
            await run(batch[start]);
        }
        else
        {
            var running = new Task[end - start];
            for (var i = start; i < end; i++)
            {
                running[i - start] = run(batch[i]);
            }

            await Task.WhenAll(running);
        }

        return end;
    }

    private static string FormatHandoff(string header, ToolContentResult? body, string directory)
    {
        if (body is null) return header;
        return $"{header}{Environment.NewLine}{Environment.NewLine}{body.FormatNotificationText([], directory)}";
    }

    // All foreground slices have settled. Only published results participate in the
    // budget, including handoff bodies and partial output from interrupted tools.
    private async Task ApplyBatchOutputBudgetAsync(
        ChatContext chatContext,
        List<ToolInvocation> batch,
        ToolOutputSpillOptions limits,
        bool supportsToolResultBlocks)
    {
        var directory = chatContext.WorkingDirectory;
        var outputs = new ToolContentResult?[batch.Count];
        var lengths = new int[batch.Count];
        var modAttachments = default(List<ModAttachment>);
        var reservedTokens = 0;
        var hasSpilled = false;
        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if (item.Message.Results.IsEmpty) continue;

            // The job ID, active paths and wake instructions must stay outside the preview.
            var record = item.Message.Results[0];
            var body = item.Handoff is { } handoff ? handoff.Body : record.Result;
            if (body is ModAttachment attachment)
            {
                (modAttachments ??= []).Add(attachment);
                continue;
            }

            reservedTokens += ChatHistoryBuilder.GetImageDescriptions(record, supportsToolResultBlocks).Sum(TokenHelper.EstimateTokenCount);
            var output = ChatHistoryBuilder.GetToolResultValue(body) switch
            {
                ToolContentResult rich => rich,
                string text => new ToolContentResult { Blocks = [new ToolContentBlock.Text(text)] },
                JsonElement json => new ToolContentResult { Blocks = [new ToolContentBlock.Text(json.GetRawText())] },
                _ => null
            };
            if (output is null) continue;

            var length = ToolResultCapture.CountTextTokens(output, directory, record);
            hasSpilled |= output.Blocks.Any(static block => block is ToolContentBlock.SpillOutput);
            // Replacing a native result with a spill would discard its images, visual IDs or
            // page cursor. A read_file page can still shrink without spilling via RenderPage.
            if (body is ChatFunctionResult or FileAttachment ||
                item.RenderPage is null && item.Binding?.Function.OutputSpillOptions.IsUnlimited is true)
            {
                reservedTokens += length;
                continue;
            }

            outputs[i] = output;
            lengths[i] = length;
        }

        if (modAttachments is not null)
        {
            // Run mod handlers on the same dispatcher as history capture. Only the text
            // counts against sibling previews; the original attachments stay replayable.
            var texts = await chatContext.DispatchAsync(() =>
                ChatHistoryBuilder.CaptureModToolResultText(modAttachments, _modAttachmentRegistry));
            reservedTokens += texts.AsValueEnumerable().Sum(TokenHelper.EstimateTokenCount);
        }

        // Decide once for the batch. A result that already spilled has crossed its
        // threshold; its shortened preview must not reopen the hysteresis band.
        if (!hasSpilled && reservedTokens + lengths.AsValueEnumerable().Sum(static length => (long)length) <= limits.GetSpillThresholdTokens())
        {
            return;
        }

        var allocations = ToolOutputBudget.Allocate(lengths, Math.Max(0, limits.MaxInlineTokens - reservedTokens));
        for (var i = 0; i < batch.Count; i++)
        {
            var tokens = allocations[i];
            if (tokens >= lengths[i] || outputs[i] is not { } output) continue;

            var item = batch[i];
            var record = item.Message.Results[0];
            object value;
            if (item.RenderPage is { } renderPage)
            {
                value = renderPage(tokens);
            }
            else
            {
                var options = item.Binding?.Function.OutputSpillOptions ?? ToolOutputSpillOptions.Default;
                var resized = await ToolResultCapture.ApplyFallbackSpillAsync(
                    output,
                    directory,
                    record.FunctionName,
                    options with { MaxInlineTokens = tokens, SpillThresholdTokens = tokens },
                    CancellationToken.None,
                    record);
                value = item.Handoff is { } handoff ? FormatHandoff(handoff.Header, resized, directory) : resized;
            }

            await chatContext.DispatchAsync(() => item.Message.ReplaceResult(0, record with { Result = value }));
        }
    }

    private static async Task AppendSkippedFunctionCallsAsync(
        GenerationContext generationContext,
        ChatContext chatContext,
        AssistantChatMessage assistant,
        ModelInvocationResult invocation
    )
    {
        var (span, batch) = CreateToolBatch(generationContext, invocation.FunctionCalls);
        await chatContext.DispatchAsync(() =>
        {
            assistant.AddSpan(span);
            foreach (var item in batch)
            {
                item.Message.AddResult(CreateSteerSkippedResult(item.Call, item.Binding));
                item.Message.FinishedAt = DateTimeOffset.UtcNow;
                item.Message.IsBusy = false;
            }

            span.FinishedAt = DateTimeOffset.UtcNow;
        });
    }

    private static Task MarkRemainingToolsSkippedAsync(
        ChatContext chatContext,
        List<ToolInvocation> batch,
        int startIndex
    )
    {
        return chatContext.DispatchAsync(() =>
        {
            for (var i = startIndex; i < batch.Count; i++)
            {
                var item = batch[i];
                if (item.Message is { IsBusy: false, Results.Length: > 0 }) continue;
                item.Message.AddResult(CreateSteerSkippedResult(item.Call, item.Binding));
                item.Message.FinishedAt = DateTimeOffset.UtcNow;
                item.Message.IsBusy = false;
            }
        });
    }

    private static (AssistantChatMessageFunctionCallSpan Span, List<ToolInvocation> Batch) CreateToolBatch(
        GenerationContext generation,
        IReadOnlyList<MEAI.FunctionCallContent> functionCalls
    )
    {
        var session = generation.Session;
        var scope = generation.PluginScope;
        // Capture the request path once. A queued call can start after a later response or steer.
        var approvalHistoryTail = generation.AppendTailNode;
        var span = new AssistantChatMessageFunctionCallSpan
        {
            Metadata = MetadataDictionary.FromDictionary(
                new Dictionary<string, object?>
                {
                    [ReasoningMetadata.DialectKey] = session.Dialect
                })
        };

        var batch = new List<ToolInvocation>(functionCalls.Count);
        foreach (var call in functionCalls)
        {
            if (call.CallId.IsNullOrEmpty())
            {
                throw new InvalidOperationException("Tool call must have an ID.");
            }

            var binding = default(ToolBinding);
            var suggestions = default(IReadOnlyList<string>);
            scope?.TryGetBinding(call.Name, out binding, out suggestions);
            var message = new FunctionCallChatMessage(
                binding?.Function.Icon ?? binding?.Plugin.Icon ?? TablerIconKind.Hammer,
                BuildMessageHeaderKey(binding, call.Name))
            {
                IsBusy = true,
                IsUnstarted = true
            };
            var callMetadata = new Dictionary<string, object?>
            {
                [ReasoningMetadata.DialectKey] = session.Dialect
            };
            if (call.AdditionalProperties?.TryGetValue(ReasoningMetadata.ThoughtSignatureKey, out var rawSignature) is true &&
                rawSignature is string { Length: > 0 } signature)
            {
                callMetadata[ReasoningMetadata.ThoughtSignatureKey] = signature;
            }

            message.AddCall(
                new ToolCallRecord(
                    call.Name,
                    binding?.Plugin.Key,
                    call.CallId,
                    call.Arguments is null ? null : new Dictionary<string, object?>(call.Arguments))
                {
                    Metadata = callMetadata
                });
            span.Add(message);
            batch.Add(new ToolInvocation(call, message, binding, suggestions) { ApprovalHistoryTail = approvalHistoryTail });
        }

        return (span, batch);
    }

    private static IDynamicLocaleKey BuildMessageHeaderKey(ToolBinding? binding, string fallbackName)
    {
        if (binding is null)
        {
            return new DirectLocaleKey(fallbackName);
        }

        if (binding.Plugin is McpChatPluginSnapshot mcpPlugin && !string.IsNullOrWhiteSpace(mcpPlugin.HeaderKey.ToString()))
        {
            return new AggregateDynamicLocaleKey([mcpPlugin.HeaderKey, binding.Function.HeaderKey], " / ");
        }

        return binding.Function.HeaderKey;
    }

    private static ToolResultRecord CreateSteerSkippedResult(MEAI.FunctionCallContent call, ToolBinding? binding) =>
        new(
            call.Name,
            binding?.Plugin.Key,
            call.CallId,
            "Skipped because the user sent a steering message.");

    private static string BuildBackgroundJobLabel(MEAI.FunctionCallContent call, ToolBinding binding)
    {
        if (call.Arguments is not null)
        {
            foreach (var key in new[] { "title", "command", "path", "query" })
            {
                if (!call.Arguments.TryGetValue(key, out var rawValue)) continue;
                var value = rawValue switch
                {
                    string text => text,
                    JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                    _ => rawValue?.ToString()
                };
                if (string.IsNullOrWhiteSpace(value)) continue;
                var normalized = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (normalized.Length == 0) continue;
                return normalized.Length <= 80 ? normalized : string.Concat(normalized.AsSpan(0, 77), "...");
            }
        }

        var header = binding.Function.HeaderKey.ToString();
        return string.IsNullOrWhiteSpace(header) ? call.Name : header;
    }

    private sealed record ToolInvocation(
        MEAI.FunctionCallContent Call,
        FunctionCallChatMessage Message,
        ToolBinding? Binding,
        IReadOnlyList<string>? Suggestions
    )
    {
        public ToolExecutionMode Mode { get; } = Binding?.Function.IsControlCall?.Invoke(Call) is true
            ? ToolExecutionMode.Control
            : Binding?.Function.ExecutionMode ?? ToolExecutionMode.Exclusive;

        public required ChatMessageNode ApprovalHistoryTail { get; init; }

        public Task? BackgroundCompletion { get; set; }

        public ChatBackgroundJob? QueuedJob { get; set; }

        public Func<int, PromptNode>? RenderPage { get; set; }

        public (string Header, ToolContentResult? Body)? Handoff { get; set; }
    }
}
