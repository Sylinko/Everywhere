using System.Diagnostics.CodeAnalysis;
using System.Reactive.Disposables.Fluent;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.AI;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Harness;
using Everywhere.Prompting.Documents;

namespace Everywhere.Chat;

/// <summary>
/// Represents one user-submitted message waiting to be steered into an active turn or drained as a follow-up turn.
/// </summary>
public sealed partial class ChatPendingInputItem : ObservableObject
{
    /// <summary>
    /// Gets the stable identifier of this queued item.
    /// </summary>
    public Guid Id { get; }

    /// <summary>
    /// Gets the queued user message payload.
    /// </summary>
    public UserChatMessage Message { get; }

    /// <summary>
    /// Gets or sets whether this item steals the next turn join point (<see cref="ChatInputDeliveryMode.Steer"/>)
    /// or waits for the current turn to complete (<see cref="ChatInputDeliveryMode.Queue"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSteer))]
    [NotifyPropertyChangedFor(nameof(IsQueue))]
    public partial ChatInputDeliveryMode DeliveryMode { get; internal set; }

    /// <summary>
    /// Gets whether this input was pending at Stop or restored in a paused session.
    /// Inputs submitted later do not inherit the pause.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPaused { get; internal set; }

    // A taken Steer is about to be appended to history. The UI can transfer its row
    // instead of treating the removal as a withdrawal or deletion.
    internal bool WasTakenForSteer { get; set; }

    /// <summary>
    /// Gets the assistant selected when the user submitted this item.
    /// </summary>
    public CustomAssistant? CustomAssistant { get; }

    /// <summary>
    /// Gets the UTC timestamp when this item was enqueued.
    /// </summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>
    /// Gets a compact single-line preview suitable for displaying in the pending input tray.
    /// </summary>
    public string PreviewText { get; }

    /// <summary>
    /// Gets the number of attachments carried by <see cref="Message"/>.
    /// </summary>
    public int AttachmentCount => Message.Attachments.Count;

    /// <summary>
    /// Gets whether <see cref="Message"/> carries any attachments.
    /// </summary>
    public bool HasAttachments => Message.Attachments.Count > 0;

    /// <summary>
    /// Gets whether this item carries a user strategy prompt.
    /// </summary>
    public bool HasStrategy => Message is UserStrategyChatMessage;

    /// <summary>
    /// Gets the selected strategy display name when <see cref="HasStrategy"/> is <see langword="true"/>.
    /// </summary>
    public string? StrategyName => (Message as UserStrategyChatMessage)?.Strategy.NameKey.ToString();

    /// <summary>
    /// Gets whether this item is configured to steer the active generation.
    /// </summary>
    public bool IsSteer => DeliveryMode == ChatInputDeliveryMode.Steer;

    /// <summary>
    /// Gets whether this item is queued to run after the active turn finishes.
    /// </summary>
    public bool IsQueue => DeliveryMode == ChatInputDeliveryMode.Queue;

    /// <summary>
    /// Initializes a new pending input item.
    /// </summary>
    public ChatPendingInputItem(
        UserChatMessage message,
        ChatInputDeliveryMode deliveryMode,
        CustomAssistant? customAssistant)
        : this(Guid.NewGuid(), message, deliveryMode, customAssistant, DateTimeOffset.UtcNow)
    {
    }

    internal ChatPendingInputItem(
        Guid id,
        UserChatMessage message,
        ChatInputDeliveryMode deliveryMode,
        CustomAssistant? customAssistant,
        DateTimeOffset createdAt)
    {
        if (deliveryMode is not (ChatInputDeliveryMode.Queue or ChatInputDeliveryMode.Steer))
        {
            throw new ArgumentOutOfRangeException(nameof(deliveryMode), deliveryMode, "Pending inputs must use Queue or Steer delivery.");
        }

        Id = id;
        Message = message;
        DeliveryMode = deliveryMode;
        CustomAssistant = customAssistant;
        CreatedAt = createdAt;
        PreviewText = BuildPreviewText(message);
    }

    private static string BuildPreviewText(UserChatMessage message)
    {
        var raw = message.Content;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return message is UserStrategyChatMessage strategy ? strategy.Strategy.NameKey.ToString() ?? string.Empty : string.Empty;
        }

        var normalized = string.Join(" ", raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= 120 ? normalized : string.Concat(normalized.AsSpan(0, 117), "...");
    }
}

/// <summary>
/// Represents a completed background job waiting to enter the conversation.
/// </summary>
public sealed record ChatBackgroundJobNotification(
    string JobId,
    string ToolName,
    string Label,
    bool IsSuccess,
    string? Output,
    string? ErrorMessage,
    DateTimeOffset CreatedAt
)
{
    // Keep the job's original epoch across repeated stops, including archive/shutdown.
    internal long? StoppedEpoch { get; init; }

    internal bool ShouldWakeModel => StoppedEpoch is null;

    internal ToolResultRecord? ResultRecord { get; init; }

    internal Func<int, PromptNode>? RenderPage { get; init; }
}

/// <summary>
/// Thread-safe FIFO buffer for queued/steered user messages and background job results
/// scoped to a single <see cref="ChatContext"/>.
/// </summary>
public sealed class ChatPendingInputQueue : ObservableObject, IDisposable
{
    /// <summary>
    /// Gets the conversation identifier owning this pending input queue.
    /// </summary>
    public Guid ChatId { get; }

    /// <summary>
    /// Gets all pending user items in submission order, observed on the UI thread.
    /// </summary>
    public IReadOnlyBindableList<ChatPendingInputItem> WaitingItems { get; }

    /// <summary>
    /// Gets the UI-thread projection of follow-up turns displayed in the queue tray.
    /// </summary>
    public IReadOnlyBindableList<ChatPendingInputItem> QueuedItems { get; }

    /// <summary>
    /// Gets whether earlier inputs are paused. New steers can still interrupt a later turn.
    /// </summary>
    public bool IsDrainPaused
    {
        get
        {
            using var scope = _sync.EnterScope();
            return HasPausedItems;
        }
    }

    /// <summary>
    /// Gets the current number of pending user items.
    /// </summary>
    public int WaitingCount
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _userItems.Count;
        }
    }

    /// <summary>
    /// Gets whether a steer can interrupt foreground work at the next join point.
    /// Paused items stay editable but cannot skip or detach tools.
    /// </summary>
    public bool HasReadySteers
    {
        get
        {
            using var scope = _sync.EnterScope();
            return FirstReadySteerIndex >= 0;
        }
    }

    // Stop and restore pause an existing prefix. New steers skip it, but ordinary queued
    // turns remain FIFO until the prefix is resumed or removed.
    private bool HasPausedItems => _userItems.Count > 0 && _userItems[0].IsPaused;

    private int FirstReadySteerIndex => _userItems.FindIndex(static item => !item.IsPaused && item.IsSteer);

    private bool CanDrainQueue => _userItems.Count > 0 && !_userItems[0].IsPaused;

    /// <summary>
    /// Gets whether any job results still need to be recorded, even if Stop suppressed their wake.
    /// </summary>
    public bool HasPendingWakes
    {
        get
        {
            using var scope = _sync.EnterScope();
            return _wakeNotifications.Count > 0;
        }
    }

    // A job keeps the generation of the queue it was admitted to, including while
    // it is handing off and not yet visible to StopContextJobs.
    internal long HardCancelEpoch => Volatile.Read(ref _hardCancelEpoch);

    // Only the foreground publishes Steers and appends notifications. A result from
    // an older epoch is still history, but it cannot interrupt the newer request.
    internal long LastSteerEpoch { get; private set; }

    /// <summary>
    /// Gets whether there is any eligible turn-level work waiting when an active turn ends.
    /// </summary>
    public bool HasPendingTurnWork => HasPendingWork(canStartTurn: true);

    internal bool HasPendingWork(bool canStartTurn)
    {
        using var scope = _sync.EnterScope();
        return _wakeNotifications.Count > 0 || FirstReadySteerIndex >= 0 || (canStartTurn && CanDrainQueue);
    }

    /// <summary>
    /// Raised when a newly added or promoted steer is ready for delivery.
    /// </summary>
    public event Action? SteerRequested;

    // Submission is a one-time UI signal, independent of tool handoff. Direct Steers
    // also submit, but draining a previously queued Steer must not navigate again.
    internal event Action? SteerSubmitted;

    // Recheck admission without interrupting a tool when the queue becomes runnable.
    internal event Action? DrainRequested;

    /// <summary>
    /// Raised when user-facing drain state (<see cref="IsDrainPaused"/> or item count) changes.
    /// </summary>
    public event Action? DrainStateChanged;

    /// <summary>
    /// Raised when the persisted pending user items change and should be snapshotted to local storage.
    /// </summary>
    public event EventHandler? PersistedStateChanged;

    private readonly Lock _sync = new();
    private readonly List<ChatPendingInputItem> _userItems = [];
    private List<ChatBackgroundJobNotification> _wakeNotifications = [];
    private readonly SourceList<ChatPendingInputItem> _waitingItemsSource = new();
    private readonly CompositeDisposable _disposables = new(3);

    private bool _isDisposed;
    private long _hardCancelEpoch;

    /// <summary>
    /// Initializes a new pending input queue.
    /// </summary>
    public ChatPendingInputQueue() : this(Guid.Empty)
    {
    }

    /// <summary>
    /// Initializes a new pending input queue scoped to <paramref name="chatId"/>.
    /// </summary>
    public ChatPendingInputQueue(Guid chatId)
    {
        ChatId = chatId;
        WaitingItems = _waitingItemsSource
            .Connect()
            .ObserveOnAvaloniaDispatcher()
            .BindEx(_disposables);
        QueuedItems = _waitingItemsSource
            .Connect()
            .AutoRefresh(static item => item.DeliveryMode)
            .Filter(static item => item.IsQueue)
            .ObserveOnAvaloniaDispatcher()
            .BindEx(_disposables);
        _waitingItemsSource.DisposeWith(_disposables);
    }

    /// <summary>
    /// Adds a pending user input without resuming previously paused messages.
    /// </summary>
    public ChatPendingInputItem Enqueue(
        UserChatMessage message,
        ChatInputDeliveryMode deliveryMode,
        CustomAssistant? customAssistant)
    {
        message.DeliveryMode = deliveryMode;
        var item = new ChatPendingInputItem(message, deliveryMode, customAssistant);
        using (_sync.EnterScope())
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            _userItems.Add(item);
            _waitingItemsSource.Add(item);
        }

        NotifyQueueProperties(pauseChanged: false, countChanged: true);
        DrainStateChanged?.Invoke();
        PersistedStateChanged?.Invoke(this, EventArgs.Empty);
        if (deliveryMode == ChatInputDeliveryMode.Steer)
        {
            NotifySteerSubmitted();
        }

        RequestDeliveryIfReady(item);
        return item;
    }

    /// <summary>
    /// Enqueues a completed background job notification.
    /// </summary>
    public void EnqueueWakeNotification(ChatBackgroundJobNotification notification)
    {
        EnqueueJobResult(notification, HardCancelEpoch);
    }

    // Publish before the caller releases its turn hold. Stop changes whether a result
    // can wake the model, never whether it belongs to the conversation.
    internal void EnqueueJobResult(ChatBackgroundJobNotification notification, long epoch)
    {
        using var scope = _sync.EnterScope();
        if (_isDisposed) return;

        _wakeNotifications.Add(epoch == _hardCancelEpoch ? notification : notification with { StoppedEpoch = epoch });
    }

    /// <summary>
    /// Toggles an existing pending user item between <see cref="ChatInputDeliveryMode.Queue"/>
    /// and <see cref="ChatInputDeliveryMode.Steer"/>.
    /// </summary>
    public bool TryToggleDeliveryMode(Guid id, out ChatInputDeliveryMode newMode)
    {
        return TryChangeDeliveryMode(id, null, out newMode);
    }

    internal bool TrySteer(Guid id) => TryChangeDeliveryMode(id, ChatInputDeliveryMode.Steer, out _);

    internal bool TryQueue(Guid id) => TryChangeDeliveryMode(id, ChatInputDeliveryMode.Queue, out _);

    private bool TryChangeDeliveryMode(Guid id, ChatInputDeliveryMode? requestedMode, out ChatInputDeliveryMode newMode)
    {
        ChatPendingInputItem? target;
        using (_sync.EnterScope())
        {
            target = _userItems.Find(item => item.Id == id);
            // The one-way "Steer now" action must not silently change a paused input.
            // The public toggle still allows editing its mode for a later resume.
            if (target is null || target.DeliveryMode == requestedMode || (requestedMode == ChatInputDeliveryMode.Steer && target.IsPaused))
            {
                newMode = default;
                return false;
            }

            newMode = requestedMode ?? (target.IsSteer ? ChatInputDeliveryMode.Queue : ChatInputDeliveryMode.Steer);
            target.Message.DeliveryMode = newMode;
            target.DeliveryMode = newMode;
        }

        OnPropertyChanged(nameof(HasReadySteers));
        if (newMode == ChatInputDeliveryMode.Steer && !target.IsPaused)
        {
            NotifySteerSubmitted();
            RequestDeliveryIfReady(target);
        }

        PersistedStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal void NotifySteerSubmitted() => SteerSubmitted?.Invoke();

    private void RequestDeliveryIfReady(ChatPendingInputItem item)
    {
        using (_sync.EnterScope())
        {
            if (item.IsPaused || !_userItems.Contains(item)) return;
        }

        if (item.IsSteer)
        {
            SteerRequested?.Invoke();
        }

        DrainRequested?.Invoke();
    }

    /// <summary>
    /// Removes a pending item so the UI can restore it back into the draft composer without disposing its attachments.
    /// </summary>
    public bool TryWithdraw(Guid id, [NotNullWhen(true)] out ChatPendingInputItem? item) =>
        TryRemoveCore(id, out item);

    /// <summary>
    /// Removes a pending item from the queue. Caller owns disposing the returned item's attachments if discarded.
    /// </summary>
    public bool TryRemove(Guid id, [NotNullWhen(true)] out ChatPendingInputItem? item) =>
        TryRemoveCore(id, out item);

    /// <summary>
    /// Selects one unit of work under the queue lock. A finishing job publishes its result
    /// before releasing its turn, so a caller that observes the last release cannot skip it.
    /// </summary>
    internal (
        IReadOnlyList<ChatBackgroundJobNotification> Wakes,
        IReadOnlyList<ChatPendingInputItem> Steers,
        ChatPendingInputItem? Queued) TakeNext(bool canStartTurn)
    {
        var queued = default(ChatPendingInputItem);
        using (_sync.EnterScope())
        {
            if (_wakeNotifications.Count > 0) return (TakeAllWakeNotifications(), [], null);
            var steers = SelectSteers();
            if (steers.Count > 0) return ([], steers, null);
            if (!canStartTurn || !CanDrainQueue) return ([], [], null);

            queued = _userItems[0];
            _userItems.RemoveAt(0);
            _waitingItemsSource.Remove(queued);
        }

        NotifyUserItemsTaken(pauseChanged: false);
        return ([], [], queued);
    }

    /// <summary>
    /// Take results that require another request and select this join point's Steer candidates.
    /// Record-only results stay pending until a Steer is actually accepted or the outer drain runs.
    /// </summary>
    internal (IReadOnlyList<ChatBackgroundJobNotification> Wakes, IReadOnlyList<ChatPendingInputItem> Steers) TakeForInjection()
    {
        using var scope = _sync.EnterScope();
        var wakes = _wakeNotifications.Exists(static result => result.ShouldWakeModel) ? TakeAllWakeNotifications() : [];
        return (wakes, SelectSteers());
    }

    // Snapshot batch membership under the queue lock, not ownership. Preparing one
    // message may await an attachment; Stop must still be able to pause the rest.
    private IReadOnlyList<ChatPendingInputItem> SelectSteers()
    {
        var index = FirstReadySteerIndex;
        if (index < 0) return [];

        return _userItems.AsValueEnumerable().Skip(index).Where(static item => item.IsSteer).ToArray();
    }

    internal bool TryTakeSteer(ChatPendingInputItem item) => TryRemoveCore(item.Id, out _, requireReadySteer: true);

    internal void MarkSteerDelivered() => LastSteerEpoch = HardCancelEpoch;

    private void NotifyUserItemsTaken(bool pauseChanged)
    {
        NotifyQueueProperties(pauseChanged, countChanged: true);
        DrainStateChanged?.Invoke();
        PersistedStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Atomically drains all pending background job completion notifications in FIFO order.
    /// </summary>
    public IReadOnlyList<ChatBackgroundJobNotification> TakeAllWakeNotifications()
    {
        using var scope = _sync.EnterScope();
        if (_wakeNotifications.Count == 0) return [];
        var taken = _wakeNotifications;
        _wakeNotifications = [];
        return taken;
    }

    /// <summary>
    /// Pauses existing inputs and suppresses model requests for both pending and late results.
    /// </summary>
    internal void CancelDrain()
    {
        bool shouldPause;
        using (_sync.EnterScope())
        {
            var stoppedEpoch = Interlocked.Increment(ref _hardCancelEpoch) - 1;
            for (var i = 0; i < _wakeNotifications.Count; i++)
            {
                var wake = _wakeNotifications[i];
                if (wake.ShouldWakeModel)
                {
                    _wakeNotifications[i] = wake with { StoppedEpoch = stoppedEpoch };
                }
            }

            shouldPause = _userItems.Count > 0 && !_userItems[^1].IsPaused;
            // Grow from the front and resume from the back so even synchronous property
            // observers see a contiguous paused prefix.
            foreach (var item in _userItems)
            {
                item.IsPaused = true;
            }
        }

        if (shouldPause)
        {
            NotifyQueueProperties(pauseChanged: true, countChanged: false);
            DrainStateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Resumes automatic draining and returns whether any queued items exist to run.
    /// </summary>
    public bool ResumeDrain()
    {
        bool hasItems;
        bool pauseChanged;
        using (_sync.EnterScope())
        {
            pauseChanged = HasPausedItems;
            for (var i = _userItems.Count - 1; i >= 0; i--)
            {
                _userItems[i].IsPaused = false;
            }
            hasItems = _userItems.Count > 0 || _wakeNotifications.Count > 0;
        }

        if (pauseChanged)
        {
            NotifyQueueProperties(pauseChanged: true, countChanged: false);
            DrainStateChanged?.Invoke();
        }
        return hasItems;
    }

    /// <summary>
    /// Removes all pending user items and returns them to the caller for resource cleanup.
    /// </summary>
    public IReadOnlyList<ChatPendingInputItem> ClearAllUserItems() => ClearUserItems(shouldIncludeSteers: true);

    internal IReadOnlyList<ChatPendingInputItem> ClearQueuedItems() => ClearUserItems(shouldIncludeSteers: false);

    private IReadOnlyList<ChatPendingInputItem> ClearUserItems(bool shouldIncludeSteers)
    {
        List<ChatPendingInputItem> removed;
        bool pauseChanged;
        using (_sync.EnterScope())
        {
            if (_userItems.Count == 0) return [];

            var wasPaused = HasPausedItems;
            if (shouldIncludeSteers)
            {
                removed = [.. _userItems];
                _userItems.Clear();
                _waitingItemsSource.Clear();
            }
            else
            {
                removed = _userItems.FindAll(static item => item.IsQueue);
                if (removed.Count == 0) return [];

                _userItems.RemoveAll(static item => item.IsQueue);
                _waitingItemsSource.RemoveMany(removed);
            }

            pauseChanged = wasPaused && !HasPausedItems;
        }

        NotifyUserItemsTaken(pauseChanged);
        return removed;
    }

    internal ChatPendingInputSnapshot[] CaptureSnapshots()
    {
        using var scope = _sync.EnterScope();
        if (_userItems.Count == 0)
        {
            return [];
        }

        var result = new ChatPendingInputSnapshot[_userItems.Count];
        for (var i = 0; i < _userItems.Count; i++)
        {
            var item = _userItems[i];
            var message = item.Message;
            var content = new ChatInputDraftSnapshot(
                message.Content,
                [.. message.Attachments],
                (message as UserStrategyChatMessage)?.Strategy);
            result[i] = new ChatPendingInputSnapshot(
                item.Id,
                content,
                item.DeliveryMode,
                item.CustomAssistant?.Id,
                item.CreatedAt);
        }

        return result;
    }

    internal IReadOnlyList<FileAttachment> CaptureFileAttachments()
    {
        using var scope = _sync.EnterScope();
        if (_userItems.Count == 0)
        {
            return [];
        }

        return _userItems
            .AsValueEnumerable()
            .SelectMany(static item => item.Message.Attachments)
            .OfType<FileAttachment>()
            .DistinctBy(static file => file.Sha256)
            .ToArray();
    }

    internal void Restore(
        IReadOnlyList<ChatPendingInputSnapshot>? snapshots,
        Func<Guid, CustomAssistant?> resolveAssistant,
        bool pauseDrain)
    {
        if (snapshots is not { Count: > 0 })
        {
            return;
        }

        var restored = new List<ChatPendingInputItem>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            if (snapshot.DeliveryMode is not (ChatInputDeliveryMode.Queue or ChatInputDeliveryMode.Steer))
            {
                continue;
            }

            var attachments = snapshot.Content.Attachments
                .AsValueEnumerable()
                .Where(static attachment =>
                    attachment is not VisualElementAttachment { IsElementValid: false } and not ModAttachment { IsEphemeralInDraft: true })
                .ToArray();
            var text = snapshot.Content.Text ?? string.Empty;
            var message = snapshot.Content.Strategy is { } strategy
                ? new UserStrategyChatMessage(text, attachments, strategy)
                : new UserChatMessage(text, attachments);
            message.DeliveryMode = snapshot.DeliveryMode;

            var assistant = snapshot.CustomAssistantId is { } assistantId ? resolveAssistant(assistantId) : null;
            restored.Add(
                new ChatPendingInputItem(
                    snapshot.Id,
                    message,
                    snapshot.DeliveryMode,
                    assistant,
                    snapshot.CreatedAt) { IsPaused = pauseDrain });
        }

        if (restored.Count == 0)
        {
            return;
        }

        bool pauseChanged;
        using (_sync.EnterScope())
        {
            if (_isDisposed) return;
            pauseChanged = HasPausedItems != pauseDrain;
            _userItems.Clear();
            _userItems.AddRange(restored);
            _waitingItemsSource.Edit(list =>
            {
                list.Clear();
                list.AddRange(restored);
            });
        }

        NotifyQueueProperties(pauseChanged, countChanged: true);
        DrainStateChanged?.Invoke();
    }

    /// <summary>
    /// Releases all pending user items and wake notifications when the owning context shuts down.
    /// </summary>
    public IReadOnlyList<ChatPendingInputItem> ReleaseAll()
    {
        List<ChatPendingInputItem> removed;
        using (_sync.EnterScope())
        {
            removed = [.. _userItems];
            _userItems.Clear();
            _wakeNotifications.Clear();
            _waitingItemsSource.Clear();
        }

        NotifyQueueProperties(pauseChanged: true, countChanged: removed.Count > 0);
        return removed;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        using (_sync.EnterScope())
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _userItems.Clear();
            _wakeNotifications.Clear();
        }

        _disposables.Dispose();
    }

    private bool TryRemoveCore(Guid id, [NotNullWhen(true)] out ChatPendingInputItem? item, bool requireReadySteer = false)
    {
        var pauseChanged = false;
        using (_sync.EnterScope())
        {
            item = null;
            for (var i = 0; i < _userItems.Count; i++)
            {
                if (_userItems[i].Id != id) continue;
                if (requireReadySteer && (_userItems[i].IsPaused || !_userItems[i].IsSteer)) return false;

                item = _userItems[i];
                if (requireReadySteer)
                {
                    MarkSteerDelivered();
                    item.WasTakenForSteer = true;
                }

                _userItems.RemoveAt(i);
                pauseChanged = item.IsPaused && !HasPausedItems;
                _waitingItemsSource.Remove(item);
                break;
            }

            if (item is null) return false;
        }

        NotifyUserItemsTaken(pauseChanged);
        if (pauseChanged && WaitingCount > 0)
        {
            DrainRequested?.Invoke();
        }

        return true;
    }

    private void NotifyQueueProperties(bool pauseChanged, bool countChanged)
    {
        if (pauseChanged) OnPropertyChanged(nameof(IsDrainPaused));
        if (countChanged) OnPropertyChanged(nameof(WaitingCount));
        if (pauseChanged || countChanged) OnPropertyChanged(nameof(HasReadySteers));
    }
}
