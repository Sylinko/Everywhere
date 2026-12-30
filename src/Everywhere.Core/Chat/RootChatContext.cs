using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.Utilities;
using Serilog;

namespace Everywhere.Chat;

/// <summary>
/// Owns a root conversation and the work of all its nested contexts. The manager closes roots
/// before releasing storage. Stopping and draining work never requires an Avalonia dispatcher.
/// </summary>
public sealed partial class RootChatContext : ChatContext, IAsyncDisposable
{
    /// <inheritdoc />
    public override RootChatContext Root => this;

    /// <inheritdoc />
    /// <remarks>
    /// Computes and returns the workspace path without creating the directory on disk.
    /// Callers that require the directory to exist before use (such as spawning a process or writing files)
    /// must create it explicitly.
    /// </remarks>
    public override string WorkingDirectory { get; }

    internal IChatTurnLoader? Loader { get; }

    internal ConcurrentDictionary<string, bool> SharedApprovalRules { get; } = new();

    internal ChatPluginUserInterfaceBroker SharedUserInterfaceBroker { get; }

    /// <summary>
    /// Gets the background job manager tracking detached tools owned by this root session.
    /// </summary>
    public ChatBackgroundJobManager BackgroundJobs { get; }

    /// <summary>
    /// Gets whether this conversation has reusable subagents on any branch.
    /// </summary>
    public bool HasSubagents => Data.Subagents.Count > 0;

    /// <summary>
    /// Gets whether the displayed branch can be changed without redirecting a generation
    /// or a detached tool's completion. Other conversations can still be opened.
    /// </summary>
    public bool CanChangeBranch
    {
        get
        {
            using var scope = _lifetimeLock.EnterScope();
            return !HasBranchWork;
        }
    }

    // The manager indexes this same reference. Only accepted work promotes it; views and
    // pending saves retain the context through their own ordinary strong references.
    internal ResilientReference<RootChatContext> Reference { get; }

    internal bool HasWork
    {
        get
        {
            using var scope = _lifetimeLock.EnterScope();
            return HasChatWork;
        }
    }

    // The lifetime lock protects both kinds of work. A read-only follow-up must keep the root
    // alive for shutdown, but it cannot change the conversation or delay stable publication.
    private bool HasChatWork => _operations.Any(static operation => operation.Kind != OperationKind.TurnCompletion);

    // A job is marked complete before it hands its result to the next foreground operation.
    // Keep the branch until the whole operation exits, including that handoff.
    private bool HasBranchWork => _operations.Any(static operation => operation.OwnsBranch);

    internal bool CanAcceptWork
    {
        get
        {
            using var scope = _lifetimeLock.EnterScope();
            return !(_isStopping || Data.Metadata.IsArchived || _disposeTask is not null || Data.IsDisposed);
        }
    }

    /// <summary>
    /// Raised after all work that can change the conversation ends, excluding private follow-ups.
    /// The manager uses this boundary for final persistence and stable sync publication.
    /// </summary>
    public event EventHandler? Idle;

    // A continuation adds a parent reference without necessarily changing the parent branch.
    internal event EventHandler<NestedChatContext>? SubagentContinued;

    private readonly Lock _lifetimeLock = new();
    private readonly Dictionary<ChatContext, Operation> _foregroundOperations = new();
    private readonly HashSet<Operation> _operations = [];
    private readonly Dictionary<ChatData, NestedChatContext> _children = new(ReferenceEqualityComparer.Instance);

    private CancellationTokenSource _lifetimeCancellation = new();
    private (Operation Operation, TaskCompletionSource Ready)? _turnCompletion;
    private bool _isStopping;
    private Task? _disposeTask;
    private Task _workAdmission = Task.CompletedTask;

    /// <summary>
    /// Attaches a new runtime to canonical data without starting work or creating a presentation.
    /// </summary>
    internal RootChatContext(ChatData data, IChatTurnLoader? loader) : base(data, null, null)
    {
        Loader = loader;
        Reference = new ResilientReference<RootChatContext>(this, isActive: false);
        WorkingDirectory = GetWorkingDirectoryPath(data.Metadata);
        SharedUserInterfaceBroker = new ChatPluginUserInterfaceBroker(SetHasNotification);
        BackgroundJobs = new ChatBackgroundJobManager(this);
        foreach (var child in data.Subagents.Values)
        {
            CreateNested(child);
        }

        foreach (var node in data.GetAllNodes().Where(node => node.IsMessageLoaded))
        {
            AttachNestedContexts(node.Message);
        }
    }

    internal bool HasOperation(ChatContext context)
    {
        using var scope = _lifetimeLock.EnterScope();
        return _foregroundOperations.ContainsKey(context);
    }

    /// <summary>
    /// Computes this chat's persistent workspace path under <see cref="RuntimeConstants.UserFolderPath"/>
    /// using its UTC creation date and the last 12 hexadecimal ID characters, without creating it on disk.
    /// </summary>
    /// <remarks>
    /// The path is stable across restarts and time zones. The shortened ID accepts a small collision risk within each date;
    /// it is a directory name, not a replacement for the full chat ID. Historical shared workspaces are not moved here.
    /// </remarks>
    internal static string GetWorkingDirectoryPath(ChatMetadata metadata)
    {
        var date = metadata.DateCreated.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var directoryName = metadata.Id.ToString("N")[^12..];
        return RuntimeConstants.GetUserFolderPath("workspaces", date, directoryName);
    }

    internal bool TryStartOperation(
        ChatContext context,
        Func<CancellationToken, Task> action,
        bool requiresBranchChange,
        CancellationToken cancellationToken,
        out Task task)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (AdmitForeground(context, requiresBranchChange, cancellationToken) is not { } operation)
        {
            task = Task.CompletedTask;
            return false;
        }

        var admission = _workAdmission;
        RunOperationAsync(context, operation, token => RunAfterAdmissionAsync(context, admission, action, token)).Detach();
        task = operation.Completion.Task;
        return true;
    }

    /// <summary>
    /// Admits foreground work with a short initialization in the execution domain. The
    /// initialization task is the receipt; the ordinary operation still owns the continuation,
    /// cancellation cleanup and shutdown retention. No extra TCS is needed.
    /// </summary>
    internal bool TryStartOperation<T>(
        ChatContext context,
        Func<T?> initialize,
        Func<T, CancellationToken, Task> action,
        bool requiresBranchChange,
        ChatInputDeliveryMode? inputMode,
        [NotNullWhen(true)] out Task<T?>? initialized,
        out Task task)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (AdmitForeground(context, requiresBranchChange, CancellationToken.None, inputMode) is not { } operation)
        {
            initialized = null;
            task = Task.CompletedTask;
            return false;
        }

        var initialization = InitializeOperationAsync(context, _workAdmission, initialize);
        RunOperationAsync(
            context,
            operation,
            async token =>
            {
                var value = await initialization.ConfigureAwait(false);
                if (value is null) return;

                // As with ordinary foreground work, cancellation must enter the action's cleanup.
                await Task.Run(() => action(value, token), CancellationToken.None).ConfigureAwait(false);
            }).Detach();
        initialized = initialization;
        task = operation.Completion.Task;
        return true;
    }

    // The caller holds _lifetimeLock through admission and operation scheduling.
    private Operation? AdmitForeground(
        ChatContext context,
        bool requiresBranchChange,
        CancellationToken cancellationToken,
        ChatInputDeliveryMode? inputMode = null)
    {
        if (_isStopping || Data.Metadata.IsArchived || _disposeTask is not null || Data.IsDisposed || context.Data.IsDisposed ||
            _foregroundOperations.ContainsKey(context) || (requiresBranchChange && HasBranchWork) ||
            (inputMode is { } mode && !context.CanStartInput(mode)))
        {
            return null;
        }

        // A drain can still belong to the same reply. Until the branch is released,
        // the actual change to the response tail decides whether it was superseded.
        if (context == this && _turnCompletion is { Ready.Task.IsCompleted: true } completion)
        {
            completion.Operation.RequestCancellation();
        }

        var operation = new Operation(OperationKind.Foreground, _lifetimeCancellation.Token, cancellationToken);
        _foregroundOperations.Add(context, operation);
        TrackOperation(operation);
        return operation;
    }

    internal Task StartBackgroundOperation(
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_isStopping || _disposeTask is not null)
        {
            return Task.FromCanceled(new CancellationToken(true));
        }

        return StartBackgroundOperation(new Operation(OperationKind.Auxiliary, _lifetimeCancellation.Token, cancellationToken), action);
    }

    // Publish the job and admit its completion under the same gate as StopAsync. A rejected
    // transfer stays with the foreground operation that already owns the running tool.
    internal bool TryStartBackgroundTool(Action register, Func<CancellationToken, Task> action)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_isStopping || _disposeTask is not null) return false;

        register();
        StartBackgroundOperation(new Operation(OperationKind.BackgroundTool, _lifetimeCancellation.Token, CancellationToken.None), action).Detach();
        return true;
    }

    // Keep the original session until all writers release the branch. A stopped job
    // can deliver a record-only result in a separate foreground after this reply.
    internal Task RunTurnCompletionAsync(GenerationContext generation, Func<CancellationToken, Task> action)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_isStopping || _disposeTask is not null || !_foregroundOperations.TryGetValue(this, out var foreground) ||
            foreground.Cancellation.IsCancellationRequested || !generation.TryRetainBackgroundHold())
        {
            return Task.CompletedTask;
        }

        _turnCompletion?.Operation.RequestCancellation();
        var operation = new Operation(OperationKind.TurnCompletion, _lifetimeCancellation.Token, foreground.Cancellation.Token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _turnCompletion = (operation, ready);
        Data.BranchChanged += CancelOnBranchChange;
        return StartBackgroundOperation(operation, RunAsync);

        void CancelOnBranchChange(object? sender, EventArgs args)
        {
            using var gate = _lifetimeLock.EnterScope();
            if (_turnCompletion?.Operation == operation &&
                (ready.Task.IsCompleted || ChatData.GetResponseTail(Data.SelectedNodes) != generation.AppendTailNode))
            {
                operation.RequestCancellation();
            }
        }

        async Task RunAsync(CancellationToken token)
        {
            try
            {
                await ready.Task.WaitAsync(token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (foreground.Completion.Task.IsCompletedSuccessfully && !token.IsCancellationRequested)
                {
                    await action(token).ConfigureAwait(false);
                }
            }
            finally
            {
                Data.BranchChanged -= CancelOnBranchChange;
                using (_lifetimeLock.EnterScope())
                {
                    if (_turnCompletion?.Operation == operation)
                    {
                        _turnCompletion = null;
                    }
                }

                await generation.ReleaseBackgroundHoldAsync().ConfigureAwait(false);
                if (operation.CancellationCompletion is { } cancellation)
                {
                    await cancellation.ConfigureAwait(false);
                }
            }
        }
    }

    private Task StartBackgroundOperation(Operation operation, Func<CancellationToken, Task> action)
    {
        TrackOperation(operation);
        var admission = _workAdmission;
        RunOperationAsync(null, operation, token => RunAfterAdmissionAsync(null, admission, action, token)).Detach();
        return operation.Completion.Task;
    }

    /// <summary>
    /// Accepts a short external mutation and queues it immediately, preserving the caller's order.
    /// Unlike internal DispatchAsync calls, admission closes when this root stops.
    /// </summary>
    internal Task ApplyAsync(Action mutation)
    {
        using var scope = _lifetimeLock.EnterScope();
        return ScheduleMutation(mutation);
    }

    /// <summary>
    /// Admits an external path choice in the same order as other mutations and foreground starts.
    /// A choice refused during generation must not be replayed when the conversation becomes idle.
    /// </summary>
    internal async Task<bool> TryChangeBranchAsync(Action change)
    {
        Task pending;
        using (_lifetimeLock.EnterScope())
        {
            if (HasBranchWork) return false;
            pending = ScheduleMutation(change);
        }

        await pending.ConfigureAwait(false);
        return true;
    }

    // The caller holds _lifetimeLock through admission and scheduling.
    private Task ScheduleMutation(Action mutation)
    {
        if (_isStopping || _disposeTask is not null)
        {
            return Task.FromCanceled(new CancellationToken(true));
        }

        var operation = new Operation(OperationKind.Auxiliary, _lifetimeCancellation.Token, CancellationToken.None);
        TrackOperation(operation);
        var shouldWait = !_workAdmission.IsCompleted;
        var pending = shouldWait ? ApplyAfterAdmissionAsync(_workAdmission, mutation) : EnqueueAsync(mutation);
        if (shouldWait)
        {
            // Preserve external mutation order across the work admission boundary,
            // including calls arriving after commit but before earlier queued mutations resume.
            _workAdmission = pending;
        }

        RunOperationAsync(null, operation, _ => pending).Detach();
        return operation.Completion.Task;
    }

    private void TrackOperation(Operation operation)
    {
        var shouldNotify = operation.OwnsBranch && !HasBranchWork;
        _operations.Add(operation);
        Reference.IsActive = true;
        if (shouldNotify)
        {
            DispatchAsync(NotifyBranchAvailabilityChanged).Detach();
        }
    }

    private void NotifyBranchAvailabilityChanged() => OnPropertyChanged(nameof(CanChangeBranch));

    private async Task RunOperationAsync(ChatContext? context, Operation operation, Func<CancellationToken, Task> action)
    {
        Exception? failure = null;
        try
        {
            // Accepted work enters its normal cleanup path even if cancellation precedes scheduling.
            await action(operation.Cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            try
            {
                if (context is not null)
                {
                    await FinishForegroundAsync(context, operation).ConfigureAwait(false);
                }
            }
            catch (Exception exception)
            {
                failure ??= exception;
            }
            finally
            {
                bool isIdle;
                using (_lifetimeLock.EnterScope())
                {
                    operation.Cancellation.Dispose();
                    _operations.Remove(operation);
                    isIdle = operation.Kind != OperationKind.TurnCompletion && !HasChatWork;
                    Reference.IsActive = _operations.Count != 0;
                    if (failure is OperationCanceledException canceled)
                    {
                        operation.Completion.TrySetCanceled(canceled.CancellationToken);
                    }
                    else if (failure is not null)
                    {
                        operation.Completion.TrySetException(failure);
                    }
                    else
                    {
                        operation.Completion.TrySetResult();
                    }

                    if (operation.OwnsBranch && !HasBranchWork)
                    {
                        _turnCompletion?.Ready.TrySetResult();
                        DispatchAsync(NotifyBranchAvailabilityChanged).Detach();
                    }
                }
                if (isIdle)
                {
                    Idle?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }

    /// <summary>
    /// Under the manager's commit gate, reserve an idle model for a detached capture or
    /// received commit. Complete the returned signal to let queued work enter in order.
    /// </summary>
    internal TaskCompletionSource? TryDeferWorkWhenIdle()
    {
        using var scope = _lifetimeLock.EnterScope();
        if (HasChatWork || _isStopping || _disposeTask is not null)
        {
            return null;
        }
        var admission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workAdmission = admission.Task;
        return admission;
    }

    private async Task RunAfterAdmissionAsync(
        ChatContext? context,
        Task admission,
        Func<CancellationToken, Task> action,
        CancellationToken token)
    {
        if (context is not null) await DispatchAsync(context.NotifyOperationChanged).ConfigureAwait(false);
        await AwaitAdmissionAsync(admission).ConfigureAwait(false);
        // Accepted work still enters its cleanup when cancellation precedes scheduling.
        await Task.Run(() => action(token), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<T> InitializeOperationAsync<T>(ChatContext context, Task admission, Func<T> initialize)
    {
        await DispatchAsync(context.NotifyOperationChanged).ConfigureAwait(false);
        await AwaitAdmissionAsync(admission).ConfigureAwait(false);
        // Initialization retains accepted input even if cancellation has already been requested.
        return await EnqueueAsync(initialize).ConfigureAwait(false);
    }

    private static async Task AwaitAdmissionAsync(Task admission)
    {
        try
        {
            await admission.ConfigureAwait(false);
        }
        catch
        {
            // The preceding publication or mutation reports its own error. Independently
            // accepted work still enters initialization and cleanup, even when canceled.
        }
    }

    private async Task ApplyAfterAdmissionAsync(Task admission, Action mutation)
    {
        await AwaitAdmissionAsync(admission).ConfigureAwait(false);
        await EnqueueAsync(mutation).ConfigureAwait(false);
    }

    private async Task FinishForegroundAsync(ChatContext context, Operation operation)
    {
        Task cancellation;
        using (_lifetimeLock.EnterScope())
        {
            cancellation = operation.CloseCancellation();
        }

        try
        {
            await cancellation.ConfigureAwait(false);
        }
        finally
        {
            await DispatchAsync(() =>
            {
                using (_lifetimeLock.EnterScope())
                {
                    _foregroundOperations.Remove(context);
                }

                context.NotifyOperationChanged();
            }).ConfigureAwait(false);

            // Recheck work that arrived after the last drain (including a canceled
            // foreground) while this operation still owns the branch and prevents idle.
            context.RequestDrain();
        }
    }

    private void SetHasNotification(bool hasNotification)
    {
        DispatchAsync(() => SetMetadataState(ChatContextMetadataStates.HasNotification, hasNotification)).Detach();
    }

    internal void CancelOperation(ChatContext context)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (context == this)
        {
            _turnCompletion?.Operation.RequestCancellation();
        }

        if (_foregroundOperations.TryGetValue(context, out var operation))
        {
            operation.RequestCancellation();
        }
    }

    internal CancellationTokenSource CreateBackgroundCancellationTokenSource()
    {
        using var scope = _lifetimeLock.EnterScope();
        return CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCancellation.Token);
    }

    internal NestedChatContext AttachSubagent(ChatData data)
    {
        Data.AttachSubagent(data);
        var child = CreateNested(data);
        OnPropertyChanged(nameof(HasSubagents));
        return child;
    }

    // Run in the root's serial domain after admission. Neither persistence nor the sidebar
    // should see a new agent without its first turn and the parent's reference to it.
    internal (ChatMessageNode User, ChatMessageNode Reply, ChatPluginSubagentReferenceBlock Reference) StartSubagentTurn(
        NestedChatContext child,
        ChatMessageNode tail,
        string prompt,
        FunctionCallContext call)
    {
        var data = child.Data;
        if (data.SelectedNodes[^1] != tail)
        {
            data.ShowPathTo(tail);
        }

        var user = data.StartTurn(new UserChatMessage(prompt, []));
        var reply = data.Append(new AssistantChatMessage { IsBusy = true });
        child.SetTurnApproval(user.Turn, call.GenerationContext.ApprovalState);

        var isNew = tail == data.RootNode;
        if (isNew)
        {
            AttachNested(child);
            Data.AttachSubagent(data);
        }

        var reference = new ChatPluginSubagentReferenceBlock(data.Metadata.Id, user.Id);
        call.FunctionCallChatMessage.DisplaySink.AppendBlock(reference);
        if (isNew)
        {
            OnPropertyChanged(nameof(HasSubagents));
        }
        else
        {
            SubagentContinued?.Invoke(this, child);
        }

        return (user, reply, reference);
    }

    internal NestedChatContext GetSubagent(Guid agentId) => GetNested(Data.Subagents[agentId]);

    /// <summary>
    /// Resolves the last child turn visible to a caller, not the latest turn on another
    /// branch or device. A queued tool must not see calls later in the same assistant.
    /// </summary>
    internal async Task<ChatMessageNode?> ResolveSubagentTailAsync(
        Guid agentId,
        ChatMessageNode historyTail,
        FunctionCallChatMessage? beforeCall = null,
        CancellationToken cancellationToken = default)
    {
        if (!Data.Subagents.TryGetValue(agentId, out var child))
        {
            return null;
        }

        var path = Data.GetPathTo(historyTail);
        for (var index = path.Count - 1; index >= 0; index--)
        {
            var node = path[index];
            if (node.MessageKind != ChatMessageKind.Assistant) continue;
            if (!node.IsMessageLoaded)
            {
                await EnsureTurnLoadedAsync(node.Turn, cancellationToken);
            }

            var assistant = (AssistantChatMessage)node.Message;
            var reference = assistant.Items
                .AsValueEnumerable()
                .OfType<AssistantChatMessageFunctionCallSpan>()
                .SelectMany(span => span.Items)
                .TakeWhile(call => call != beforeCall)
                .SelectMany(call => call.DisplayBlocks)
                .OfType<ChatPluginSubagentReferenceBlock>()
                .LastOrDefault(block => block.AgentId == agentId);
            if (reference is not null)
            {
                return child.FindTurn(reference.TurnId)?.SelectedNodes[^1];
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves an embedded conversation already attached to this root, without creating a runtime
    /// or searching another root. The owning presentation uses this when opening a subagent view.
    /// </summary>
    public NestedChatContext GetNested(ChatData data)
    {
        using var scope = _lifetimeLock.EnterScope();
        return _children[data];
    }

    internal bool HasNested(ChatData data)
    {
        using var scope = _lifetimeLock.EnterScope();
        return _children.ContainsKey(data);
    }

    internal void DetachNestedContexts(ChatMessage message)
    {
        foreach (var data in ChatMessageResources.GetChildData(message))
        {
            using var scope = _lifetimeLock.EnterScope();
            if (!_children.Remove(data, out var child))
            {
                continue;
            }
            foreach (var node in data.GetAllNodes().Where(node => node.IsMessageLoaded))
            {
                DetachNestedContexts(node.Message);
            }
            child.ReleaseResources();
        }
    }

    internal NestedChatContext AttachNested(NestedChatContext child)
    {
        using var scope = _lifetimeLock.EnterScope();
        // Registering an embedded runtime does not admit agent work. Loading and received
        // commits must finish attaching their already-owned data while StopAsync drains work.
        // Foreground/background admission remains closed until ResumeAfterStop.
        ObjectDisposedException.ThrowIf(Data.IsDisposed, this);
        _children.Add(child.Data, child);
        foreach (var node in child.Data.GetAllNodes().Where(node => node.IsMessageLoaded))
        {
            child.AttachNestedContexts(node.Message);
        }

        return child;
    }

    /// <summary>
    /// Stops accepting operations, cancels all owned work, and awaits its final model updates.
    /// Repeated callers may safely await the same outstanding operations.
    /// </summary>
    public async Task StopAsync()
    {
        Task[] operations;
        Task cancellation;
        using (_lifetimeLock.EnterScope())
        {
            if (_disposeTask?.IsCompleted is true)
            {
                return;
            }

            _isStopping = true;
            operations = _operations.Select(operation => operation.Completion.Task).ToArray();
            cancellation = _lifetimeCancellation.CancelAsync();
        }

        // Archive can reuse this root after restoration. Keep undelivered inputs paused
        // just as on a user Stop, without dropping pending or late tool results.
        PendingInputs.CancelDrain();

        try
        {
            await cancellation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Log.ForContext<RootChatContext>().Warning(exception, "A chat cancellation callback failed.");
        }

        try
        {
            await Task.WhenAll(operations).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.ForContext<RootChatContext>().Warning(exception, "Chat work failed while stopping.");
        }

        await DispatchAsync(() =>
        {
            // The foreground may have released its slot before the pending Steer was paused.
            ClearTurnApproval();

            // No new foreground drain can start now. Include notifications that were already
            // waiting when shutdown began in the final save, just like jobs stopped above.
            AppendBackgroundJobNotifications(PendingInputs.TakeAllWakeNotifications(), contextLimit: 0);
        }).ConfigureAwait(false);
    }

    internal void BeginDeletion()
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_foregroundOperations.Count > 0 || BackgroundJobs.HasActiveJobs)
        {
            throw new InvalidOperationException("A running conversation cannot be permanently deleted.");
        }

        ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
        _isStopping = true;
    }

    internal void ResumeAfterStop()
    {
        using var scope = _lifetimeLock.EnterScope();
        ObjectDisposedException.ThrowIf(_disposeTask is not null, this);
        _lifetimeCancellation.Dispose();
        _lifetimeCancellation = new CancellationTokenSource();
        _isStopping = false;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        using var scope = _lifetimeLock.EnterScope();
        _disposeTask ??= DisposeCoreAsync();
        return new ValueTask(_disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await DispatchAsync(() =>
        {
            foreach (var child in _children.Values)
            {
                child.Data.Dispose();
                child.ReleaseResources();
            }

            _children.Clear();
            BackgroundJobs.Dispose();
            SharedUserInterfaceBroker.Dispose();
            Data.Dispose();
            ReleaseResources();
            _lifetimeCancellation.Dispose();
        }).ConfigureAwait(false);
        _execution.Complete();
        await _execution.Completion.ConfigureAwait(false);
    }

    private enum OperationKind
    {
        Foreground,
        BackgroundTool,
        Auxiliary,
        TurnCompletion
    }

    private sealed class Operation(OperationKind kind, CancellationToken lifetimeToken, CancellationToken parentToken)
    {
        public OperationKind Kind { get; } = kind;

        public bool OwnsBranch => Kind is OperationKind.Foreground or OperationKind.BackgroundTool;

        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, parentToken);

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? CancellationCompletion { get; private set; }

        // Keep the foreground slot until the final write without accepting new
        // cancellation callbacks after the operation has started its cleanup.
        public Task CloseCancellation() => CancellationCompletion ??= Task.CompletedTask;

        public void RequestCancellation()
        {
            CancellationCompletion ??= Cancellation.CancelAsync();
        }
    }
}
