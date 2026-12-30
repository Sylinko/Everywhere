using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Collections;
using Everywhere.Harness;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Base class for stable, presentation-only rows. Row identity is ordinary reference identity;
/// source changes update properties on the existing instance rather than replacing the row.
/// </summary>
public abstract class ChatPresentationRow : ObservableObject
{
    private bool _hasBeenPresented;

    /// <summary>
    /// Returns true only for the first realization of this stable row. Virtualization recycling does
    /// not replay insertion animation for a row that has already appeared.
    /// </summary>
    internal bool TryMarkPresented() => !_hasBeenPresented && (_hasBeenPresented = true);

    /// <summary>
    /// A delivered Steer takes over the bubble that was already visible while waiting.
    /// </summary>
    internal void InheritPresentation(ChatPresentationRow previous)
    {
        _hasBeenPresented |= previous._hasBeenPresented;
    }
}

/// <summary>
/// Displays a non-assistant message through captured values and a stable command identity.
/// </summary>
public class ChatMessagePresentationRow(ChatContext context, ChatMessageNode node) : ChatPresentationRow
{
    public ChatMessageNode Node { get; } = node;

    public ChatMessageState? State => _state;

    public ChatBranchSelection Branch { get; } = new(context, node);

    private ChatMessageState? _state;

    /// <summary>
    /// Captures display values and branch choices without replacing the row. Call before first publication.
    /// </summary>
    public void Refresh()
    {
        SetProperty(ref _state, Node.Message.Capture(), nameof(State));
        Branch.Refresh();
    }
}

/// <summary>
/// A submitted user message that has not yet appeared in the published history.
/// Its pending input, rather than a branch node, owns the available actions.
/// </summary>
public sealed partial class PendingSteerPresentationRow(ChatPendingInputItem item) : ChatPresentationRow
{
    public ChatPendingInputItem Item { get; } = item;

    public ChatUserState State { get; } = item.Message.Capture();

    /// <summary>
    /// Stops offering queue actions as soon as the input is claimed, before history is ready.
    /// </summary>
    [ObservableProperty]
    public partial bool IsPending { get; internal set; } = true;
}

/// <summary>
/// Represents the lightweight skeleton shown before a busy assistant emits a span.
/// </summary>
public sealed class PendingAssistantPresentationRow : ChatPresentationRow;

/// <summary>
/// Projects one active detached background job as an inline timeline activity marker.
/// </summary>
public sealed class BackgroundJobWaitingPresentationRow(ChatBackgroundJob job) : ActivityItemPresentationRow
{
    public ChatBackgroundJob Job { get; } = job;

    public string Label => Job.Label;

    public override object Source => Job;

    public override DateTimeOffset CreatedAt => Job.StartedAt;

    public override DateTimeOffset? FinishedAt => _finishedAt;

    public override bool IsRunning => _isRunning;

    public override bool CanCancel => _isRunning && !_isStopRequested;

    /// <summary>
    /// Keeps cancellation acknowledgement visible while the terminal is still shutting down.
    /// </summary>
    public IDynamicLocaleKey HeaderKey => _isStopRequested ? StoppingHeader : RunningHeader;

    private static readonly IDynamicLocaleKey RunningHeader = new DynamicLocaleKey(LocaleKey.ChatPresentationRowPresenter_BackgroundJobRunning);
    private static readonly IDynamicLocaleKey StoppingHeader = new DynamicLocaleKey(LocaleKey.ChatPresentationRowPresenter_BackgroundJobStopping);

    private DateTimeOffset? _finishedAt = job.FinishedAt;
    private bool _isRunning = !job.IsCompleted;
    private bool _isStopRequested = job.IsStopRequested;

    /// <inheritdoc />
    public override void Refresh()
    {
        var wasRunning = _isRunning;
        var wasCanCancel = CanCancel;
        var wasStopRequested = _isStopRequested;
        _finishedAt = Job.FinishedAt;
        _isRunning = !Job.IsCompleted;
        _isStopRequested = Job.IsStopRequested;
        if (wasStopRequested != _isStopRequested)
        {
            OnPropertyChanged(nameof(HeaderKey));
        }

        if (wasRunning != _isRunning)
        {
            OnPropertyChanged(nameof(FinishedAt));
            OnPropertyChanged(nameof(IsRunning));
        }

        if (wasCanCancel != CanCancel)
        {
            NotifyCancelCommandChanged();
        }
    }

    protected override void CancelCore()
    {
        Job.RequestStop();
        Refresh();
    }
}

/// <summary>
/// Owns the completed-turn process expansion state.
/// </summary>
public sealed partial class ProcessSummaryPresentationRow : ChatPresentationRow
{
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }
}

/// <summary>
/// Base for stable activity rows. Templates consume captured values; the source supplies identity
/// and commands only. Expansion is presentation-only and belongs to the stable row.
/// </summary>
public abstract partial class ActivityItemPresentationRow : ChatPresentationRow
{
    public abstract object Source { get; }

    public abstract DateTimeOffset CreatedAt { get; }

    public abstract DateTimeOffset? FinishedAt { get; }

    public abstract bool IsRunning { get; }

    /// <summary>Gets whether the activity is blocked on explicit user interaction.</summary>
    public virtual bool IsWaitingForUserInput => false;

    /// <summary>Gets whether this activity currently exposes an inline stop action.</summary>
    public virtual bool CanCancel => false;

    /// <summary>Gets the inline cancellation command when <see cref="CanCancel"/> is <see langword="true"/>.</summary>
    public ICommand? CancelCommand => CanCancel ? _cancelCommand ??= new RelayCommand(CancelCore) : null;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    private RelayCommand? _cancelCommand;

    /// <summary>
    /// Captures current activity values without changing identity or user expansion state.
    /// </summary>
    public abstract void Refresh();

    protected virtual void CancelCore()
    {
    }

    protected void NotifyCancelCommandChanged()
    {
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CancelCommand));
    }
}

/// <summary>Projects one reasoning span as a compact, independently expandable activity.</summary>
/// <remarks>
/// A missing span completion time does not prove that work is still running after restart.
/// The owning assistant supplies runtime liveness; the Group independently tracks waits
/// between model calls. Both values are captured in the same render pass.
/// </remarks>
public sealed class ReasoningActivityItemPresentationRow : ActivityItemPresentationRow, IDisposable
{
    public AssistantChatMessage Assistant { get; }

    public AssistantChatMessageReasoningSpan ReasoningSpan { get; }

    public IDynamicLocaleKey HeaderKey { get; }

    public override object Source => ReasoningSpan;

    public ChatReasoningState State => _state;

    /// <summary>
    /// Reads full detail only when a realized expanded view requests it.
    /// </summary>
    public string Text => ReasoningSpan.ReasoningMarkdownBuilder.ToString();

    public override DateTimeOffset CreatedAt => State.CreatedAt;

    public override DateTimeOffset? FinishedAt => State.FinishedAt;

    public override bool IsRunning => State.IsRunning;

    /// <summary>
    /// Requests chronological reconciliation only when empty/nonempty presence changes.
    /// Empty spans remain observed even though they have no visible activity row.
    /// </summary>
    public event EventHandler? PresenceChanged;

    private readonly ChatTextSubscription _subscription;
    private ChatReasoningState _state;
    private bool _hasOutputContent;
    private long _textVersion;

    /// <summary>
    /// Retains the source connection for the materialized turn, independently of detail expansion.
    /// </summary>
    public ReasoningActivityItemPresentationRow(
        AssistantChatMessage assistant,
        AssistantChatMessageReasoningSpan reasoning,
        IDynamicLocaleKey headerKey)
    {
        Assistant = assistant;
        ReasoningSpan = reasoning;
        HeaderKey = headerKey;
        _subscription = new ChatTextSubscription(reasoning.ReasoningMarkdownBuilder, RefreshContent);
        _state = ChatReasoningState.Capture(assistant, reasoning);
        _hasOutputContent = reasoning.HasOutputContent;
        _textVersion = reasoning.ReasoningMarkdownBuilder.Version;
    }

    /// <summary>
    /// Compares preview and lifecycle values without materializing the complete text.
    /// </summary>
    public override void Refresh()
    {
        var wasRunning = IsRunning;
        SetProperty(ref _state, ChatReasoningState.Capture(Assistant, ReasoningSpan), nameof(State));
        if (wasRunning != IsRunning)
        {
            OnPropertyChanged(nameof(IsRunning));
        }
        var version = ReasoningSpan.ReasoningMarkdownBuilder.Version;
        if (_textVersion != version)
        {
            _textVersion = version;
            if (IsExpanded)
            {
                OnPropertyChanged(nameof(Text));
            }
        }
    }

    private void RefreshContent()
    {
        var hasOutputContent = ReasoningSpan.HasOutputContent;
        Refresh();
        if (_hasOutputContent != hasOutputContent)
        {
            _hasOutputContent = hasOutputContent;
            PresenceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _subscription.Dispose();
}

/// <summary>Projects one function-call message while retaining its original display blocks.</summary>
public sealed class FunctionCallActivityItemPresentationRow(
    FunctionCallChatMessage functionCall,
    IDynamicLocaleKey fallbackHeader
) : ActivityItemPresentationRow
{
    public FunctionCallChatMessage FunctionCall { get; } = functionCall;

    public IReadOnlyList<ChatPluginDisplayBlock> DisplayBlocks => State.DisplayBlocks;

    public IDynamicLocaleKey FallbackHeaderKey { get; } = fallbackHeader;

    public override object Source => FunctionCall;

    public ChatFunctionState State => _state;

    public override DateTimeOffset CreatedAt => State.CreatedAt;

    public override DateTimeOffset? FinishedAt => State.FinishedAt;

    public override bool IsRunning => State.IsRunning;

    public override bool IsWaitingForUserInput => State.IsWaitingForUserInput;

    public override bool CanCancel => State.CanCancel;

    private ChatFunctionState _state = functionCall.Capture();

    /// <summary>
    /// Replaces captured function values without replacing this row or its expansion state.
    /// </summary>
    public override void Refresh()
    {
        var wasRunning = IsRunning;
        var wasCanCancel = CanCancel;
        SetProperty(ref _state, FunctionCall.Capture(), nameof(State));
        if (wasRunning != IsRunning)
        {
            OnPropertyChanged(nameof(IsRunning));
        }

        if (wasCanCancel != CanCancel)
        {
            NotifyCancelCommandChanged();
        }
    }

    protected override void CancelCore() => FunctionCall.TryCancel();
}

/// <summary>
/// Captures a turn-owned runtime activity while keeping expansion and visual identity in the view.
/// </summary>
public sealed class BusyActivityItemPresentationRow(ChatBusyActivity activity) : ActivityItemPresentationRow
{
    /// <summary>
    /// Gets the model operation represented by this row.
    /// </summary>
    public ChatBusyActivity Activity { get; } = activity;

    public TablerIconKind Icon => _state.Icon;

    public IDynamicLocaleKey HeaderKey => _state.HeaderKey;

    public IDynamicLocaleKey? SecondaryHeaderKey => _state.SecondaryHeaderKey;

    public override object Source => Activity;

    public override DateTimeOffset CreatedAt => Activity.CreatedAt;

    public override DateTimeOffset? FinishedAt => _state.FinishedAt;

    public override bool IsRunning => FinishedAt is null;

    public override bool CanCancel => _state.CanCancel;

    internal ChatMessageNode? Owner => Activity.Owner;

    internal AssistantChatMessageSpan? AnchorSpan => Activity.AnchorSpan;

    private ChatBusyActivityState _state = activity.State;

    /// <inheritdoc />
    public override void Refresh()
    {
        var state = Activity.State;
        if (state == _state)
        {
            return;
        }

        var wasCanCancel = CanCancel;
        _state = state;
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(HeaderKey));
        OnPropertyChanged(nameof(SecondaryHeaderKey));
        OnPropertyChanged(nameof(FinishedAt));
        OnPropertyChanged(nameof(IsRunning));
        if (wasCanCancel != CanCancel)
        {
            NotifyCancelCommandChanged();
        }
    }

    protected override void CancelCore() => Activity.TryCancel();
}

/// <summary>
/// Projects a completed or failed background job notification as a timeline activity item.
/// </summary>
public sealed class BackgroundJobActivityItemPresentationRow(
    BackgroundJobNotificationChatMessage notification
) : ActivityItemPresentationRow
{
    public BackgroundJobNotificationChatMessage Notification { get; } = notification;

    public ChatBackgroundJobNotificationState State => _state;

    public override object Source => Notification;

    public override DateTimeOffset CreatedAt => Notification.CreatedAt;

    public override DateTimeOffset? FinishedAt => Notification.CreatedAt;

    public override bool IsRunning => false;

    private ChatBackgroundJobNotificationState _state = notification.Capture();

    /// <inheritdoc />
    public override void Refresh()
    {
        SetProperty(ref _state, Notification.Capture(), nameof(State));
    }
}

/// <summary>
/// Represents one contiguous process segment. Its items remain stable while the header tracks the
/// latest item, allowing the running title to change without replacing the group row.
///
/// <para>
/// The item list is deliberately owned by the group instead of being flattened into the outer chat
/// list. The outer <c>VariableHeightVirtualizingStackPanel</c> therefore measures one Group row,
/// while this row owns a bounded, explicitly expanded timeline. Updating the list uses reference
/// identity so existing activity presenters remain stable during streaming and branch updates.
/// </para>
/// </summary>
public sealed class ActivityGroupPresentationRow : ChatPresentationRow
{
    /// <summary>
    /// Gets the live, read-only activity list consumed by the Group timeline. The projection edits
    /// the private <see cref="BindableList{T}"/> in place; consumers never receive a mutable source.
    /// </summary>
    public IReadOnlyBindableList<ActivityItemPresentationRow> Items => _items;

    public ActivityItemPresentationRow LatestItem => Items[^1];

    public DateTimeOffset CreatedAt => _header.CreatedAt;

    /// <summary>
    /// Gets the effective end of this process segment. A trailing Group can remain active after its
    /// latest item has completed while the assistant waits for the model's continuation. Capturing
    /// the end of that presentation interval prevents the elapsed time from jumping backwards to
    /// the earlier tool completion time when the continuation finally arrives.
    /// </summary>
    public DateTimeOffset? FinishedAt => _header.FinishedAt;

    /// <summary>
    /// Gets whether this is the current active process segment. Item state remains authoritative
    /// for every activity in the segment, including parallel calls that are not the latest item;
    /// the captured continuation flag only keeps the outer Group active during the real gap
    /// between a completed tool and the model's next output.
    /// </summary>
    public bool IsRunning => _header.IsRunning;

    /// <summary>
    /// Gets whether at least one active child activity is blocked on explicit user interaction.
    /// Continuation waits do not qualify: they keep the Group alive while the model responds, but
    /// do not ask the user to take action.
    /// </summary>
    public bool IsWaitingForUserInput => _header.IsWaitingForUserInput;

    /// <summary>
    /// Gets or sets whether the timeline is currently visible. This is presentation-only state and
    /// does not affect the outer projection because the timeline lives inside this row.
    /// </summary>
    public bool IsExpanded
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (!_isApplyingAutoExpansion) _hasUserToggledExpansion = true;
            if (!value) ResetItemExpansion();
        }
    }

    private readonly BindableList<ActivityItemPresentationRow> _items = [];

    private bool _hasReceivedItems;
    private HeaderState _header;
    private bool _hasUserToggledExpansion;
    private bool _isApplyingAutoExpansion;
    private DateTimeOffset? _presentationFinishedAt;

    /// <summary>
    /// Reconciles the current timeline items and its turn-local continuation state by reference,
    /// then reports whether an already-running Group just completed. Both inputs are applied before
    /// transition detection so completion of the latest item cannot briefly complete the Group
    /// while the same assistant invocation is still waiting for more model output.
    ///
    /// <para>
    /// The first snapshot is initialized directly: historical completed Groups start collapsed,
    /// while newly observed active Groups start expanded without a close animation.
    /// </para>
    /// </summary>
    /// <param name="items">The stable activity rows belonging to this contiguous segment.</param>
    /// <param name="isAwaitingContinuation">
    /// Whether this is the trailing process segment of an assistant invocation that is still busy.
    /// This affects only the Group; it never changes the truthful running state of an activity item.
    /// </param>
    public bool UpdateItems(IReadOnlyList<ActivityItemPresentationRow> items, bool isAwaitingContinuation)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0) throw new ArgumentException("An activity group cannot be empty.", nameof(items));

        // Child snapshots have already refreshed. Retain the previous group state so completion
        // is detected before applying the new membership and continuation state together.
        var wasRunning = _hasReceivedItems && IsRunning;

        ReconcileItems(items);
        var isRunning = isAwaitingContinuation || items.Any(item => item.IsRunning);
        // Expansion defaults are applied once. Subsequent progress, membership changes and
        // completion must not overwrite a user's explicit toggle on this stable group.
        if (!_hasReceivedItems)
        {
            SetAutoExpanded(isRunning);
        }

        if (isRunning)
        {
            _presentationFinishedAt = null;
        }
        else if (wasRunning)
        {
            // The segment includes a genuine wait for the next model response even though no child
            // item owns that interval. Preserve its visual endpoint entirely in the presentation
            // row; persisted activity timestamps remain unchanged.
            _presentationFinishedAt = DateTimeOffset.UtcNow;
        }

        _hasReceivedItems = true;
        RefreshHeader(isRunning);
        return wasRunning && !isRunning;
    }

    internal void CompleteAutoCollapse()
    {
        if (!IsRunning && !_hasUserToggledExpansion)
        {
            SetAutoExpanded(false);
        }
    }

    private void SetAutoExpanded(bool value)
    {
        _isApplyingAutoExpansion = true;
        try
        {
            IsExpanded = value;
        }
        finally
        {
            _isApplyingAutoExpansion = false;
        }
    }

    private void RefreshHeader(bool isRunning)
    {
        var createdAt = Items[0].CreatedAt;
        var finishedAt = _presentationFinishedAt;
        var isWaitingForUserInput = false;
        foreach (var item in Items)
        {
            if (item.CreatedAt < createdAt)
            {
                createdAt = item.CreatedAt;
            }
            if (item.FinishedAt is { } time && (finishedAt is null || time > finishedAt))
            {
                finishedAt = time;
            }
            isWaitingForUserInput |= item.IsWaitingForUserInput;
        }

        var previous = _header;
        _header = new HeaderState(LatestItem, createdAt, isRunning ? null : finishedAt, isRunning, isRunning && isWaitingForUserInput);
        // Items publishes its own membership diff. Only changed header values notify bindings;
        // unrelated lifecycle passes must not restart every historical group's visual work.
        if (!ReferenceEquals(previous.LatestItem, _header.LatestItem))
        {
            OnPropertyChanged(nameof(LatestItem));
        }
        if (previous.CreatedAt != _header.CreatedAt)
        {
            OnPropertyChanged(nameof(CreatedAt));
        }
        if (previous.FinishedAt != _header.FinishedAt)
        {
            OnPropertyChanged(nameof(FinishedAt));
        }
        if (previous.IsRunning != _header.IsRunning)
        {
            OnPropertyChanged(nameof(IsRunning));
        }
        if (previous.IsWaitingForUserInput != _header.IsWaitingForUserInput)
        {
            OnPropertyChanged(nameof(IsWaitingForUserInput));
        }
    }

    private void ResetItemExpansion()
    {
        // The detail VisualTree is destroyed by ConditionalContentControl when this Group closes.
        // Resetting the child flags keeps the next opening lightweight and avoids resurrecting a
        // large reasoning/terminal view merely because the parent card was reopened.
        foreach (var item in _items)
            item.IsExpanded = false;
    }

    private void ReconcileItems(IReadOnlyList<ActivityItemPresentationRow> desired)
    {
        var prefix = 0;
        while (prefix < _items.Count && prefix < desired.Count && ReferenceEquals(_items[prefix], desired[prefix]))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < _items.Count - prefix && suffix < desired.Count - prefix &&
               ReferenceEquals(_items[_items.Count - 1 - suffix], desired[desired.Count - 1 - suffix]))
        {
            suffix++;
        }

        // Remove from the end of the changed range so indices stay valid and each notification is
        // local to the Group timeline. The common prefix/suffix keeps unaffected item controls and
        // their animations alive.
        for (var i = _items.Count - prefix - suffix - 1; i >= 0; i--)
        {
            _items.RemoveAt(prefix + i);
        }

        var insertCount = desired.Count - prefix - suffix;
        for (var i = 0; i < insertCount; i++)
        {
            _items.Insert(prefix + i, desired[prefix + i]);
        }
    }

    private readonly record struct HeaderState(
        ActivityItemPresentationRow? LatestItem,
        DateTimeOffset CreatedAt,
        DateTimeOffset? FinishedAt,
        bool IsRunning,
        bool IsWaitingForUserInput);

}

/// <summary>Displays a formal text or image span in its original chronological position.</summary>
public abstract partial class AssistantOutputPresentationRow(ChatMessageNode assistantNode) : ChatPresentationRow
{
    public ChatMessageNode AssistantNode { get; } = assistantNode;

    [ObservableProperty] public partial bool IsFinal { get; set; }
}

/// <summary>
/// Owns the parsed document for one stable text span across control recycling.
/// </summary>
public sealed class AssistantTextOutputPresentationRow(
    ChatMessageNode assistantNode,
    AssistantChatMessageTextSpan span
) : AssistantOutputPresentationRow(assistantNode), IDisposable
{
    public AssistantChatMessageTextSpan TextSpan { get; } = span;

    /// <summary>
    /// Gets the view-owned Markdown cache. Templates bind the document, never the mutable buffer.
    /// </summary>
    public ChatMarkdownPresentation Markdown { get; } = new(span.ContentMarkdownBuilder);

    /// <inheritdoc />
    public void Dispose() => Markdown.Dispose();
}

public sealed class AssistantImageOutputPresentationRow(
    ChatMessageNode assistantNode,
    AssistantChatMessageImageSpan span
) : AssistantOutputPresentationRow(assistantNode)
{
    public AssistantChatMessageImageSpan ImageSpan { get; } = span;

    public FileAttachment? ImageOutput => _imageOutput;

    private FileAttachment? _imageOutput = span.ImageOutput;

    internal void Refresh() => SetProperty(ref _imageOutput, ImageSpan.ImageOutput, nameof(ImageOutput));
}

/// <summary>Displays an assistant error and the current continuation affordance.</summary>
public sealed partial class AssistantErrorPresentationRow(ChatMessageNode assistantNode) : ChatPresentationRow
{
    public ChatMessageNode AssistantNode { get; } = assistantNode;

    [ObservableProperty]
    public partial bool IsContinuationTarget { get; internal set; }

    public ChatAssistantState State => _state;

    private ChatAssistantState _state = ((AssistantChatMessage)assistantNode.Message).Capture();

    internal void Refresh()
    {
        SetProperty(ref _state, ((AssistantChatMessage)AssistantNode.Message).Capture(), nameof(State));
    }
}

/// <summary>Projects a persisted stopped outcome independently of runtime diagnostics.</summary>
public sealed partial class AssistantCanceledPresentationRow(ChatMessageNode assistantNode) : ChatPresentationRow
{
    public ChatMessageNode AssistantNode { get; } = assistantNode;

    [ObservableProperty]
    public partial bool IsContinuationTarget { get; internal set; }
}

/// <summary>Provides an explicit result for a successful turn without formal output.</summary>
public sealed class NoResponsePresentationRow : ChatPresentationRow;

/// <summary>
/// Hosts statistics and the existing retry/copy operation surface for the latest invocation.
/// </summary>
public sealed class TurnFooterPresentationRow : ChatPresentationRow
{
    public ChatMessageNode AssistantNode => _assistantNode;

    public AssistantChatMessage AssistantMessage => (AssistantChatMessage)_assistantNode.Message;

    public ChatAssistantState State => _state;

    public ChatBranchSelection Branch { get; }

    private ChatMessageNode _assistantNode;
    private ChatAssistantState _state;

    internal void Refresh()
    {
        Refresh(_assistantNode, [], hasActiveBackgroundJobs: false);
    }

    internal void Refresh(ChatMessageNode assistantNode, IReadOnlyList<AssistantChatMessage> turnAssistants, bool hasActiveBackgroundJobs)
    {
        if (SetProperty(ref _assistantNode, assistantNode, nameof(AssistantNode)))
        {
            OnPropertyChanged(nameof(AssistantMessage));
        }

        SetProperty(ref _state, AggregateState(turnAssistants, hasActiveBackgroundJobs), nameof(State));
        Branch.Refresh();
    }

    private ChatAssistantState AggregateState(IReadOnlyList<AssistantChatMessage> turnAssistants, bool hasActiveBackgroundJobs)
    {
        var final = AssistantMessage;
        if (turnAssistants.Count <= 1)
        {
            var single = final.Capture();
            if (!hasActiveBackgroundJobs) return single;
            return single with { IsBusy = true, FinishedAt = default };
        }

        var aggregatedUsage = new ChatUsageDetails();
        var createdAt = turnAssistants[0].CreatedAt;
        var finishedAt = turnAssistants[0].FinishedAt;
        var isBusy = hasActiveBackgroundJobs;
        foreach (var assistant in turnAssistants)
        {
            aggregatedUsage.Accumulate(assistant.UsageDetails);
            if (assistant.CreatedAt < createdAt) createdAt = assistant.CreatedAt;
            if (assistant.FinishedAt > finishedAt) finishedAt = assistant.FinishedAt;
            if (assistant.IsBusy) isBusy = true;
        }

        return new ChatAssistantState(
            isBusy,
            createdAt,
            isBusy ? default : finishedAt,
            final.ErrorMessageKey,
            final.Error,
            new ChatUsageState(
                aggregatedUsage.InputTokenCount,
                aggregatedUsage.OutputTokenCount,
                aggregatedUsage.TotalTokenCount,
                aggregatedUsage.TokensPerSecond,
                aggregatedUsage.CachedInputHitRate));
    }

    public TurnFooterPresentationRow(ChatContext context, ChatMessageNode assistantNode, ChatMessageNode? branchNode = null)
    {
        Debug.Assert(assistantNode.Message is AssistantChatMessage, "TurnFooterPresentationRow must be constructed with an assistant message node.");
        _assistantNode = assistantNode;
        Branch = new ChatBranchSelection(context, branchNode ?? assistantNode);
        _state = AssistantMessage.Capture();
    }
}
