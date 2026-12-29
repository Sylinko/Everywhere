using Everywhere.Harness;

namespace Everywhere.Chat;

partial class ChatService
{
    // The root owns one continuation for the waiting suffix. Each call has a stable public
    // handle immediately, but only obtains invocation resources and consent on admission.
    private async Task QueueToolsAsync(
        ChatContext chat,
        GenerationContext generation,
        List<ToolInvocation> remaining,
        long hardCancelEpoch)
    {
        var root = chat.Root;
        var predecessor = chat.ToolExecutionTail;
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn = generation.AppendTailNode.Turn;

        if (!generation.TryRetainBackgroundHold()) throw new ObjectDisposedException(nameof(GenerationContext));
        if (!root.TryStartBackgroundTool(Register, ExecuteAsync))
        {
            await generation.ReleaseBackgroundHoldAsync();
            throw new OperationCanceledException();
        }

        chat.ToolExecutionTail = released.Task;
        await chat.DispatchAsync(() =>
        {
            foreach (var item in remaining)
            {
                var job = item.QueuedJob ?? throw new InvalidOperationException("Missing queued tool registration.");
                var receipt = $"Tool call queued (job_id: {job.JobId}). Waiting for earlier calls. " +
                    "You will receive the result automatically. Do not repeat the call or poll for completion.";
                item.Handoff = (receipt, null);
                item.Message.AddResult(new ToolResultRecord(item.Call.Name, item.Binding?.Plugin.Key, item.Call.CallId, receipt));
            }
        });

        void Register()
        {
            foreach (var item in remaining)
            {
                var binding = item.Binding ?? throw new InvalidOperationException("Cannot queue an unbound tool.");
                var job = new ChatBackgroundJob(
                    ChatBackgroundJob.CreateId(),
                    item.Call.Name,
                    BuildBackgroundJobLabel(item.Call, binding),
                    chat,
                    turn,
                    item.Message,
                    null);
                item.QueuedJob = job;
                job.OnQueuedCancellation(canceled => item.BackgroundCompletion = Task.Run(() => CancelQueuedAsync(canceled)));
                root.BackgroundJobs.Register(job);
            }
        }

        async Task CancelQueuedAsync(ChatBackgroundJob job)
        {
            job.MarkCompleted(false, null, "Canceled before execution.");
            try
            {
                await HandleBackgroundJobCompletedAsync(job, hardCancelEpoch);
            }
            finally
            {
                job.ReleaseTurnHold();
            }
        }

        Task CompleteAsync(ChatBackgroundJob job) => HandleBackgroundJobCompletedAsync(job, hardCancelEpoch);

        async Task ExecuteAsync(CancellationToken rootToken)
        {
            try
            {
                // Even an entirely canceled batch must not let its successor overtake the
                // predecessor. Only completion matters here, never the predecessor's result.
                await predecessor.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                for (var start = 0; start < remaining.Count;)
                {
                    start = await RunToolSliceAsync(remaining, start, RunAsync);
                }
            }
            finally
            {
                released.TrySetResult();
                try
                {
                    // Independent commands can outlive this batch's place in the stream.
                    // They still need its generation and root operation until cleanup finishes.
                    await Task.WhenAll(remaining.Select(item => item.BackgroundCompletion ?? Task.CompletedTask));
                }
                finally
                {
                    await generation.ReleaseBackgroundHoldAsync();
                }
            }

            async Task RunAsync(ToolInvocation item)
            {
                if (item.QueuedJob is not { } job || item.Binding is not { } binding) return;
                if (rootToken.IsCancellationRequested || chat.HardCancelEpoch != hardCancelEpoch)
                {
                    job.RequestStop(shouldSuppressAutoWake: true);
                    return;
                }

                var stop = root.CreateBackgroundCancellationTokenSource();
                if (!job.TryStart(stop))
                {
                    stop.Dispose();
                    return;
                }

                FunctionCallContext? context = null;
                Task<(ToolResultRecord Record, Exception? Error)> execution;
                try
                {
                    context = await chat.DispatchAsync(() => CreateCallContext(item, binding, generation, chat, true, stop.Token));
                    execution = InvokeAsync(context);
                }
                catch (Exception ex)
                {
                    execution = Task.FromException<(ToolResultRecord, Exception?)>(ex);
                }

                var completion = ChatBackgroundJobManager.ObserveAsync(job, execution, stop, CompleteAsync, rootToken);
                item.BackgroundCompletion = completion;
                await (context?.WaitForOrderReleaseAsync(completion) ?? completion);

                async Task<(ToolResultRecord Record, Exception? Error)> InvokeAsync(FunctionCallContext active)
                {
                    await using var lifetime = active;
                    active.TryMoveToBackground();
                    job.AttachOutputTracker(active.OutputTracker);
                    using var ambient = generation.EnterFunctionCallContext(active);
                    stop.Token.ThrowIfCancellationRequested();
                    var preview = binding.Function.BeforeCallHook?.Invoke(item.Call);
                    var result = await InvokeFunctionAsync(generation.Session, item.Call, active, preview, stop.Token);
                    job.RenderPage = active.RenderPage;
                    return result;
                }
            }
        }
    }
}
