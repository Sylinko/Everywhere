using System.Diagnostics.CodeAnalysis;
using System.Text;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Prompting;
using Everywhere.Prompting.Documents;
using Everywhere.Terminal;

namespace Everywhere.Harness;

/// <summary>
/// Receives lifecycle completion callbacks for detached background jobs.
/// </summary>
public interface IChatBackgroundJobCompletionHandler
{
    /// <summary>
    /// Records a detached job's final result before the owning root can finish shutting down.
    /// </summary>
    Task OnBackgroundJobCompletedAsync(ChatBackgroundJob job);
}

/// <summary>
/// Tracks one detached tool invocation running in the background of a <see cref="RootChatContext"/>.
/// </summary>
public sealed class ChatBackgroundJob
{
    /// <summary>
    /// Gets the opaque identifier used to look up this job while the owning conversation is loaded.
    /// </summary>
    public string JobId { get; }

    /// <summary>
    /// Gets the logical tool name (e.g. <c>execute_in_terminal</c>, <c>manage_subagent</c>).
    /// </summary>
    public string ToolName { get; }

    /// <summary>
    /// Gets the human-readable job label shown in the UI tray and job list.
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// Gets the conversation context that owns this job's wake notifications.
    /// </summary>
    public ChatContext OwnerContext { get; }

    /// <summary>
    /// Gets the explicit user turn that started this detached job, or <see langword="null"/> if none.
    /// </summary>
    public ChatTurn? OwnerTurn { get; }

    /// <summary>
    /// Gets the function call message whose display blocks receive live updates from this job.
    /// </summary>
    public FunctionCallChatMessage? SourceMessage { get; }

    /// <summary>
    /// Gets when the background job was detached.
    /// </summary>
    public DateTimeOffset StartedAt { get; }

    /// <summary>
    /// Gets when the job finished, or <see langword="null"/> while running.
    /// </summary>
    public DateTimeOffset? FinishedAt { get; private set; }

    /// <summary>
    /// Gets whether execution has finished.
    /// </summary>
    public bool IsCompleted => _isCompleted;

    /// <summary>True until the batch admits this call or it is canceled before entry.</summary>
    public bool IsQueued => Volatile.Read(ref _cancelQueued) is not null;

    internal string Status
    {
        get
        {
            if (IsCompleted) return IsSuccess ? "completed" : IsStopRequested ? "canceled" : "failed";
            if (IsStopRequested) return "stopping";
            return IsQueued ? "queued" : "running";
        }
    }

    internal ToolResultRecord? ResultRecord { get; set; }
    internal Func<int, PromptNode>? RenderPage { get; set; }

    /// <summary>
    /// Gets whether the job completed without throwing an error.
    /// </summary>
    public bool IsSuccess { get; private set; }

    /// <summary>
    /// Gets the final string output once completed.
    /// </summary>
    public string? Output { get; internal set; }

    // Only the originating agent with the lookup tool can use the incremental notification.
    internal (string RequiredTool, ToolContentResult Content, string Reference)? IncrementalOutput { get; set; }

    internal string OutputLookup => $"manage_background_jobs(action=\"output\", jobId=\"{JobId}\")";

    /// <summary>
    /// Gets the error message when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public string? ErrorMessage { get; private set; }

    private readonly Lock _startLock = new();
    private CancellationTokenSource? _stopCts;
    private volatile bool _isCompleted;
    private Action<ChatBackgroundJob>? _cancelQueued;
    private ToolOutputTracker? _outputTracker;

    private int _isAutoWakeSuppressed;
    private int _isStopRequested;

    /// <summary>
    /// Gets whether cooperative cancellation has been requested for this background job.
    /// The execution token may already have been canceled during the handoff.
    /// </summary>
    public bool IsStopRequested => Volatile.Read(ref _isStopRequested) != 0 || _stopCts?.IsCancellationRequested == true;

    /// <summary>
    /// Gets whether completion of this job should record its result without automatically waking the model.
    /// </summary>
    public bool IsAutoWakeSuppressed => Volatile.Read(ref _isAutoWakeSuppressed) != 0;

    /// <summary>
    /// Initializes a tracked background job.
    /// </summary>
    public ChatBackgroundJob(
        string jobId,
        string toolName,
        string label,
        ChatContext ownerContext,
        ChatTurn? ownerTurn,
        FunctionCallChatMessage? sourceMessage,
        CancellationTokenSource? stopCts,
        ToolOutputTracker? outputTracker = null
    )
    {
        JobId = jobId;
        ToolName = toolName;
        Label = label;
        OwnerContext = ownerContext;
        OwnerTurn = ownerTurn;
        SourceMessage = sourceMessage;
        StartedAt = DateTimeOffset.UtcNow;
        _stopCts = stopCts;
        _outputTracker = outputTracker;
    }

    /// <summary>
    /// Returns live snapshots for any tool output writers that have already spilled to disk.
    /// </summary>
    public IReadOnlyList<ToolOutputSpillSnapshot> GetSpilledOutputs() =>
        Volatile.Read(ref _outputTracker)?.GetSpilledSnapshots() ?? [];

    internal static string CreateId() => $"bg-{Guid.NewGuid().ToString("N")[..16]}";

    // Queued calls have a lookup ID and turn ownership, but no invocation, timer or CTS.
    // Admission and cancellation must agree on which side owns completion.
    internal void OnQueuedCancellation(Action<ChatBackgroundJob> cancel) => _cancelQueued = cancel;

    internal bool TryStart(CancellationTokenSource stopCts)
    {
        using var scope = _startLock.EnterScope();
        if (IsStopRequested) return false;

        _cancelQueued = null;
        _stopCts = stopCts;
        return true;
    }

    internal void AttachOutputTracker(ToolOutputTracker tracker) => Volatile.Write(ref _outputTracker, tracker);

    internal void ReleaseTurnHold()
    {
        // Both completion paths publish their result before releasing the turn.
        // Even a stopped job can unblock a queued message without waking the model.
        OwnerTurn?.DecrementActiveBackgroundJobs();
        OwnerContext.DispatchAsync(OwnerContext.NotifyTurnStateChanged).Detach();
        OwnerContext.RequestDrain();
    }

    /// <summary>
    /// Requests cooperative cancellation of this background job.
    /// </summary>
    public void RequestStop(bool shouldSuppressAutoWake = false)
    {
        if (shouldSuppressAutoWake)
        {
            Interlocked.Exchange(ref _isAutoWakeSuppressed, 1);
        }

        using (_startLock.EnterScope())
        {
            if (IsCompleted || Interlocked.Exchange(ref _isStopRequested, 1) != 0) return;
            if (_cancelQueued is { } scheduleCancellation)
            {
                // Publish the cleanup task before TryStart can observe a canceled slot and
                // let its batch exit. The callback only schedules work, never runs it inline.
                _cancelQueued = null;
                scheduleCancellation(this);
                return;
            }
        }

        OwnerTurn?.Invalidate();
        try
        {
            _stopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion won the race with the stop request.
        }
    }

    /// <summary>
    /// Captures either the final output or live streaming progress from the attached display blocks.
    /// </summary>
    public string ReadLiveOutput()
    {
        if (IsCompleted)
        {
            if (IsSuccess) return Output ?? string.Empty;
            var builder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(ErrorMessage))
            {
                builder.AppendLine($"Error: {ErrorMessage}");
            }

            if (!string.IsNullOrWhiteSpace(Output))
            {
                builder.Append(Output);
            }

            return builder.ToString().Trim();
        }

        return SourceMessage is null ? string.Empty : ReadLiveOutput(SourceMessage.DisplayBlocks);
    }

    // The display sink publishes a stable block snapshot. Read it once for both the
    // handoff (before job registration) and subsequent requests for live output.
    internal static string ReadLiveOutput(IReadOnlyList<ChatPluginDisplayBlock> blocks)
    {
        var live = new StringBuilder();
        var hasEarlierOmission = false;
        var hasTerminalBlock = false;
        foreach (var block in blocks)
        {
            var text = block.ReadLiveOutput();
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (block is ChatPluginTerminalDisplayBlock)
            {
                hasTerminalBlock = true;
                text = TerminalLineBuffer.StripOmissionPrefix(text, out var blockOmitted);
                if (blockOmitted)
                {
                    hasEarlierOmission = true;
                }
            }

            var trimmedText = text.TrimEnd();
            if (trimmedText.Length == 0) continue;

            if (live.Length > 0)
            {
                live.Append('\n');
            }

            live.Append(trimmedText);
        }

        if (live.Length == 0)
        {
            return hasEarlierOmission ? "[earlier output omitted]" : string.Empty;
        }

        var combined = live.ToString().Trim();
        return hasTerminalBlock || hasEarlierOmission ?
            TerminalLineBuffer.TruncateTail(combined, TerminalLineBuffer.DefaultPreviewLength, hasEarlierOmission) :
            combined;
    }

    internal void MarkCompleted(bool isSuccess, string? output, string? errorMessage)
    {
        Volatile.Write(ref _outputTracker, null);
        IsSuccess = isSuccess;
        Output = output;
        ErrorMessage = errorMessage;
        FinishedAt = DateTimeOffset.UtcNow;
        _isCompleted = true;
        // Publish completion even when a service wake intentionally retains the turn hold.
        OwnerTurn?.Invalidate();
    }
}

/// <summary>
/// Manages detached long-running tool invocations owned by one <see cref="RootChatContext"/>.
/// </summary>
public sealed class ChatBackgroundJobManager : IDisposable
{
    /// <summary>
    /// Gets a snapshot of currently running background jobs in registration order.
    /// </summary>
    public IReadOnlyList<ChatBackgroundJob> ActiveJobs
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _orderedJobs.AsValueEnumerable().Where(static j => !j.IsCompleted).ToArray();
        }
    }

    private readonly RootChatContext _root;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, ChatBackgroundJob> _jobsById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ChatBackgroundJob> _orderedJobs = [];

    private bool _isDisposed;

    /// <summary>
    /// Initializes a background job manager owned by <paramref name="root"/>.
    /// </summary>
    public ChatBackgroundJobManager(RootChatContext root)
    {
        _root = root;
    }

    /// <summary>
    /// Returns the currently running background jobs owned by <paramref name="turn"/> in registration order.
    /// </summary>
    public IReadOnlyList<ChatBackgroundJob> GetActiveTurnJobs(ChatTurn turn)
    {
        using var scope = _sync.EnterScope();
        return _orderedJobs.AsValueEnumerable().Where(j => !j.IsCompleted && ReferenceEquals(j.OwnerTurn, turn)).ToArray();
    }

    internal ChatBackgroundJob? FindSubagentJob(Guid agentId)
    {
        return ActiveJobs.AsValueEnumerable().LastOrDefault(candidate =>
            candidate.SourceMessage?.DisplayBlocks.Any(block =>
                block is ChatPluginSubagentReferenceBlock reference && reference.AgentId == agentId) is true);
    }

    /// <summary>
    /// Registers an already-running detached tool task as a background job retained under <see cref="RootChatContext"/>.
    /// If shutdown has closed admission, cancels and awaits the task before reporting cancellation to its foreground owner.
    /// </summary>
    public async ValueTask<ChatBackgroundJob> RegisterDetachedJobAsync(
        ChatContext ownerContext,
        ChatTurn? ownerTurn,
        string toolName,
        string label,
        FunctionCallChatMessage? sourceMessage,
        Task<(ToolResultRecord Record, Exception? Error)> executionTask,
        CancellationTokenSource stopCts,
        IChatBackgroundJobCompletionHandler completionHandler,
        ToolOutputTracker? outputTracker = null
    )
    {
        // History outlives this registry. An old lookup or stop must not target a new job
        // just because it was started in the same order after reloading the conversation.
        var job = new ChatBackgroundJob(
            ChatBackgroundJob.CreateId(),
            toolName,
            string.IsNullOrWhiteSpace(label) ? toolName : label,
            ownerContext,
            ownerTurn,
            sourceMessage,
            stopCts,
            outputTracker);

        if (_root.TryStartBackgroundTool(() => Register(job), RunJobAsync)) return job;

        // Shutdown already took its snapshot of operations. The foreground caller is in that
        // snapshot, so it must not finish until the invocation releases its generation hold.
        using (stopCts)
        {
            await Task.WhenAll(stopCts.CancelAsync(), executionTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new OperationCanceledException(stopCts.Token);
        }

        async Task RunJobAsync(CancellationToken rootToken)
        {
            await using var linkedStop = rootToken.Register(() => job.RequestStop());
            await ObserveAsync(job, executionTask, stopCts, completionHandler.OnBackgroundJobCompletedAsync, rootToken).ConfigureAwait(false);
        }
    }

    internal void Register(ChatBackgroundJob job)
    {
        using (_sync.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            _jobsById.Add(job.JobId, job);
            _orderedJobs.Add(job);
        }

        job.OwnerTurn?.IncrementActiveBackgroundJobs();
        job.OwnerContext.DispatchAsync(job.OwnerContext.NotifyTurnStateChanged).Detach();
    }

    internal static async Task ObserveAsync(
        ChatBackgroundJob job,
        Task<(ToolResultRecord Record, Exception? Error)> executionTask,
        CancellationTokenSource stopCts,
        Func<ChatBackgroundJob, Task> completeAsync,
        CancellationToken rootToken)
    {
        var ownerContext = job.OwnerContext;
        var isSuccess = false;
        string? errorMessage = null;
        string? output = null;
        try
        {
            var result = await executionTask.ConfigureAwait(false);
            var content = result.Record.Result as ToolContentResult;
            if (result.Error is { } error)
            {
                errorMessage = stopCts.IsCancellationRequested ? "Stopped." : error.Message;
            }

            // Only an explicit partial result is output on failure. A display block may
            // contain request arguments or a progress label rather than a tool response.
            if (result.Error is null || content is not null)
            {
                isSuccess = result.Error is null && content?.IsError is not true;
                if (result.Record.Result is ChatFunctionResult or ChatAttachment or PromptDocument ||
                    result.Record.Files.Length > 0 ||
                    content?.Blocks.Any(block => block is ToolContentBlock.SpillOutput or ToolContentBlock.Uri { MediaType: not null }) is true)
                {
                    job.ResultRecord = result.Record;
                }

                output = result.Record.Result switch
                {
                    ToolContentResult rich => rich.FormatLocalText(result.Record, ownerContext.WorkingDirectory),
                    ChatFunctionResult value => value.Value?.ToString(),
                    TextAttachment text => text.Text,
                    ModAttachment { FallbackPrompt: { Length: > 0 } fallback } => fallback,
                    ChatAttachment attachment => attachment.HeaderKey.ToString(),
                    var value => value?.ToString()
                };
            }
        }
        catch (OperationCanceledException)
        {
            errorMessage = "Stopped.";
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
        }
        finally
        {
            stopCts.Dispose();
        }

        if (errorMessage is not null) errorMessage = TokenHelper.Omit(errorMessage, 1024);
        job.MarkCompleted(isSuccess, output, errorMessage);

        try
        {
            if (rootToken.IsCancellationRequested) job.RequestStop(shouldSuppressAutoWake: true);
            await completeAsync(job).ConfigureAwait(false);
        }
        finally
        {
            job.ReleaseTurnHold();
        }
    }

    /// <summary>
    /// Gets whether any detached background job in this session is still running.
    /// </summary>
    public bool HasActiveJobs
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _orderedJobs.AsValueEnumerable().Any(static j => !j.IsCompleted);
        }
    }

    /// <summary>
    /// Returns a snapshot of all jobs tracked during this session (running and completed).
    /// </summary>
    public IReadOnlyList<ChatBackgroundJob> ListJobs()
    {
        using var scope = _sync.EnterScope();
        return [.. _orderedJobs];
    }

    /// <summary>
    /// Looks up a job by identifier.
    /// </summary>
    public bool TryGetJob(string jobId, [NotNullWhen(true)] out ChatBackgroundJob? job)
    {
        using var scope = _sync.EnterScope();
        return _jobsById.TryGetValue(jobId, out job);
    }

    /// <summary>
    /// Requests cancellation of the specified job if it exists and is still running.
    /// </summary>
    public bool TryStopJob(string jobId)
    {
        ChatBackgroundJob? job;
        using (_sync.EnterScope())
        {
            if (!_jobsById.TryGetValue(jobId, out job)) return false;
        }

        if (job.IsCompleted) return false;
        job.RequestStop();
        return true;
    }

    /// <summary>
    /// Stops running background jobs belonging to <paramref name="context"/> (or all session jobs when <paramref name="context"/> is the root).
    /// </summary>
    public void StopContextJobs(ChatContext context, bool shouldSuppressAutoWake = false)
    {
        var isRoot = ReferenceEquals(context, _root);
        ChatBackgroundJob[] running;
        using (_sync.EnterScope())
        {
            running = _orderedJobs.AsValueEnumerable().Where(j => !j.IsCompleted && (isRoot || ReferenceEquals(j.OwnerContext, context))).ToArray();
        }

        foreach (var job in running)
        {
            job.RequestStop(shouldSuppressAutoWake);
        }
    }

    /// <summary>
    /// Stops all currently running background jobs in this session.
    /// </summary>
    public void StopAll()
    {
        ChatBackgroundJob[] running;
        using (_sync.EnterScope())
        {
            running = _orderedJobs.Where(static j => !j.IsCompleted).ToArray();
        }

        foreach (var job in running)
        {
            job.RequestStop();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        using (_sync.EnterScope())
        {
            if (_isDisposed) return;
            _isDisposed = true;
            foreach (var job in _orderedJobs)
            {
                job.RequestStop();
            }

            _jobsById.Clear();
            _orderedJobs.Clear();
        }
    }
}
