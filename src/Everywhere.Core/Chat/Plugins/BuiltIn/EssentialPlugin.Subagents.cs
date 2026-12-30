using System.ComponentModel;
using System.Text.Json.Serialization;
using Everywhere.AI;
using Everywhere.AI.Prompts;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.Statistics;

namespace Everywhere.Chat.Plugins.BuiltIn;

partial class EssentialPlugin
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    internal enum SubagentAction
    {
        Spawn,
        Continue,
        Stop
    }

    [ChatFunction("manage_subagent")]
    [Description(
        """
        Delegate a task to an isolated subagent, continue its conversation, or stop its current work.
        Use spawn with a title and a self-contained prompt. The subagent cannot see the parent conversation or delegate further.
        Use continue with the returned agentId and a new prompt to reuse its history on this branch, even in a later turn.
        Only one request can run per agent. Use stop with agentId to request cancellation without discarding history.
        """)]
    [DynamicLocaleKey(LocaleKey.BuiltInChatPlugin_Essential_RunSubagent_Header, LocaleKey.BuiltInChatPlugin_Essential_RunSubagent_Description)]
    private async Task<object> ManageSubagentAsync(
        [FromChatServices] IChatService chatService,
        [FromChatServices] Assistant assistant,
        [Description("Action: spawn, continue, or stop.")] SubagentAction action,
        [Description("Task instructions for spawn, or a follow-up message for continue.")] string? prompt = null,
        [Description("Short task title, required for spawn.")] string? title = null,
        [Description("Stable subagent ID for continue or stop, not the background job ID.")] Guid? agentId = null,
        [Description("Wait for the answer by default. Set true to return immediately and receive the result automatically when ready.")]
        bool runInBackground = false,
        CancellationToken cancellationToken = default)
    {
        if (FunctionCallContext.Current is not { ChatContext: RootChatContext root } call)
        {
            throw new InvalidOperationException("Only the parent assistant can manage subagents.");
        }

        if (action == SubagentAction.Stop)
        {
            return agentId is { } stopId
                ? StopSubagent(root, stopId)
                : throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentMissing, nameof(agentId));
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentMissing, nameof(prompt));
        }

        // A new conversation starts at its root. An existing one starts at the last
        // invocation visible from this call, never at another branch's latest reply.
        var tail = action switch
        {
            SubagentAction.Spawn when agentId is not null =>
                throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentError, nameof(agentId)),
            SubagentAction.Spawn when string.IsNullOrWhiteSpace(title) =>
                throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentMissing, nameof(title)),
            SubagentAction.Spawn => ChatData.NewSubagent(title, call.AssistantNode?.Id).RootNode,
            SubagentAction.Continue when agentId is { } id =>
                await root.ResolveSubagentTailAsync(id, call.ApprovalHistoryTail, call.FunctionCallChatMessage, cancellationToken),
            SubagentAction.Continue =>
                throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentMissing, nameof(agentId)),
            _ => throw new HandledFunctionInvokingException(HandledFunctionInvokingExceptionType.ArgumentError, nameof(action))
        };
        if (tail is null)
        {
            return ToolContentResult.PartialText($"agentId: {agentId:D} is not available on this conversation branch.");
        }

        var specializedAssistant = _assistantSpecializationResolver.Resolve(_systemAssistantSettings.SubagentAssistant, assistant);
        var child = action == SubagentAction.Spawn ? root.PrepareNested(tail.Data) : root.GetNested(tail.Data);
        var identifier = $"agentId: {child.Data.Metadata.Id:D}";
        var output = string.Empty;
        using var parentScope = FunctionCallContext.SuppressCurrent(call.GenerationContext);

        // Reserve the existing foreground slot before selecting a branch or adding any nodes.
        // The parent tool owns cancellation, including after it transfers to a background job.
        if (!root.TryStartOperation(child, RunAsync, requiresBranchChange: false, cancellationToken, out var operation))
        {
            if (action == SubagentAction.Spawn)
            {
                child.Data.Dispose();
                child.ReleaseResources();
                throw new OperationCanceledException(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ToolContentResult.PartialText($"{identifier} is already running. Wait for completion or request stop before continuing.");
        }

        await operation;
        return $"{identifier}\n{output}";

        async Task RunAsync(CancellationToken token)
        {
            var (userNode, assistantNode, reference) = await root.DispatchAsync(() =>
                root.StartSubagentTurn(child, tail, prompt, call));

            // A sidebar stop can precede publication of this turn. Registering on an
            // already canceled slot forwards it before an explicit detach can start.
            using var stop = token.Register(() =>
            {
                if (!cancellationToken.IsCancellationRequested) call.StopInvocation();
            });

            call.SetBackgroundOutput(() => identifier);
            // Only an explicit detach or a Steer can release the next tool. A queued
            // call is already in the background because an earlier tool was slow.
            var shouldKeepOrder = call.QueuedJob is not null && !runInBackground;
            using var foreground = call.BeginForegroundBudget(
                runInBackground ? TimeSpan.Zero : Timeout.InfiniteTimeSpan,
                shouldKeepOrder ? BackgroundMode.Ordered : BackgroundMode.Independent);

            try
            {
                var result = await chatService.GenerateAsync(
                    child,
                    specializedAssistant,
                    assistantNode,
                    CompressionBoundary.Before(userNode),
                    systemPromptOverride: DefaultPrompts.SubagentSystemPrompt,
                    enableNotifications: false,
                    purpose: StatisticsModelInvocationPurpose.SubagentResponse,
                    cancellationToken: token);
                if (result.Error is { } error)
                {
                    PublishPartialOutput(error.Message);
                    throw new HandledException(new Exception($"The subagent failed: {error.Message}", error), error.GetFriendlyMessage());
                }

                output = result.Output;
            }
            catch (OperationCanceledException)
            {
                PublishPartialOutput("Stopped.");
                throw;
            }

            void PublishPartialOutput(string reason)
            {
                // Spilled partial output retains only the tail. Background notifications
                // already carry the failure reason separately.
                var text = reference.ReadLiveOutput();
                var footer = call.IsBackgrounded ? identifier : $"{reason}\n{identifier}";
                call.SetPartialOutput(ToolContentResult.PartialText(string.IsNullOrEmpty(text) ? footer : $"{text}\n{footer}"));
            }
        }
    }

    private static string StopSubagent(RootChatContext root, Guid agentId)
    {
        // Active jobs already hold this root's branch. Stop the job, not the reusable context.
        var job = root.BackgroundJobs.FindSubagentJob(agentId);
        if (job is null)
        {
            return $"Subagent {agentId:D} is not running.";
        }

        job.RequestStop();
        return $"Stop requested for agentId: {agentId:D} (job_id: {job.JobId}). Wait for the completion notification.";
    }
}