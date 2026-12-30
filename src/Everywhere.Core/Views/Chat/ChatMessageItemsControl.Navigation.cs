using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat;
using Serilog;

namespace Everywhere.Views;

public sealed partial class ChatMessageItemsControl
{
    internal Action? InspectedWindowFailed { get; init; }

    internal IReadOnlyList<ChatTurn>? InspectedTurns
    {
        get;
        set
        {
            if (value is null || field?.SequenceEqual(value) is true) return;

            field = value;
            if (_presentation?.InspectedTurns is not null)
            {
                _presentation.UpdateInspectedTurns(value);
            }
        }
    }

    private bool CanUseViewport => _isHostActive && VisualRoot is not null && IsEffectivelyVisible;

    private bool CanLoadEdges => CanUseViewport && _navigationTarget is null && _windowCancellation is null;

    private ChatPresentation? _presentation;
    private ScrollViewer? _observedScrollViewer;
    private ScrollContentPresenter? _observedScrollPresenter;
    private Control? _observedScrollContent;
    private readonly List<ScrollBar> _observedScrollBars = [];
    private RoutedEventArgs? _outerScrollEvent;
    private double _lastScrollOffset;
    private ChatTextSearchViewModel? _subscribedTextSearch;
    private CancellationTokenSource? _windowCancellation;
    private NavigationTarget? _navigationTarget;
    private ChatPresentationRow? _navigationRow;
    private ReadingAnchor? _readingAnchor;
    private int _navigationRevision;
    private int _verticalScrollDirection;
    private bool _isHostActive = true;
    private bool _isTailPinned;
    private bool _isNavigationPrepared;
    private bool _isPositioning;
    private bool _edgeCheckQueued;

    private const double ScrollStateTolerance = 0.5;

    private void ResetItemsSource()
    {
        EndNavigation();
        _readingAnchor = null;
        ReadingTurnNode = null;
        if (_presentation?.InspectedTurns is not null) _presentation.Dispose();

        _presentation = ChatContext switch
        {
            null => null,
            { } context when InspectedTurns is { } turns => VisualRoot is null ? null : new ChatPresentation(context, turns)
            {
                InspectedWindowFailed = InspectedWindowFailed
            },
            { } context => context.Presentation
        };
        SetCurrentValue(ItemsSourceProperty, _presentation?.Rows);
        _isTailPinned = _presentation?.IsAtLatest == true;
        _verticalScrollDirection = 0;
        ResumeReading();
    }

    /// <summary>
    /// Suspends view-owned loading and positioning while the host is hidden or minimized.
    /// Logical navigation and the last visible reading anchor survive until the host resumes.
    /// </summary>
    public void SetViewportActive(bool isActive)
    {
        if (_isHostActive == isActive)
        {
            return;
        }

        _isHostActive = isActive;
        if (!isActive)
        {
            SuspendNavigation();
        }
        else
        {
            ResumeReading();
        }
    }

    /// <summary>
    /// Trims a suspended view using row identities captured during its last valid visible layout.
    /// This does not load bodies, parse new content, or reinterpret hidden viewport coordinates.
    /// </summary>
    public void CompactCurrentViewport()
    {
        if (_isHostActive || _presentation is not { } presentation)
        {
            return;
        }

        if (_isTailPinned || _navigationTarget?.Kind == NavigationKind.Latest)
        {
            if (presentation.Rows.LastOrDefault() is { } last)
            {
                presentation.CompactAround(last, last);
            }
        }
        else if (_readingAnchor is { } anchor)
        {
            presentation.CompactAround(anchor.FirstRow, anchor.LastRow);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ReconnectScrollViewer();
        ReconnectTextSearch();
        TextSearchSurfaceRegistry.SurfaceChanged += HandleSearchSurfaceChanged;
        if (_presentation is null && ChatContext is not null)
        {
            ResetItemsSource();
        }
        else
        {
            ResumeReading();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        SuspendNavigation();
        DisconnectScrollViewer();
        DisconnectTextSearch();
        TextSearchSurfaceRegistry.SurfaceChanged -= HandleSearchSurfaceChanged;
        // Normal views borrow a shared projection. An inspector owns its projection
        // and must stop observing the child as soon as the surface closes.
        if (_presentation?.InspectedTurns is not null)
        {
            _presentation.Dispose();
            _presentation = null;
            SetCurrentValue(ItemsSourceProperty, null);
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void ResumeReading()
    {
        // Reserve the restore target before the first visible layout can replace the saved anchor
        // with geometry from the compacted window or the new window size.
        if (_navigationTarget is null)
        {
            if (_isTailPinned)
            {
                _navigationTarget = new NavigationTarget(NavigationKind.Latest);
            }
            else if (_readingAnchor is { } anchor)
            {
                _navigationTarget = new NavigationTarget(NavigationKind.Restore, anchor.UserNode, null, anchor);
            }
        }
        if (!CanUseViewport || _windowCancellation is not null)
        {
            return;
        }

        // Result publication resumes a pending search; layout must not restart it while matching.
        if (_navigationTarget?.Kind == NavigationKind.Search && TextSearch is { IsOpen: true, IsBusy: true })
        {
            return;
        }

        ReconnectScrollViewer();
        if (_navigationTarget is { } target)
        {
            NavigateAsync(target).Detach();
        }
        else
        {
            CaptureReadingAnchor();
            RequestEdgeCheck();
        }
    }

    private void SuspendNavigation()
    {
        StopStreamingScroll(0);
        _navigationRevision++;
        _navigationRow = null;
        _isNavigationPrepared = false;
        _edgeCheckQueued = false;
        var cancellation = _windowCancellation;
        _windowCancellation = null;
        // Each async owner disposes its source in finally. Cancel only its wait, not shared parsing.
        cancellation?.Cancel();
    }

    private void EndNavigation()
    {
        SuspendNavigation();
        _navigationTarget = null;
        _verticalScrollDirection = 0;
        RequestEdgeCheck();
    }

    /// <summary>
    /// Reveals a bounded window around a user turn and aligns its message near the viewport top.
    /// </summary>
    public Task RevealTurnAsync(ChatMessageNode node)
    {
        return NavigateAsync(new NavigationTarget(NavigationKind.Turn, node));
    }

    /// <summary>
    /// Publishes a bounded latest window, then establishes tail following after positioning.
    /// </summary>
    [RelayCommand]
    private Task ShowLatestAsync() => NavigateAsync(new NavigationTarget(NavigationKind.Latest));

    [RelayCommand]
    private Task ShowSyncedBranchAsync()
    {
        if (ChatContext is not RootChatContext { CanChangeBranch: true })
        {
            return Task.CompletedTask;
        }

        return NavigateAsync(new NavigationTarget(NavigationKind.SyncedBranch));
    }

    private async Task NavigateAsync(NavigationTarget target)
    {
        SuspendNavigation();
        _navigationTarget = target;
        // A rejected branch switch must leave the current scroll position and tail following intact.
        if (target.Kind != NavigationKind.SyncedBranch)
        {
            _isTailPinned = false;
        }

        _verticalScrollDirection = 0;
        if (!CanUseViewport || ChatContext is not { } context || _presentation is not { } presentation)
        {
            return;
        }

        if (target.Kind == NavigationKind.Search)
        {
            if (TextSearch is { IsOpen: true, IsBusy: true })
            {
                // Reserve the intent now. Publishing results may finish it, but must not
                // recreate it after scrolling or another navigation has superseded it.
                return;
            }
            if (TextSearch is not { IsOpen: true } search || search.GetCurrentMatch() is not { } match)
            {
                EndNavigation();
                return;
            }
            target = new NavigationTarget(NavigationKind.Search, match.Node, match);
            _navigationTarget = target;
        }

        var revision = _navigationRevision;
        using var cancellation = new CancellationTokenSource();
        _windowCancellation = cancellation;
        try
        {
            if (target.Kind == NavigationKind.SyncedBranch)
            {
                if (ChatContextManager is not { } manager || context is not RootChatContext root)
                {
                    return;
                }

                if (!await manager.ViewSyncedBranchAsync(root, cancellation.Token))
                {
                    return;
                }

                if (revision != _navigationRevision || !ReferenceEquals(ChatContext, context))
                {
                    return;
                }
                target = new NavigationTarget(NavigationKind.Latest);
                _navigationTarget = target;
            }
            var row = default(ChatPresentationRow);
            if (target.Kind == NavigationKind.Latest)
            {
                if (!await presentation.ShowLatestAsync(cancellation.Token))
                {
                    return;
                }
            }
            else if (target is { Kind: NavigationKind.Restore, Anchor: { } anchor } &&
                     !presentation.IsWindowOperationActive && presentation.Rows.Contains(anchor.Row))
            {
                row = anchor.Row;
            }
            else if (target.Node is { } node)
            {
                row = await presentation.RevealAsync(node, target.Match?.Span, cancellation.Token);
                if (target.Kind == NavigationKind.Restore && row is not null)
                {
                    // The old output disappeared; the surviving user turn is the explicit fallback.
                    target = new NavigationTarget(NavigationKind.Turn, node);
                }
            }

            if (revision != _navigationRevision || !CanUseViewport || !ReferenceEquals(ChatContext, context))
            {
                return;
            }

            if (target.Kind != NavigationKind.Latest && row is null)
            {
                EndNavigation();
                if (target.Kind == NavigationKind.Restore)
                {
                    await ShowLatestAsync();
                }
                return;
            }

            _navigationTarget = target;
            _navigationRow = row;
            _isNavigationPrepared = true;
            if (row is not null)
            {
                ScrollIntoView(row);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to navigate the chat viewport.");
            if (revision == _navigationRevision)
            {
                EndNavigation();
            }
        }
        finally
        {
            if (ReferenceEquals(_windowCancellation, cancellation))
            {
                _windowCancellation = null;
                if (!_isNavigationPrepared)
                {
                    EndNavigation();
                }
                RequestPosition();
                RequestEdgeCheck();
            }
        }
    }

    private void HandleLayoutUpdated(object? sender, EventArgs e)
    {
        if (!CanUseViewport)
        {
            return;
        }

        SyncScrollViewerParts();


        // Attachment can precede effective visibility. The first usable layout resumes the
        // existing intent; prepared navigation is positioned here, before rendering.
        if (_navigationTarget is not null && !_isNavigationPrepared && _windowCancellation is null)
        {
            ResumeReading();
        }

        if (_navigationTarget is not null || _isTailPinned)
        {
            PositionViewport();
        }

        UpdateStreamingScroll();

        // Tail following and reading position are independent. Pending navigation keeps its anchor.
        CaptureReadingAnchor();
    }

    private void RequestPosition()
    {
        if (!CanUseViewport || _windowCancellation is not null ||
            _navigationTarget is not null && !_isNavigationPrepared)
        {
            return;
        }

        // Layout coalesces requests and resolves the current navigation, not a captured callback.
        InvalidateArrange();
    }

    private void PositionViewport()
    {
        if (!CanUseViewport || _windowCancellation is not null || _navigationTarget is not null && !_isNavigationPrepared ||
            _observedScrollViewer is not { Viewport.Height: > 0 } scrollViewer || _presentation is not { } presentation)
        {
            return;
        }

        var target = _navigationTarget;
        if (target?.Node is { } node && !presentation.SelectedNodes.Contains(node))
        {
            EndNavigation();
            if (target.Kind == NavigationKind.Restore)
            {
                ShowLatestAsync().Detach();
            }
            return;
        }
        _isPositioning = true;
        try
        {
            if (target?.Kind == NavigationKind.Latest || target is null && _isTailPinned)
            {
                if (!presentation.IsAtLatest)
                {
                    return;
                }
                scrollViewer.ScrollToEnd();
                _isTailPinned = true;
            }
            else if (target is not null && _navigationRow is { } row)
            {
                var index = ItemsView.IndexOf(row);
                if (index < 0)
                {
                    // A branch change can remove the row after preheating but before layout.
                    EndNavigation();
                    if (target.Kind == NavigationKind.Restore)
                    {
                        NavigateAsync(target).Detach();
                    }
                    return;
                }

                double targetOffset;
                if (target.Match is { } match)
                {
                    // Realization can replace the offscreen text projection and rematch it.
                    // A pending rematch is not evidence that this selected result disappeared.
                    if (TextSearch is { IsOpen: true, IsBusy: true })
                    {
                        return;
                    }
                    if (!IsCurrentSearchMatch(match))
                    {
                        EndNavigation();
                        return;
                    }
                    if (!TextSearchSurfaceRegistry.TryGet(row, out var surface) ||
                        !surface.TryGetMatchCenter(match.LocalIndex, scrollViewer, out var center))
                    {
                        return;
                    }
                    targetOffset = scrollViewer.Offset.Y + center.Y - scrollViewer.Viewport.Height / 2;
                }
                else if (target.Anchor is { } anchor && ItemsPanelRoot is VariableHeightVirtualizingStackPanel panel)
                {
                    if (!panel.CenterViewportAnchor(index, anchor.OffsetWithinItem))
                    {
                        return;
                    }
                    targetOffset = scrollViewer.Offset.Y;
                }
                else if (ContainerFromIndex(index) is { } container && container.TranslatePoint(default, scrollViewer) is { } point)
                {
                    targetOffset = scrollViewer.Offset.Y + point.Y - 12;
                }
                else
                {
                    return;
                }

                var maximum = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
                scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Clamp(targetOffset, 0, maximum));
            }
            else
            {
                return;
            }

            if (target is not null)
            {
                EndNavigation();
            }
        }
        finally
        {
            _isPositioning = false;
        }
    }

    private void CaptureReadingAnchor()
    {
        if (_isPositioning || _navigationTarget is not null || _presentation is not { } presentation ||
            ItemsPanelRoot is not VariableHeightVirtualizingStackPanel panel || !panel.TryGetViewportSnapshot(out var snapshot))
        {
            return;
        }

        var rows = presentation.Rows;
        if ((uint)snapshot.FirstIndex >= (uint)rows.Count || (uint)snapshot.LastIndex >= (uint)rows.Count ||
            (uint)snapshot.AnchorIndex >= (uint)rows.Count)
        {
            return;
        }

        var row = rows[snapshot.AnchorIndex];
        ReadingTurnNode = presentation.GetUserTurnNode(row);
        _readingAnchor = new ReadingAnchor(rows[snapshot.FirstIndex], rows[snapshot.LastIndex], row,
            snapshot.OffsetWithinAnchor, ReadingTurnNode);
    }

    private void ReconnectTextSearch()
    {
        HandleSearchMatchChanged(this, EventArgs.Empty);
        DisconnectTextSearch();
        if (VisualRoot is null || TextSearch is not { } coordinator)
        {
            return;
        }
        _subscribedTextSearch = coordinator;
        coordinator.NavigationRequested += HandleSearchNavigationRequested;
        coordinator.CurrentMatchChanged += HandleSearchMatchChanged;
        coordinator.PropertyChanged += HandleSearchPropertyChanged;
    }

    private void DisconnectTextSearch()
    {
        if (_subscribedTextSearch is not { } coordinator)
        {
            return;
        }
        coordinator.NavigationRequested -= HandleSearchNavigationRequested;
        coordinator.CurrentMatchChanged -= HandleSearchMatchChanged;
        coordinator.PropertyChanged -= HandleSearchPropertyChanged;
        _subscribedTextSearch = null;
    }

    private bool IsCurrentSearchMatch(ChatTextSearchViewModel.ChatTextSearchMatch match)
    {
        return TextSearch is { IsOpen: true } coordinator && coordinator.GetCurrentMatch() is { } current && current.Equals(match);
    }

    private void HandleSearchNavigationRequested(object? sender, EventArgs e)
    {
        NavigateAsync(new NavigationTarget(NavigationKind.Search)).Detach();
    }

    private void HandleSearchMatchChanged(object? sender, EventArgs e)
    {
        if (_navigationTarget?.Kind != NavigationKind.Search || TextSearch is { IsOpen: true, IsBusy: true })
        {
            return;
        }
        if (TextSearch is not { IsOpen: true } search || search.GetCurrentMatch() is not { } match)
        {
            EndNavigation();
        }
        else if (_navigationTarget.Match != match)
        {
            NavigateAsync(new NavigationTarget(NavigationKind.Search, match.Node, match)).Detach();
        }
        else
        {
            RequestPosition();
        }
    }

    private void HandleSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatTextSearchViewModel.IsOpen))
        {
            HandleSearchMatchChanged(sender, EventArgs.Empty);
        }
    }

    private void HandleSearchSurfaceChanged(ChatPresentationRow row)
    {
        if (_navigationTarget?.Kind == NavigationKind.Search && ReferenceEquals(_navigationRow, row))
        {
            RequestPosition();
        }
    }

    private void ReconnectScrollViewer()
    {
        var scrollViewer = this.FindAncestorOfType<ScrollViewer>();
        if (ReferenceEquals(scrollViewer, _observedScrollViewer))
        {
            SyncScrollViewerParts();
            return;
        }
        DisconnectScrollViewer();
        _observedScrollViewer = scrollViewer;
        if (scrollViewer is null)
        {
            return;
        }

        scrollViewer.ScrollChanged += HandleScrollViewerScrollChanged;
        scrollViewer.AddHandler(PointerWheelChangedEvent, HandleScrollViewerWheel, RoutingStrategies.Bubble, handledEventsToo: true);
        scrollViewer.AddHandler(ScrollGestureEvent, HandleScrollViewerGesture, RoutingStrategies.Bubble, handledEventsToo: true);
        scrollViewer.AddHandler(KeyDownEvent, HandleScrollViewerKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);
        SyncScrollViewerParts();
    }

    private void SyncScrollViewerParts()
    {
        if (_observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        _observedScrollPresenter = this.GetVisualAncestors()
            .TakeWhile(visual => !ReferenceEquals(visual, scrollViewer))
            .OfType<ScrollContentPresenter>()
            .FirstOrDefault() ?? scrollViewer.Presenter as ScrollContentPresenter;

        var scrollContent = _observedScrollPresenter?.Child;
        if (!ReferenceEquals(scrollContent, _observedScrollContent))
        {
            if (_observedScrollContent is not null)
            {
                _observedScrollContent.RemoveHandler(PointerWheelChangedEvent, HandleScrollContentWheel);
                _observedScrollContent.RemoveHandler(ScrollGestureEvent, HandleScrollContentGesture);
                _observedScrollContent.RemoveHandler(KeyDownEvent, HandleScrollContentKeyDown);
            }
            _observedScrollContent = scrollContent;
            if (_observedScrollContent is not null)
            {
                _observedScrollContent.AddHandler(PointerWheelChangedEvent, HandleScrollContentWheel, RoutingStrategies.Bubble);
                _observedScrollContent.AddHandler(ScrollGestureEvent, HandleScrollContentGesture, RoutingStrategies.Bubble);
                _observedScrollContent.AddHandler(KeyDownEvent, HandleScrollContentKeyDown, RoutingStrategies.Bubble);
            }
        }

        if (_observedScrollBars.Count > 0)
        {
            return;
        }

        foreach (var scrollBar in scrollViewer.GetVisualDescendants().OfType<ScrollBar>())
        {
            if (scrollBar.Orientation != Orientation.Vertical ||
                !ReferenceEquals(scrollBar.FindAncestorOfType<ScrollViewer>(), scrollViewer))
            {
                continue;
            }
            scrollBar.Scroll += HandleScrollBar;
            _observedScrollBars.Add(scrollBar);
        }
        if (_observedScrollBars.Count > 0)
        {
            _lastScrollOffset = scrollViewer.Offset.Y;
        }
    }

    private void DisconnectScrollViewer()
    {
        if (_observedScrollContent is not null)
        {
            _observedScrollContent.RemoveHandler(PointerWheelChangedEvent, HandleScrollContentWheel);
            _observedScrollContent.RemoveHandler(ScrollGestureEvent, HandleScrollContentGesture);
            _observedScrollContent.RemoveHandler(KeyDownEvent, HandleScrollContentKeyDown);
            _observedScrollContent = null;
        }
        _observedScrollPresenter = null;
        _outerScrollEvent = null;

        if (_observedScrollViewer is not { } scrollViewer)
        {
            return;
        }
        scrollViewer.ScrollChanged -= HandleScrollViewerScrollChanged;
        scrollViewer.RemoveHandler(PointerWheelChangedEvent, HandleScrollViewerWheel);
        scrollViewer.RemoveHandler(ScrollGestureEvent, HandleScrollViewerGesture);
        scrollViewer.RemoveHandler(KeyDownEvent, HandleScrollViewerKeyDown);
        foreach (var scrollBar in _observedScrollBars)
        {
            scrollBar.Scroll -= HandleScrollBar;
        }
        _observedScrollBars.Clear();
        _observedScrollViewer = null;
    }

    private static bool IsAtBottom(ScrollViewer scrollViewer)
    {
        var maximum = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        return scrollViewer.Offset.Y >= maximum - ScrollStateTolerance;
    }

    private void HandleScrollContentWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Delta.Y != 0)
        {
            _outerScrollEvent = e;
        }
    }

    private void HandleScrollContentGesture(object? sender, ScrollGestureEventArgs e)
    {
        if (e.Delta.Y != 0)
        {
            _outerScrollEvent = e;
        }
    }

    private void HandleScrollContentKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.PageUp or Key.PageDown)
        {
            _outerScrollEvent = e;
        }
    }

    private void HandleScrollViewerWheel(object? sender, PointerWheelEventArgs e)
    {
        var reachedOuter = ReferenceEquals(_outerScrollEvent, e) ||
                           ReferenceEquals(e.Source, _observedScrollViewer) ||
                           ReferenceEquals(e.Source, _observedScrollPresenter);
        _outerScrollEvent = null;
        if (reachedOuter && e.Delta.Y != 0 && _observedScrollViewer is { } scrollViewer)
        {
            HandleOuterUserScroll(-Math.Sign(e.Delta.Y), IsAtBottom(scrollViewer));
        }
    }

    private void HandleScrollViewerGesture(object? sender, ScrollGestureEventArgs e)
    {
        var reachedOuter = ReferenceEquals(_outerScrollEvent, e) ||
                           ReferenceEquals(e.Source, _observedScrollViewer) ||
                           ReferenceEquals(e.Source, _observedScrollPresenter);
        _outerScrollEvent = null;
        if (reachedOuter && e.Delta.Y != 0 && _observedScrollViewer is { } scrollViewer)
        {
            HandleOuterUserScroll(Math.Sign(e.Delta.Y), IsAtBottom(scrollViewer));
        }
    }

    private void HandleScrollViewerKeyDown(object? sender, KeyEventArgs e)
    {
        var reachedOuterContent = ReferenceEquals(_outerScrollEvent, e);
        _outerScrollEvent = null;
        if (_observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        var direction = 0;
        if (ReferenceEquals(e.Source, scrollViewer))
        {
            direction = e.Key switch
            {
                Key.Up or Key.PageUp or Key.Home => -1,
                Key.Down or Key.PageDown or Key.End => 1,
                _ => 0
            };
        }
        else if (reachedOuterContent)
        {
            direction = e.Key switch
            {
                Key.PageUp => -1,
                Key.PageDown => 1,
                _ => 0
            };
        }

        if (direction != 0)
        {
            HandleOuterUserScroll(direction, IsAtBottom(scrollViewer));
        }
    }

    private void HandleScrollBar(object? sender, ScrollEventArgs e)
    {
        if (sender is not ScrollBar scrollBar || !_observedScrollBars.Contains(scrollBar) ||
            _observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        var delta = e.NewValue - _lastScrollOffset;
        _lastScrollOffset = e.NewValue;
        var direction = e.ScrollEventType switch
        {
            ScrollEventType.SmallDecrement or ScrollEventType.LargeDecrement => -1,
            ScrollEventType.SmallIncrement or ScrollEventType.LargeIncrement => 1,
            _ => Math.Abs(delta) > ScrollStateTolerance ? Math.Sign(delta) : 0
        };
        if (direction == 0)
        {
            return;
        }

        var maximum = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        HandleOuterUserScroll(direction, e.NewValue >= maximum - ScrollStateTolerance);
    }

    private void HandleOuterUserScroll(int direction, bool isAtBottom)
    {
        if (!CanUseViewport || direction == 0 || _observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        // Reaching the bottom is a navigation decision made from real scroll geometry.
        // Animation must not rebase that destination upward and accidentally detach the tail.
        var compensation = direction > 0 && isAtBottom ? 0 : GetLeadingStreamingCompensation();
        StopStreamingScroll(compensation);
        if (Math.Abs(compensation) > 0.25)
        {
            isAtBottom = IsAtBottom(scrollViewer);
        }

        // Ordinary repeated scrolling does not cancel an edge prefetch. It does supersede a jump
        // waiting for Markdown or layout, including a search surface that has not registered yet.
        if (_navigationTarget is not null)
        {
            EndNavigation();
        }

        _verticalScrollDirection = direction;
        if (direction < 0)
        {
            var maximum = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
            if (maximum > ScrollStateTolerance || _presentation?.HasEarlierTurns == true)
            {
                _isTailPinned = false;
            }
        }
        else if (!_isTailPinned && isAtBottom && _presentation?.IsAtLatest == true)
        {
            _isTailPinned = true;
        }

        RequestEdgeCheck();
    }

    private void HandleScrollViewerScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_observedScrollViewer is { } observed)
        {
            _lastScrollOffset = observed.Offset.Y;
        }
        if (!CanUseViewport || _isPositioning || _navigationTarget is not null ||
            sender is not ScrollViewer scrollViewer || !ReferenceEquals(sender, _observedScrollViewer) ||
            !ReferenceEquals(e.Source, scrollViewer))
        {
            return;
        }

        if (_isTailPinned && !IsAtBottom(scrollViewer))
        {
            RequestPosition();
        }
        RequestEdgeCheck();
    }

    private void RequestEdgeCheck()
    {
        if (!CanLoadEdges || _edgeCheckQueued)
        {
            return;
        }
        _edgeCheckQueued = true;
        var revision = _navigationRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _navigationRevision)
            {
                return;
            }
            _edgeCheckQueued = false;
            CheckWindowEdges();
        }, DispatcherPriority.Background);
    }

    private void CheckWindowEdges()
    {
        if (!CanLoadEdges || _observedScrollViewer is not { Viewport.Height: > 0 } scrollViewer ||
            _presentation is not { IsWindowOperationActive: false } presentation)
        {
            return;
        }

        var threshold = Math.Max(240, scrollViewer.Viewport.Height);
        var maximum = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        var cannotScroll = maximum <= ScrollStateTolerance;
        var shouldLoadEarlier = presentation.HasEarlierTurns && scrollViewer.Offset.Y <= threshold &&
                                (cannotScroll || _verticalScrollDirection < 0);
        var shouldLoadLater = presentation.HasLaterTurns && maximum - scrollViewer.Offset.Y <= threshold &&
                              (cannotScroll || _verticalScrollDirection > 0);
        if (shouldLoadEarlier || shouldLoadLater)
        {
            LoadEdgeAsync(presentation, shouldLoadEarlier).Detach();
        }
    }

    private async Task LoadEdgeAsync(ChatPresentation presentation, bool shouldLoadEarlier)
    {
        var revision = _navigationRevision;
        using var cancellation = new CancellationTokenSource();
        _windowCancellation = cancellation;
        var hasLoaded = false;
        try
        {
            hasLoaded = shouldLoadEarlier
                ? await presentation.LoadEarlierAsync(cancellation.Token)
                : await presentation.LoadLaterAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to materialize a chat presentation batch.");
        }
        finally
        {
            if (ReferenceEquals(_windowCancellation, cancellation))
            {
                _windowCancellation = null;
            }
        }
        if (hasLoaded && revision == _navigationRevision && CanUseViewport)
        {
            if (_isTailPinned)
            {
                RequestPosition();
            }
            RequestEdgeCheck();
        }
    }

    private enum NavigationKind
    {
        Latest,
        SyncedBranch,
        Turn,
        Search,
        Restore
    }

    private sealed record NavigationTarget(
        NavigationKind Kind,
        ChatMessageNode? Node = null,
        ChatTextSearchViewModel.ChatTextSearchMatch? Match = null,
        ReadingAnchor? Anchor = null);

    private sealed record ReadingAnchor(
        ChatPresentationRow FirstRow,
        ChatPresentationRow LastRow,
        ChatPresentationRow Row,
        double OffsetWithinItem,
        ChatMessageNode? UserNode);
}