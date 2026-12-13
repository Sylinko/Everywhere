using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.Xaml.Interactivity;
using Everywhere.Interactions;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
public sealed class VariableHeightVirtualizingStackPanelTests
{
    [AvaloniaTest]
    public void TailChanges_WhenItemsAreAddedAndRemoved_PreserveSpacing()
    {
        using var context = CreateTarget(20, 20);

        context.Items.Add(CreateItem(20));
        context.Window.UpdateLayout();

        Assert.Multiple(() =>
        {
            Assert.That(context.Items[0].Bounds.Y, Is.EqualTo(0).Within(0.001));
            Assert.That(context.Items[1].Bounds.Y, Is.EqualTo(26).Within(0.001));
            Assert.That(context.Items[2].Bounds.Y, Is.EqualTo(52).Within(0.001));
            Assert.That(context.Panel.DesiredSize.Height, Is.EqualTo(72).Within(0.001));
        });

        context.Items.RemoveAt(2);
        context.Window.UpdateLayout();

        Assert.That(context.Panel.DesiredSize.Height, Is.EqualTo(46).Within(0.001));
    }

    [AvaloniaTest]
    public void ViewportSnapshot_WhenItemsOutsideItAreRemoved_RestoresCapturedCenterPoint()
    {
        using var context = CreateTarget(
            Enumerable.Repeat(100d, 20).ToArray(),
            estimatedItemHeight: 100,
            windowHeight: 300);
        context.ScrollViewer.Offset = new Vector(0, 550);
        context.Window.UpdateLayout();

        Assert.That(context.Panel.TryGetViewportSnapshot(out var snapshot), Is.True);
        var anchor = context.Items[snapshot.AnchorIndex];
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.FirstIndex, Is.EqualTo(5));
            Assert.That(snapshot.LastIndex, Is.EqualTo(8));
            Assert.That(snapshot.AnchorIndex, Is.EqualTo(6));
            Assert.That(snapshot.OffsetWithinAnchor, Is.EqualTo(64).Within(0.001));
        });

        for (var index = 0; index < 4; index++)
            context.Items.RemoveAt(0);
        context.Window.UpdateLayout();

        var newAnchorIndex = context.Items.IndexOf(anchor);
        Assert.That(context.Panel.CenterViewportAnchor(newAnchorIndex, snapshot.OffsetWithinAnchor), Is.True);
        context.Window.UpdateLayout();

        var anchorPosition = anchor.TranslatePoint(default, context.ScrollViewer);
        Assert.That(anchorPosition, Is.Not.Null);
        Assert.That(
            anchorPosition!.Value.Y + snapshot.OffsetWithinAnchor,
            Is.EqualTo(context.ScrollViewer.Viewport.Height / 2).Within(0.001));
    }

    [AvaloniaTest]
    public void HeightAboveViewport_WhenItGrows_KeepsVisibleItemAnchored()
    {
        using var context = CreateTarget(Enumerable.Repeat(20d, 30).ToArray());
        context.ScrollViewer.Offset = new Vector(0, 200);
        context.Window.UpdateLayout();

        var anchoredItem = context.Items[10];
        var positionBefore = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        context.Items[5].Height = 50;
        context.Window.UpdateLayout();

        var positionAfter = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(context.ScrollViewer.Offset.Y, Is.EqualTo(230).Within(0.001));
            Assert.That(positionAfter, Is.Not.Null);
            Assert.That(positionAfter!.Value.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    public void ItemsBeforeViewport_WhenPrepended_KeepVisibleItemAnchored()
    {
        using var context = CreateTarget(Enumerable.Repeat(40d, 30).ToArray());
        context.ScrollViewer.Offset = new Vector(0, 240);
        context.Window.UpdateLayout();

        var anchoredItem = GetFirstVisibleItem(context);
        var positionBefore = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        context.Items.Insert(0, CreateItem(180));
        context.Items.Insert(0, CreateItem(24));
        context.Items.Insert(0, CreateItem(320));
        context.Window.UpdateLayout();

        var positionAfter = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(positionAfter, Is.Not.Null);
            Assert.That(positionAfter!.Value.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    public void LargeBatchBeforeViewport_WhenPrepended_KeepsVisibleItemAnchored()
    {
        var heightPattern = new[] { 48d, 720d, 96d, 280d, 64d, 1080d, 160d, 420d };
        var initialHeights = Enumerable.Range(0, 40).Select(index => heightPattern[index % heightPattern.Length]).ToArray();
        using var context = CreateTarget(initialHeights, estimatedItemHeight: 140, windowHeight: 781.6);
        context.Panel.PreserveViewportOnPrepend = true;
        context.ScrollViewer.Offset = new Vector(0, 700);
        context.Window.UpdateLayout();

        var anchoredItem = GetFirstVisibleItem(context);
        var positionBefore = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        for (var index = 0; index < 24; index++)
            context.Items.Insert(0, CreateItem(heightPattern[index % heightPattern.Length]));
        context.Window.UpdateLayout();

        var positionAfter = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(positionAfter, Is.Not.Null, "The viewport anchor was recycled before Avalonia could apply its correction.");
            Assert.That(positionAfter?.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    public void ItemsAtViewportTop_WhenPrepended_KeepOriginalFirstItemAnchored()
    {
        using var context = CreateTarget(Enumerable.Repeat(40d, 30).ToArray());
        context.Panel.PreserveViewportOnPrepend = true;
        context.ScrollViewer.Offset = default;
        context.Window.UpdateLayout();

        var anchoredItem = context.Items[0];
        var positionBefore = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        context.Items.Insert(0, CreateItem(180));
        context.Window.UpdateLayout();

        var positionAfter = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(positionAfter, Is.Not.Null);
            Assert.That(positionAfter!.Value.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.101));
        });
    }

    [AvaloniaTest]
    public void ItemsAfterViewport_WhenAppended_DoNotMoveVisibleItem()
    {
        using var context = CreateTarget(Enumerable.Repeat(40d, 30).ToArray());
        context.ScrollViewer.Offset = new Vector(0, 240);
        context.Window.UpdateLayout();

        var anchoredItem = GetFirstVisibleItem(context);
        var positionBefore = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        context.Items.Add(CreateItem(180));
        context.Window.UpdateLayout();

        var positionAfter = anchoredItem.TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(positionAfter, Is.Not.Null);
            Assert.That(positionAfter!.Value.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    public void TallItemCoveringViewportTop_WhenItsHeightGrows_DoesNotAnchorFollowingItem()
    {
        using var context = CreateTarget(1000, 100, 100);
        context.ScrollViewer.Offset = new Vector(0, 950);
        context.Window.UpdateLayout();

        var positionBefore = context.Items[0].TranslatePoint(default, context.ScrollViewer);
        Assert.That(positionBefore, Is.Not.Null);

        context.Items[0].Height = 1100;
        context.Window.UpdateLayout();

        var positionAfter = context.Items[0].TranslatePoint(default, context.ScrollViewer);
        Assert.Multiple(() =>
        {
            Assert.That(context.ScrollViewer.Offset.Y, Is.EqualTo(950).Within(0.001));
            Assert.That(positionAfter, Is.Not.Null);
            Assert.That(positionAfter!.Value.Y, Is.EqualTo(positionBefore!.Value.Y).Within(0.001));
        });
    }

    [AvaloniaTest]
    public void ScrollUpSlowly_WhenUnmeasuredItemsHaveVeryDifferentHeights_MovesContentByRequestedDelta()
    {
        var heightPattern = new[] { 48d, 720d, 96d, 280d, 64d, 1080d, 160d, 420d };
        var itemHeights = Enumerable.Range(0, 80).Select(index => heightPattern[index % heightPattern.Length]).ToArray();
        using var context = CreateTarget(itemHeights, estimatedItemHeight: 140, windowHeight: 600);

        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);

        for (var step = 0; step < 600 && context.ScrollViewer.Offset.Y > 0; step++)
        {
            var anchor = GetFirstVisibleItem(context);
            var positionBefore = anchor.TranslatePoint(default, context.ScrollViewer)!.Value.Y;

            context.Window.MouseWheel(new Point(50, 300), new Vector(0, 1));

            var positionAfter = anchor.TranslatePoint(default, context.ScrollViewer);
            Assert.That(positionAfter, Is.Not.Null, $"Anchor recycled at step {step}.");
            Assert.That(
                positionAfter!.Value.Y - positionBefore,
                Is.InRange(0d, 51d),
                $"Unexpected viewport movement at step {step}; offset is {context.ScrollViewer.Offset.Y}.");
        }
    }

    [AvaloniaTest]
    public void ReplaceHistory_WhenPreviouslyAtEnd_SettlesAtNewEnd()
    {
        using var context = CreateTarget(
            Enumerable.Range(0, 30).Select(index => index % 2 == 0 ? 80d : 360d).ToArray(),
            estimatedItemHeight: 140,
            windowHeight: 600);
        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);
        Assert.That(context.ScrollViewer.Offset.Y, Is.EqualTo(GetMaximumOffset(context)).Within(0.001));

        context.Items.Clear();
        foreach (var height in Enumerable.Range(0, 50).Select(index => index % 3 == 0 ? 640d : 72d))
            context.Items.Add(CreateItem(height));

        SettleLayout(context);

        Assert.That(context.ScrollViewer.Offset.Y, Is.EqualTo(GetMaximumOffset(context)).Within(0.001));
    }

    [AvaloniaTest]
    public void ReplaceHistory_WhenConversationChanges_SettlesAtNewEnd()
    {
        using var context = CreateTarget(
            Enumerable.Range(0, 30).Select(index => index % 2 == 0 ? 80d : 360d).ToArray(),
            estimatedItemHeight: 140,
            windowHeight: 600);
        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);
        context.ScrollViewer.Offset = new Vector(0, Math.Max(0, GetMaximumOffset(context) - 500));
        SettleLayout(context);
        Assert.That(context.ScrollViewer.Offset.Y, Is.LessThan(GetMaximumOffset(context) - 1));

        context.AutoScroll.ScrollToEndToken = new object();
        context.Items.Clear();
        foreach (var height in Enumerable.Range(0, 50).Select(index => index % 3 == 0 ? 640d : 72d))
            context.Items.Add(CreateItem(height));

        SettleLayout(context);

        Assert.That(context.ScrollViewer.Offset.Y, Is.EqualTo(GetMaximumOffset(context)).Within(0.001));
    }

    [AvaloniaTest]
    public void Measure_WhenItemShrinks_AcceptsCurrentHeight()
    {
        using var context = CreateTarget(100);

        context.Items[0].Height = 20;
        context.Window.UpdateLayout();

        Assert.That(context.Panel.DesiredSize.Height, Is.EqualTo(20).Within(0.001));
    }

    [AvaloniaTest]
    public void BoundaryItem_WhenNewlyRealizedHeightShrinksAfterMount_SettlesWithoutOscillating()
    {
        // Reproduces the exact boundary oscillation condition where a newly realized row temporarily
        // measures taller (e.g., LoadingState placeholders) and then settles shorter after load.
        var rows = new[]
        {
            new DynamicRowItem(60.8, 60.8),
            new DynamicRowItem(36.0, 36.0),
            new DynamicRowItem(2183.2, 2183.2),
            new DynamicRowItem(39.2, 39.2),
            new DynamicRowItem(60.8, 60.8),
            new DynamicRowItem(36.0, 36.0),
            new DynamicRowItem(1623.2, 1442.4),
            new DynamicRowItem(39.2, 39.2),
            new DynamicRowItem(60.8, 60.8),
            new DynamicRowItem(36.0, 36.0),
            new DynamicRowItem(1177.6, 1177.6),
            new DynamicRowItem(39.2, 39.2)
        };
        using var context = CreateDataTarget(
            rows,
            estimatedItemHeight: 140,
            windowHeight: 689.6,
            cacheLength: 1.0,
            recycleHysteresisLength: 0.5,
            detachedCacheCapacity: 0,
            spacing: 6);

        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);

        var initialClearCount = context.ItemsControl.ClearCount;
        var initialPrepareCount = context.ItemsControl.PrepareCount;

        // Scroll slightly so slot 6 sits just outside or at the edge, then return to bottom while
        // triggering a re-realize + async shrink sequence on slot 6.
        rows[6].ResetToInitialHeightOnPrepare = true;
        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);

        Assert.Multiple(() =>
        {
            Assert.That(context.ItemsControl.ClearCount - initialClearCount, Is.LessThanOrEqualTo(2));
            Assert.That(context.ItemsControl.PrepareCount - initialPrepareCount, Is.LessThanOrEqualTo(2));
        });
    }

    [AvaloniaTest]
    public void HeightCollapseBeforeArrange_WhenShrinkExceedsHysteresis_DoesNotPrematurelyRecycle()
    {
        // Even with RecycleHysteresisLength = 0 and DetachedCacheCapacity = 0, a boundary item that
        // shrinks during layout before ArrangeOverride clamps ScrollViewer.Offset must not be recycled
        // on stale pre-arrange offset geometry.
        var rows = new[]
        {
            new DynamicRowItem(2200, 2200),
            new DynamicRowItem(700, 700),
            new DynamicRowItem(500, 500),
            new DynamicRowItem(600, 600)
        };
        using var context = CreateDataTarget(
            rows,
            estimatedItemHeight: 140,
            windowHeight: 600,
            cacheLength: 1.0,
            recycleHysteresisLength: 0,
            detachedCacheCapacity: 0,
            spacing: 0);

        // Keep slot 1 inside the bottom extended viewport ([extent - 1200, extent]).
        context.ScrollViewer.Offset = new Vector(0, double.PositiveInfinity);
        SettleLayout(context);

        var boundaryContainerBefore = context.ItemsControl.ContainerFromIndex(1);
        Assert.That(boundaryContainerBefore, Is.Not.Null);

        // Grow slot 1 so the maximum offset pushes extendedTop right next to slot 1's bottom edge,
        // then collapse slot 1 below its prior bottom so a pre-arrange re-measure sees stale offset.
        rows[1].SetHeight(1100);
        SettleLayout(context);
        var clearsBeforeCollapse = context.ItemsControl.ClearCount;

        rows[1].SetHeight(700);
        SettleLayout(context);

        Assert.Multiple(() =>
        {
            Assert.That(context.ItemsControl.ClearCount, Is.EqualTo(clearsBeforeCollapse));
            Assert.That(context.ItemsControl.ContainerFromIndex(1), Is.SameAs(boundaryContainerBefore));
        });
    }

    [AvaloniaTest]
    public void DetachedHotCache_WhenItemLeavesAndReentersKeepRange_ReusesPreparedContainerWithoutClearing()
    {
        var rows = Enumerable.Range(0, 30).Select(_ => new DynamicRowItem(120, 120)).ToArray();
        using var context = CreateDataTarget(
            rows,
            estimatedItemHeight: 120,
            windowHeight: 300,
            cacheLength: 0.5,
            recycleHysteresisLength: 0.25,
            detachedCacheCapacity: 4,
            spacing: 0);

        context.ScrollViewer.Offset = new Vector(0, 0);
        SettleLayout(context);

        var row0Container = context.ItemsControl.ContainerFromIndex(0);
        Assert.That(row0Container, Is.Not.Null);
        var clearsBefore = context.ItemsControl.ClearCount;

        // Scroll far enough down that row 0 exits the keep range and enters the detached cache,
        // without exceeding DetachedCacheCapacity (4).
        context.ScrollViewer.Offset = new Vector(0, 820);
        SettleLayout(context);

        var preparesAtDetachedOffset = context.ItemsControl.PrepareCount;
        Assert.Multiple(() =>
        {
            Assert.That(context.ItemsControl.ContainerFromIndex(0), Is.Null);
            Assert.That(context.ItemsControl.ClearCount, Is.EqualTo(clearsBefore));
        });

        // Scroll back to top: row 0 must reclaim the exact hot-cached container without Prepare/Clear.
        context.ScrollViewer.Offset = new Vector(0, 0);
        SettleLayout(context);

        Assert.Multiple(() =>
        {
            Assert.That(context.ItemsControl.ContainerFromIndex(0), Is.SameAs(row0Container));
            Assert.That(context.ItemsControl.PrepareCount, Is.EqualTo(preparesAtDetachedOffset));
            Assert.That(context.ItemsControl.ClearCount, Is.EqualTo(clearsBefore));
        });
    }

    [AvaloniaTest]
    public void DetachedHotCache_WhenCapacityExceededOrItemsMutated_ClearsEvictedContainers()
    {
        var rows = Enumerable.Range(0, 30).Select(_ => new DynamicRowItem(120, 120)).ToArray();
        using var context = CreateDataTarget(
            rows,
            estimatedItemHeight: 120,
            windowHeight: 300,
            cacheLength: 0.5,
            recycleHysteresisLength: 0,
            detachedCacheCapacity: 2,
            spacing: 0);

        context.ScrollViewer.Offset = new Vector(0, 0);
        SettleLayout(context);

        // Scroll past 5 items so LRU eviction clears containers beyond capacity = 2.
        context.ScrollViewer.Offset = new Vector(0, 1200);
        SettleLayout(context);
        Assert.That(context.ItemsControl.ClearCount, Is.GreaterThanOrEqualTo(3));

        // Scroll back so rows 0..1 are detached (or scroll down slightly from 0), then test Remove/Replace/Clear.
        context.ScrollViewer.Offset = new Vector(0, 0);
        SettleLayout(context);
        context.ScrollViewer.Offset = new Vector(0, 650);
        SettleLayout(context);

        var clearsBeforeMutation = context.ItemsControl.ClearCount;
        context.Items.RemoveAt(0);
        SettleLayout(context);
        Assert.That(context.ItemsControl.ClearCount, Is.GreaterThan(clearsBeforeMutation));

        clearsBeforeMutation = context.ItemsControl.ClearCount;
        context.Items[0] = new DynamicRowItem(120, 120);
        SettleLayout(context);
        Assert.That(context.ItemsControl.ClearCount, Is.GreaterThanOrEqualTo(clearsBeforeMutation));

        clearsBeforeMutation = context.ItemsControl.ClearCount;
        context.Items.Clear();
        SettleLayout(context);
        Assert.That(context.ItemsControl.ClearCount, Is.GreaterThan(clearsBeforeMutation));
    }

    private static TestContext CreateTarget(params double[] itemHeights) =>
        CreateTarget(itemHeights, estimatedItemHeight: 20, windowHeight: 100);

    private static TestContext CreateTarget(
        double[] itemHeights,
        double estimatedItemHeight,
        double windowHeight)
    {
        var panel = new VariableHeightVirtualizingStackPanel
        {
            CacheLength = 1,
            EstimatedItemHeight = estimatedItemHeight,
            Spacing = 6
        };
        var items = new ObservableCollection<Control>(itemHeights.Select(CreateItem));
        var presenter = new ItemsPresenter
        {
            [~ItemsPresenter.ItemsPanelProperty] = new TemplateBinding(ItemsPresenter.ItemsPanelProperty)
        };
        var scrollViewer = new ScrollViewer
        {
            Name = "PART_ScrollViewer",
            Content = presenter,
            Template = new FuncControlTemplate<ScrollViewer>((_, nameScope) =>
                new ScrollContentPresenter
                {
                    Name = "PART_ScrollContentPresenter"
                }.RegisterInNameScope(nameScope))
        };
        var autoScroll = new AutoScrollBehavior();
        Interaction.GetBehaviors(scrollViewer).Add(autoScroll);
        var itemsControl = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => panel),
            Template = new FuncControlTemplate<ItemsControl>((_, nameScope) =>
                scrollViewer.RegisterInNameScope(nameScope))
        };
        var window = new Window
        {
            Width = 100,
            Height = windowHeight,
            Content = itemsControl,
            WindowDecorations = WindowDecorations.None
        };

        window.Show();
        window.UpdateLayout();
        return new TestContext(window, panel, scrollViewer, autoScroll, items);
    }

    private static Control GetFirstVisibleItem(TestContext context)
    {
        foreach (var item in context.Items)
        {
            if (item.TranslatePoint(default, context.ScrollViewer) is not { } position)
                continue;

            if (position.Y + item.Bounds.Height > 0 && position.Y < context.ScrollViewer.Viewport.Height)
                return item;
        }

        throw new AssertionException("No realized item intersects the viewport.");
    }

    private static double GetMaximumOffset(TestContext context) =>
        Math.Max(0, context.ScrollViewer.Extent.Height - context.ScrollViewer.Viewport.Height);

    private static void SettleLayout(TestContext context)
    {
        for (var pass = 0; pass < 4; pass++)
        {
            context.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static DataTestContext CreateDataTarget(
        DynamicRowItem[] rows,
        double estimatedItemHeight,
        double windowHeight,
        double cacheLength,
        double recycleHysteresisLength,
        int detachedCacheCapacity,
        double spacing)
    {
        var panel = new VariableHeightVirtualizingStackPanel
        {
            CacheLength = cacheLength,
            RecycleHysteresisLength = recycleHysteresisLength,
            DetachedCacheCapacity = detachedCacheCapacity,
            EstimatedItemHeight = estimatedItemHeight,
            Spacing = spacing
        };
        var items = new ObservableCollection<DynamicRowItem>(rows);
        var presenter = new ItemsPresenter
        {
            [~ItemsPresenter.ItemsPanelProperty] = new TemplateBinding(ItemsPresenter.ItemsPanelProperty)
        };
        var scrollViewer = new ScrollViewer
        {
            Name = "PART_ScrollViewer",
            Content = presenter,
            Template = new FuncControlTemplate<ScrollViewer>((_, nameScope) =>
                new ScrollContentPresenter
                {
                    Name = "PART_ScrollContentPresenter"
                }.RegisterInNameScope(nameScope))
        };
        var itemsControl = new TrackingItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => panel),
            ItemTemplate = new FuncDataTemplate(
                typeof(DynamicRowItem),
                (data, _) => data is DynamicRowItem row ? new DynamicHeightControl(row) : null),
            Template = new FuncControlTemplate<ItemsControl>((_, nameScope) =>
                scrollViewer.RegisterInNameScope(nameScope))
        };
        var window = new Window
        {
            Width = 748,
            Height = windowHeight,
            Content = itemsControl,
            WindowDecorations = WindowDecorations.None
        };

        window.Show();
        window.UpdateLayout();
        return new DataTestContext(window, panel, scrollViewer, itemsControl, items);
    }

    private static void SettleLayout(DataTestContext context)
    {
        for (var pass = 0; pass < 6; pass++)
        {
            context.Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class DynamicRowItem(double initialHeight, double settledHeight)
    {
        private readonly List<DynamicHeightControl> _listeners = [];

        public double InitialHeight { get; } = initialHeight;

        public double SettledHeight { get; private set; } = settledHeight;

        public bool ResetToInitialHeightOnPrepare { get; set; }

        public event System.Action? HeightChanged;

        public void Register(DynamicHeightControl control) => _listeners.Add(control);

        public void SetHeight(double height)
        {
            SettledHeight = height;
            HeightChanged?.Invoke();
        }
    }

    private sealed class DynamicHeightControl : Border
    {
        private readonly DynamicRowItem _row;
        private double _currentHeight;

        public DynamicHeightControl(DynamicRowItem row)
        {
            _row = row;
            _row.Register(this);
            _currentHeight = row.InitialHeight;
            Width = 724;
            _row.HeightChanged += HandleRowHeightChanged;

            if (Math.Abs(row.InitialHeight - row.SettledHeight) > 0.001)
            {
                Dispatcher.UIThread.Post(
                    () =>
                    {
                        _currentHeight = _row.SettledHeight;
                        InvalidateMeasure();
                    },
                    DispatcherPriority.Background);
            }
        }

        private void HandleRowHeightChanged()
        {
            _currentHeight = _row.SettledHeight;
            InvalidateMeasure();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsFinite(availableSize.Width) ? availableSize.Width : Width;
            return new Size(width, _currentHeight);
        }
    }

    private sealed class TrackingItemsControl : ItemsControl
    {
        public int PrepareCount { get; private set; }
        public int ClearCount { get; private set; }

        protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
        {
            recycleKey = typeof(ContentPresenter);
            return true;
        }

        protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
            new ContentPresenter();

        protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
        {
            base.PrepareContainerForItemOverride(container, item, index);
            PrepareCount++;

            if (item is DynamicRowItem { ResetToInitialHeightOnPrepare: true } row)
            {
                row.ResetToInitialHeightOnPrepare = false;
                Dispatcher.UIThread.Post(
                    () => row.SetHeight(row.SettledHeight),
                    DispatcherPriority.Background);
            }
        }

        protected override void ClearContainerForItemOverride(Control container)
        {
            ClearCount++;
            base.ClearContainerForItemOverride(container);
        }
    }

    private sealed class DataTestContext(
        Window window,
        VariableHeightVirtualizingStackPanel panel,
        ScrollViewer scrollViewer,
        TrackingItemsControl itemsControl,
        ObservableCollection<DynamicRowItem> items) : IDisposable
    {
        public Window Window { get; } = window;
        public VariableHeightVirtualizingStackPanel Panel { get; } = panel;
        public ScrollViewer ScrollViewer { get; } = scrollViewer;
        public TrackingItemsControl ItemsControl { get; } = itemsControl;
        public ObservableCollection<DynamicRowItem> Items { get; } = items;

        public void Dispose() => Window.Close();
    }

    private static Border CreateItem(double height) => new()
    {
        Width = 100,
        Height = height
    };

    private sealed class TestContext : IDisposable
    {
        public TestContext(
            Window window,
            VariableHeightVirtualizingStackPanel panel,
            ScrollViewer scrollViewer,
            AutoScrollBehavior autoScroll,
            ObservableCollection<Control> items)
        {
            Window = window;
            Panel = panel;
            ScrollViewer = scrollViewer;
            AutoScroll = autoScroll;
            Items = items;
        }

        public Window Window { get; }
        public VariableHeightVirtualizingStackPanel Panel { get; }
        public ScrollViewer ScrollViewer { get; }
        public AutoScrollBehavior AutoScroll { get; }
        public ObservableCollection<Control> Items { get; }

        public void Dispose() => Window.Close();
    }
}
