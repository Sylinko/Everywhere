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

    private readonly Lock _lifetimeLock = new();
    private readonly Dictionary<ChatContext, Operation> _foregroundOperations = new();
    private readonly HashSet<Operation> _operations = [];
    private readonly Dictionary<ChatData, NestedChatContext> _children = new(ReferenceEqualityComparer.Instance);

    private CancellationTokenSource _lifetimeCancellation = new();
    private Operation? _turnCompletion;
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
        Func<T> initialize,
        Func<T, CancellationToken, Task> action,
        bool requiresBranchChange,
        [NotNullWhen(true)] out Task<T>? initialized,
        out Task task)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (AdmitForeground(context, requiresBranchChange, CancellationToken.None) is not { } operation)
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
                // As with ordinary foreground work, cancellation must enter the action's cleanup.
                await Task.Run(() => action(value, token), CancellationToken.None).ConfigureAwait(false);
            }).Detach();
        initialized = initialization;
        task = operation.Completion.Task;
        return true;
    }

    // The caller holds _lifetimeLock through admission and operation scheduling.
    private Operation? AdmitForeground(ChatContext context, bool requiresBranchChange, CancellationToken cancellationToken)
    {
        if (_isStopping || Data.Metadata.IsArchived || _disposeTask is not null || Data.IsDisposed || context.Data.IsDisposed ||
            _foregroundOperations.ContainsKey(context) || (requiresBranchChange && HasBranchWork))
        {
            return null;
        }

        if (context == this)
        {
            _turnCompletion?.RequestCancellation();
        }

        var operation = new Operation(OperationKind.Foreground, _lifetimeCancellation.Token, cancellationToken);
        _foregroundOperations.Add(context, operation);
        TrackOperation(operation);
        return operation;
    }

    internal Task StartBackgroundOperation(
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken,
        bool isBackgroundTool = false)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_isStopping || _disposeTask is not null)
        {
            return Task.FromCanceled(new CancellationToken(true));
        }

        var kind = isBackgroundTool ? OperationKind.BackgroundTool : OperationKind.Auxiliary;
        return StartBackgroundOperation(new Operation(kind, _lifetimeCancellation.Token, cancellationToken), action);
    }

    // Register before foreground cleanup so shutdown owns the session lease, but only
    // run callbacks after that exact foreground operation has finished draining work.
    internal Task RunTurnCompletionAsync(GenerationContext generation, Func<CancellationToken, Task> action)
    {
        using var scope = _lifetimeLock.EnterScope();
        if (_isStopping || _disposeTask is not null || !_foregroundOperations.TryGetValue(this, out var foreground) ||
            foreground.Cancellation.IsCancellationRequested || !generation.TryRetainBackgroundHold())
        {
            return Task.CompletedTask;
        }

        _turnCompletion?.RequestCancellation();
        var operation = new Operation(OperationKind.TurnCompletion, _lifetimeCancellation.Token, foreground.Cancellation.Token);
        _turnCompletion = operation;
        Data.BranchChanged += CancelOnBranchChange;
        return StartBackgroundOperation(operation, RunAsync);

        void CancelOnBranchChange(object? sender, EventArgs args)
        {
            using var gate = _lifetimeLock.EnterScope();
            if (_turnCompletion == operation)
            {
                operation.RequestCancellation();
            }
        }

        async Task RunAsync(CancellationToken token)
        {
            try
            {
                // The foreground owner reports its own failures.
                await foreground.Completion.Task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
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
                    if (_turnCompletion == operation)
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
                    if (operation.OwnsBranch && !HasBranchWork)
                    {
                        DispatchAsync(NotifyBranchAvailabilityChanged).Detach();
                    }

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
        Task? cancellation;
        using (_lifetimeLock.EnterScope())
        {
            cancellation = operation.CancellationCompletion;
            if (cancellation is null)
            {
                // Completion wins admission against a late Cancel call. Once removed, this
                // operation cannot acquire new cancellation callbacks while being disposed.
                _foregroundOperations.Remove(context);
            }
        }

        try
        {
            if (cancellation is not null)
            {
                await cancellation.ConfigureAwait(false);
            }
        }
        finally
        {
            if (cancellation is not null)
            {
                using var scope = _lifetimeLock.EnterScope();
                _foregroundOperations.Remove(context);
            }

            await DispatchAsync(context.NotifyOperationChanged).ConfigureAwait(false);
            context.NotifyForegroundOperationCompleted();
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
            _turnCompletion?.RequestCancellation();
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

    internal NestedChatContext CreateNested(
        ChatContext parent,
        ChatData data,
        ToolPatternRulesets? rules,
        GenerationApprovalState? approvalState)
    {
        using var scope = _lifetimeLock.EnterScope();
        // Registering an embedded runtime does not admit agent work. Loading and received
        // commits must finish attaching their already-owned data while StopAsync drains work.
        // Foreground/background admission remains closed until ResumeAfterStop.
        ObjectDisposedException.ThrowIf(Data.IsDisposed, this);
        var child = new NestedChatContext(parent, data, rules, approvalState);
        _children.Add(data, child);
        foreach (var node in data.GetAllNodes().Where(node => node.IsMessageLoaded))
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

        public void RequestCancellation()
        {
            CancellationCompletion ??= Cancellation.CancelAsync();
        }
    }
}