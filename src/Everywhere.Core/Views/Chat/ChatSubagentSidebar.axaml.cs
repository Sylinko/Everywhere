using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Everywhere.Chat;
using Everywhere.Utilities;
using Serilog;

namespace Everywhere.Views;

/// <summary>
/// Lists reusable subagents on the displayed branch. Only opening an agent reads
/// its conversation, with the same branch boundary as a follow-up tool call.
/// </summary>
public sealed partial class ChatSubagentSidebar : UserControl
{
    /// <summary>
    /// Defines the <see cref="ChatContext"/> property.
    /// </summary>
    public static readonly StyledProperty<RootChatContext?> ChatContextProperty =
        AvaloniaProperty.Register<ChatSubagentSidebar, RootChatContext?>(nameof(ChatContext));

    /// <summary>
    /// Gets or sets the conversation currently displayed in the parent window.
    /// </summary>
    public RootChatContext? ChatContext
    {
        get => GetValue(ChatContextProperty);
        set => SetValue(ChatContextProperty, value);
    }

    private RootChatContext? _root;
    private NestedChatContext? _selected;
    private CancellationTokenSource? _loading;

    /// <summary>
    /// Creates a sidebar that observes its conversation only while attached.
    /// </summary>
    public ChatSubagentSidebar()
    {
        InitializeComponent();
        Detail.DataContext = null;
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe(ChatContext);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChatContextProperty && VisualRoot is not null)
        {
            Observe(ChatContext);
        }
    }

    private void Observe(RootChatContext? root)
    {
        if (_root == root) return;
        if (_root is not null)
        {
            _root.Data.BranchChanged -= HandleBranchChanged;
            _root.PropertyChanged -= HandleRootChanged;
            _root.SubagentContinued -= HandleSubagentContinued;
            CloseDetail();
            Agents.Items.Clear();
        }

        _root = root;
        if (root is null) return;

        root.Data.BranchChanged += HandleBranchChanged;
        root.PropertyChanged += HandleRootChanged;
        root.SubagentContinued += HandleSubagentContinued;
        RefreshBranch();
    }

    private void HandleRootChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RootChatContext.HasSubagents))
        {
            Dispatcher.UIThread.PostOnDemand(RefreshAgents);
        }
    }

    private void HandleBranchChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.PostOnDemand(RefreshBranch);
    }

    private void RefreshBranch()
    {
        RefreshAgents();
        if (_selected is not null) LoadDetailAsync(_selected).Detach();
    }

    private void RefreshAgents()
    {
        if (_root is not { } root) return;

        var agents = root.Data.Subagents.Values.AsValueEnumerable()
            .Where(data => root.Data.IsSubagentOnCurrentBranch(data) && root.HasNested(data))
            .OrderByDescending(data => data.Metadata.Id)
            .Select(root.GetNested)
            .ToArray();
        if (_selected is not null && !agents.Contains(_selected))
        {
            CloseDetail();
        }

        // Spawn order is stable. Switching branches only adds or removes entries.
        for (var index = Agents.Items.Count - 1; index >= 0; index--)
        {
            if (Agents.Items[index] is NestedChatContext item && !agents.Contains(item))
            {
                Agents.Items.RemoveAt(index);
            }
        }

        for (var index = 0; index < agents.Length; index++)
        {
            if (index >= Agents.Items.Count || Agents.Items[index] != agents[index])
            {
                Agents.Items.Insert(index, agents[index]);
            }
        }

        Empty.IsVisible = agents.Length == 0;
    }

    private void HandleOpen(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: NestedChatContext child })
        {
            OpenSubagent(child);
        }
    }

    internal void OpenSubagent(NestedChatContext child)
    {
        if (child.Root != ChatContext || (_selected == child && !LoadFailed.IsVisible)) return;

        // A second marker can select a different agent without going back to the list.
        // Only continuations of the same agent may reuse the inspected viewport.
        History.Content = null;
        _selected = child;
        Detail.DataContext = child;
        Overview.IsVisible = false;
        Detail.IsVisible = true;

        // Opening the drawer can select a child before the sidebar is attached.
        // In that case the initial branch refresh will load the selection.
        if (_root is not null) LoadDetailAsync(child).Detach();
    }

    private void HandleSubagentContinued(object? sender, NestedChatContext child)
    {
        Dispatcher.UIThread.PostOnDemand(() =>
        {
            if (_selected == child) LoadDetailAsync(child).Detach();
        });
    }

    private async Task LoadDetailAsync(NestedChatContext child)
    {
        DisposeHelper.CancelAndDisposeToDefault(ref _loading);
        _loading = new CancellationTokenSource();
        var token = _loading.Token;
        Loading.IsVisible = History.Content is null;
        LoadFailed.IsVisible = false;
        try
        {
            var parent = child.Root;
            var tail = await parent.ResolveSubagentTailAsync(
                child.Data.Metadata.Id,
                parent.Data.SelectedNodes[^1],
                cancellationToken: token);
            if (token.IsCancellationRequested) return;
            if (tail is null)
            {
                CloseDetail();
                return;
            }

            var turns = child.Data.GetPathTo(tail).AsValueEnumerable()
                .Where(node => node.IsTurnStart)
                .Select(node => node.Turn)
                .OfType<ChatTurn>()
                .ToArray();
            DisposeHelper.DisposeToDefault(ref _loading);
            ShowHistory(child, turns);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested) return;
            Log.Warning(exception, "Failed to load subagent {AgentId}", child.Data.Metadata.Id);
            DisposeHelper.DisposeToDefault(ref _loading);
            ShowLoadFailure();
        }
    }

    private void ShowHistory(NestedChatContext child, IReadOnlyList<ChatTurn> turns)
    {
        Loading.IsVisible = false;
        if (History.Content is ChatMessageItemsControl items)
        {
            // Extend the existing viewport instead of replacing its rows and scroll anchor.
            items.InspectedTurns = turns;
            return;
        }

        History.Content = new ChatMessageItemsControl
        {
            InspectedTurns = turns,
            InspectedWindowFailed = ShowLoadFailure,
            ChatContext = child,
            IsReadonly = true,
            Margin = new Thickness(12, 8, 12, 0)
        };
    }

    private void ShowLoadFailure()
    {
        // The previous window can fail while a newer parent path is still resolving.
        // Drop its rows, but let that request determine the status of the detail pane.
        History.Content = null;
        Loading.IsVisible = _loading is not null;
        LoadFailed.IsVisible = _loading is null;
    }

    private void HandleBack(object? sender, RoutedEventArgs e) => CloseDetail();

    private void CloseDetail()
    {
        DisposeHelper.CancelAndDisposeToDefault(ref _loading);
        _selected = null;
        History.Content = null;
        Detail.DataContext = null;
        Detail.IsVisible = false;
        Overview.IsVisible = true;
    }

    private void HandleStop(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: NestedChatContext child } || child.Root != _root) return;

        // A previous job for this agent may still be saving its result. Only the
        // current child operation knows which invocation to stop.
        child.Root.CancelOperation(child);
    }
}
