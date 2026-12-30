using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Chat;
using Everywhere.I18N;
using Everywhere.ViewModels;
using Everywhere.Views;
using LiveMarkdown.Avalonia;
using NSubstitute;
using Tabler.Avalonia;
using Pointer = Avalonia.Input.Pointer;

namespace Everywhere.Core.Tests.Chat;

public sealed partial class ChatTurnRenderTests
{
    private static async Task Navigation_WhenTurnJumpSupersedesLatest_KeepsNewestTargetAndStableRows()
    {
        await using var context = CreateHistory(24);
        // Directly attached conversations (including subagent dialogs) use viewport navigation
        // for their first preparation instead of relying on construction or the manager.
        Assert.That(context.Presentation.Rows, Is.Empty);
        var items = new ChatMessageItemsControl { ChatContext = context, IsReadonly = true };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            var target = context.Data.SelectedTurns[3].UserNode;
            var latest = items.ShowLatestCommand.ExecuteAsync(null);
            var turn = items.RevealTurnAsync(target);
            await Task.WhenAll(latest, turn);
            await WaitForNavigationAsync(window, items);
            AssertTurnNearTop(items, scroll, target);
            Assert.That(context.Presentation.HasLaterTurns, Is.True);
            var retained = context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Single(row => row.Node == target);

            await context.Presentation.LoadLaterAsync();
            await items.RevealTurnAsync(target);
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.Rows, Does.Contain(retained));
            Assert.That(context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count(), Is.EqualTo(ChatPresentation.TurnBatchSize));
            AssertTurnNearTop(items, scroll, target);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task Navigation_WhenSteerArrivesDuringLatestJump_RespectsNewerUserIntent()
    {
        await using var context = CreateHistory(24);
        await using var replacement = CreateHistory(16);
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            var early = context.Data.SelectedTurns[2].UserNode;
            await items.RevealTurnAsync(early);
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.HasLaterTurns, Is.True);

            var delivered = await SteerNowAsync(context);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(context.Presentation.IsAtLatest, Is.True);
                Assert.That(context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Last().Node, Is.SameAs(delivered));
                Assert.That(context.Presentation.Rows.OfType<PendingSteerPresentationRow>(), Is.Empty);
                AssertAtBottom(scroll);
            }

            await items.RevealTurnAsync(early);
            await WaitForNavigationAsync(window, items);
            var interrupted = SteerNowAsync(context);
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            items.RaiseEvent(new PointerWheelEventArgs(
                items, pointer, window, new Point(250, 300), 0, new PointerPointProperties(), KeyModifiers.None, new Vector(0, 1)));
            await interrupted;
            Assert.That(context.Presentation.HasLaterTurns, Is.True);

            await replacement.Presentation.RevealAsync(replacement.Data.SelectedTurns[2].UserNode, null);
            var previous = SteerNowAsync(context);
            items.ChatContext = replacement;
            await previous;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(replacement.Presentation.HasLaterTurns, Is.True);
                Assert.That(items.ItemsView.Cast<ChatPresentationRow>(), Is.EqualTo(replacement.Presentation.Rows));
            }

            items.ChatContext = context;
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.HasLaterTurns, Is.True);
        }
        finally
        {
            window.Close();
        }

        async Task<ChatMessageNode> SteerNowAsync(ChatContext chat)
        {
            var queue = chat.PendingInputs;
            var item = queue.Enqueue(new UserChatMessage("Change direction", []), ChatInputDeliveryMode.Queue, null);
            Assert.That(queue.TrySteer(item.Id), Is.True);

            // Keep the dispatcher on this input until the root has advanced the branch,
            // before the tail can publish or the caller can supersede the jump.
            var jump = items.ShowLatestCommand.ExecuteAsync(null);
            Assert.That(jump.IsCompleted, Is.False);
            var delivered = chat.DispatchAsync(() =>
            {
                Assert.That(queue.TryTakeSteer(item), Is.True);
                return chat.Data.Append(item.Message);
            }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

            await jump;
            await WaitForNavigationAsync(window, items);
            return delivered;
        }
    }

    private static async Task Navigation_WhenEdgeLoadIsSuperseded_DoesNotRestoreOldDirection()
    {
        await using var context = CreateHistory(32);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            window.MouseWheel(new Point(200, 250), new Vector(0, 1));
            SettleLayout(window);
            scroll.Offset = default;
            SettleLayout(window);
            window.MouseWheel(new Point(200, 250), new Vector(0, 1));
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            await items.RevealTurnAsync(context.Data.SelectedTurns[12].UserNode);
            await WaitForNavigationAsync(window, items);
            var rows = context.Presentation.Rows.ToArray();
            var offset = scroll.Offset;
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            SettleLayout(window);
            Assert.That(context.Presentation.Rows, Is.EqualTo(rows));
            Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.5));
            Assert.That(rows.OfType<ChatMessagePresentationRow>().Count(), Is.EqualTo(ChatPresentation.TurnBatchSize));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task SearchNavigation_WhenSurfaceUpdatesAfterUserScroll_DoesNotRecenter()
    {
        await using var context = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        var manager = Substitute.For<IChatContextManager>();
        manager.Current.Returns(context);
        using var search = new ChatTextSearchViewModel(manager) { Query = "Saved answer 12" };
        var items = new ChatMessageItemsControl { ChatContext = context, TextSearch = search };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            search.OpenSearchCommand.Execute(null);
            await WaitForViewportAsync(window, () => !search.IsBusy && search.HasMatches);
            await WaitForNavigationAsync(window, items);
            var match = search.GetCurrentMatch() ?? throw new AssertionException("Expected a search match.");
            var row = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Single(candidate => candidate.TextSpan == match.Span);
            Assert.That(items.TextSearchSurfaceRegistry.TryGet(row, out var surface), Is.True);
            Assert.That(surface, Is.Not.Null);
            Assert.That(surface.TryGetMatchCenter(match.LocalIndex, scroll, out var center), Is.True);
            Assert.That(center.Y, Is.EqualTo(scroll.Viewport.Height / 2).Within(2));

            window.MouseWheel(new Point(250, 300), new Vector(0, -1));
            SettleLayout(window);
            var offset = scroll.Offset;
            items.TextSearchSurfaceRegistry.NotifyChanged(row);
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.5));

            var source = row.TextSpan.ContentMarkdownBuilder;
            var projection = new MarkdownTextProjector().Project(
                new ObservableStringBuilderSnapshot("prefix Saved answer 12", source.Version));
            search.AcceptRenderedProjection(row, source, projection);
            await WaitForViewportAsync(window, () => !search.IsBusy);
            Assert.That(search.GetCurrentMatch(), Is.Not.EqualTo(match));
            Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.5));

            await items.ShowLatestCommand.ExecuteAsync(null);
            await WaitForNavigationAsync(window, items);
            items.TextSearchSurfaceRegistry.NotifyChanged(row);
            SettleLayout(window);
            AssertAtBottom(scroll);
            AssertReadingTurn(items);
            Assert.That(context.Presentation.IsAtLatest, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task SearchNavigation_WhenResultsArriveAfterNewerIntent_DoesNotTakeBackViewport()
    {
        await using var context = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        var manager = Substitute.For<IChatContextManager>();
        manager.Current.Returns(context);
        using var search = new ChatTextSearchViewModel(manager) { Query = "Saved answer 2" };
        var items = new ChatMessageItemsControl { ChatContext = context, TextSearch = search };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            search.OpenSearchCommand.Execute(null);
            Assert.That(search.IsBusy, Is.True);
            await items.ShowLatestCommand.ExecuteAsync(null);
            await WaitForViewportAsync(window, () => !search.IsBusy);
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);

            search.Query = "Saved answer 3";
            Assert.That(search.IsBusy, Is.True);
            window.MouseWheel(new Point(250, 300), new Vector(0, 1));
            SettleLayout(window);
            var offset = scroll.Offset;
            await WaitForViewportAsync(window, () => !search.IsBusy);
            await WaitForNavigationAsync(window, items);
            Assert.That(scroll.Offset.Y, Is.EqualTo(offset.Y).Within(0.5));
            Assert.That(context.Presentation.IsAtLatest, Is.True);

            // A newer query can still navigate, including across suspension while matching.
            search.Query = "Saved answer 4";
            window.Hide();
            await WaitForViewportAsync(window, () => !search.IsBusy);
            items.CompactCurrentViewport();
            window.Show();
            await WaitForNavigationAsync(window, items);
            var match = search.GetCurrentMatch() ?? throw new AssertionException("Expected the resumed search match.");
            var row = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Single(candidate => candidate.TextSpan == match.Span);
            Assert.That(items.TextSearchSurfaceRegistry.TryGet(row, out var surface), Is.True);
            Assert.That(surface, Is.Not.Null);
            Assert.That(surface.TryGetMatchCenter(match.LocalIndex, scroll, out var center), Is.True);
            Assert.That(center.Y, Is.EqualTo(scroll.Viewport.Height / 2).Within(2));
        }
        finally
        {
            window.Close();
        }
    }

    private static Task HiddenWindow_WhenCompacted_RestoresVisibleReadingAnchor()
    {
        return VerifySuspendedReadingAsync(false);
    }

    private static Task MinimizedWindow_WhenCompacted_RestoresVisibleReadingAnchor()
    {
        return VerifySuspendedReadingAsync(true);
    }

    private static async Task VerifySuspendedReadingAsync(bool shouldMinimize)
    {
        await using var context = CreateHistory(32);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            await items.RevealTurnAsync(context.Data.SelectedTurns[12].UserNode);
            await WaitForNavigationAsync(window, items);
            await context.Presentation.LoadEarlierAsync();
            await context.Presentation.LoadLaterAsync();
            SettleLayout(window);
            var panel = items.ItemsPanelRoot as VariableHeightVirtualizingStackPanel ?? throw new AssertionException("Expected the virtualizing panel.");
            Assert.That(panel.TryGetViewportSnapshot(out var before), Is.True);
            var row = context.Presentation.Rows[before.AnchorIndex];
            var readingTurn = items.ReadingTurnNode;
            Assert.That(context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count(), Is.GreaterThan(ChatPresentation.TurnBatchSize));

            if (shouldMinimize)
            {
                window.WindowState = WindowState.Minimized;
            }
            else
            {
                window.Hide();
            }
            items.CompactCurrentViewport();
            Assert.That(context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count(), Is.EqualTo(ChatPresentation.TurnBatchSize));
            Assert.That(context.Presentation.Rows, Does.Contain(row));
            window.Width = 660;
            if (shouldMinimize)
            {
                window.WindowState = WindowState.Normal;
            }
            else
            {
                window.Show();
            }
            await WaitForNavigationAsync(window, items);
            Assert.That(panel.TryGetViewportSnapshot(out var after), Is.True);
            Assert.That(context.Presentation.Rows[after.AnchorIndex], Is.SameAs(row));
            Assert.That(after.OffsetWithinAnchor, Is.EqualTo(before.OffsetWithinAnchor).Within(2));
            Assert.That(items.ReadingTurnNode, Is.SameAs(readingTurn));
            SaveRender(window, "chatturn-restored-reading.png");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task HiddenWindow_WhenNavigationIsPending_ResumesTargetInsteadOfOldAnchor()
    {
        await using var context = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            var target = context.Data.SelectedTurns[2].UserNode;
            var navigating = items.RevealTurnAsync(target);
            window.Hide();
            await navigating;
            items.CompactCurrentViewport();
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertTurnNearTop(items, scroll, target);
            Assert.That(context.Presentation.HasLaterTurns, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task HiddenWindow_WhenReadingBranchIsRemoved_FallsBackToLatestAndKeepsNavigationUsable()
    {
        await using var context = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            await items.RevealTurnAsync(context.Data.SelectedTurns[12].UserNode);
            await WaitForNavigationAsync(window, items);
            window.Hide();
            context.Data.CreateBranchOn(context.Data.SelectedTurns[0].SelectedNodes[1], new AssistantChatMessage());
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            items.CompactCurrentViewport();
            window.Show();
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.IsAtLatest, Is.True);
            Assert.That(context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count(), Is.EqualTo(1));
            await items.RevealTurnAsync(context.Data.SelectedTurns[0].UserNode);
            await WaitForNavigationAsync(window, items);
            Assert.That(items.ReadingTurnNode, Is.SameAs(context.Data.SelectedTurns[0].UserNode));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task Navigation_WhenUserScrollsDuringPreparation_CancelsTheJump()
    {
        await using var context = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            var rows = context.Presentation.Rows.ToArray();
            var navigating = items.RevealTurnAsync(context.Data.SelectedTurns[2].UserNode);
            Assert.That(context.Presentation.IsWindowOperationActive, Is.True);
            // Headless MouseWheel drains dispatcher jobs before input, which can finish preparation first.
            using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            items.RaiseEvent(new PointerWheelEventArgs(
                items, pointer, window, new Point(250, 300), 0, new PointerPointProperties(), KeyModifiers.None, new Vector(0, 1)));
            await navigating;
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.Rows, Is.EqualTo(rows));
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task HiddenWindow_WhenTailStreamsOrContextChanges_ResumesOnlyTheCurrentTail()
    {
        await using var context = CreateHistory(16);
        await using var replacement = CreateHistory(24);
        await context.Presentation.PrepareInitialWindowAsync();
        await replacement.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            var output = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Last();
            window.Hide();
            output.TextSpan.ContentMarkdownBuilder.Append("\n\nMore output while the window is hidden.");
            await output.Markdown.PrepareAsync(CancellationToken.None);
            items.CompactCurrentViewport();
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);
            Assert.That(context.Presentation.Rows, Does.Contain(output));
            Assert.That(output.Markdown.DocumentUpdate?.Version, Is.EqualTo(output.TextSpan.ContentMarkdownBuilder.Version));

            var oldNavigation = items.RevealTurnAsync(context.Data.SelectedTurns[0].UserNode);
            window.Hide();
            items.ChatContext = replacement;
            await oldNavigation;
            items.CompactCurrentViewport();
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);
            Assert.That(items.ItemsView.Cast<ChatPresentationRow>(), Is.EqualTo(replacement.Presentation.Rows));
            Assert.That(replacement.Presentation.IsAtLatest, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task TailFollowing_WhenEqualHeightReflowOccurs_KeepsFollowingUntilUpwardInput()
    {
        await using var context = CreateHistory(12);
        var activeAssistant = new AssistantChatMessage { IsBusy = true };
        var activeSpan = new AssistantChatMessageTextSpan("## Active reply\n\nLine 1\n\nLine 2\n");
        var tool = new FunctionCallChatMessage(TablerIconKind.Database, new DirectLocaleKey("Inspect index")) { IsBusy = true };
        tool.DisplaySink.AppendProgress(new DirectLocaleKey("Scanning entries"));
        tool.DisplaySink.AppendText("Entry 1: ok\nEntry 2: ok\nEntry 3: ok\nEntry 4: ok");
        activeAssistant.AddSpan(activeSpan);
        activeAssistant.AddSpan(new AssistantChatMessageFunctionCallSpan(tool));
        context.Data.StartTurn(new UserChatMessage("Stream a reply", []));
        context.Data.Append(activeAssistant);
        await context.Presentation.PrepareInitialWindowAsync();
        var output = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Last();
        var group = context.Presentation.Rows.OfType<ActivityGroupPresentationRow>().Last();
        group.Items.OfType<FunctionCallActivityItemPresentationRow>().Single().IsExpanded = true;
        group.IsExpanded = false;

        var header = new Border { Height = 240 };
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer
        {
            Content = new StackPanel
            {
                Children = { header, items }
            }
        };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);

            // Measure the exact height delta produced by expanding the last row, then collapse it again.
            group.IsExpanded = false;
            SettleLayout(window);
            var collapsedExtent = scroll.Extent.Height;
            group.IsExpanded = true;
            SettleLayout(window);
            var delta = scroll.Extent.Height - collapsedExtent;
            Assert.That(delta, Is.GreaterThan(20));

            group.IsExpanded = false;
            SettleLayout(window);
            AssertAtBottom(scroll);

            // Shorten content above by delta and grow the last row by the exact same amount in one layout pass.
            var beforeExtent = scroll.Extent.Height;
            var beforeOffset = scroll.Offset.Y;
            header.Height -= delta;
            group.IsExpanded = true;
            SettleLayout(window);

            // Total extent stayed equal and the viewport remains at the bottom, even after an anchor shift.
            Assert.That(scroll.Extent.Height, Is.EqualTo(beforeExtent).Within(1));
            Assert.That(scroll.Offset.Y, Is.LessThan(beforeOffset + 1));
            AssertAtBottom(scroll);

            activeSpan.ContentMarkdownBuilder.Append("\n\nFurther streamed output after equal-height reflow.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            // Real upward wheel input pauses tail following even when subsequent reflow touches bottom.
            window.MouseWheel(new Point(250, 300), new Vector(0, 1));
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y));

            activeSpan.ContentMarkdownBuilder.Append("\n\nOutput while user reads history.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));

            // Reflowing geometry back down without user input must not silently resume following.
            window.Height = 1100;
            SettleLayout(window);
            activeSpan.ContentMarkdownBuilder.Append("\n\nMore output after non-input reflow.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            window.Height = 620;
            SettleLayout(window);
            activeSpan.ContentMarkdownBuilder.Append("\n\nEven more output that overflows again.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task TailFollowing_WhenDownwardInputTouchGestureOrScrollBarEndScrollAtBottom_KeepsFollowing()
    {
        await using var context = CreateHistory(12);
        var activeAssistant = new AssistantChatMessage { IsBusy = true };
        var activeSpan = new AssistantChatMessageTextSpan("## Active reply\n\nInitial text.");
        activeAssistant.AddSpan(activeSpan);
        context.Data.StartTurn(new UserChatMessage("Continue streaming", []));
        context.Data.Append(activeAssistant);
        await context.Presentation.PrepareInitialWindowAsync();
        var output = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Last();

        var innerScroll = new ScrollViewer
        {
            Height = 80,
            Content = new Border { Height = 300 }
        };
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
            Content = new StackPanel
            {
                Children = { items, innerScroll }
            }
        };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);

            // 1. Downward wheel while already at the bottom must keep following.
            window.MouseWheel(new Point(250, 300), new Vector(0, -1));
            SettleLayout(window);
            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after downward wheel at tail.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            // 2. Inner ScrollViewer consuming its own wheel must not break outer tail following.
            innerScroll.Offset = new Vector(0, 120);
            SettleLayout(window);
            var innerOrigin = innerScroll.TranslatePoint(new Point(40, 40), window)
                ?? throw new AssertionException("Expected the inner ScrollViewer inside the viewport.");
            window.MouseWheel(innerOrigin, new Vector(0, 1));
            SettleLayout(window);
            Assert.That(innerScroll.Offset.Y, Is.LessThan(120));
            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after inner ScrollViewer wheel.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            // 3. Real routed ScrollGestureEventArgs: leave tail upward, verify paused, then return downward to resume.
            var gestureSource = items.GetVisualDescendants().OfType<ChatPresentationRowPresenter>().Last();
            gestureSource.RaiseEvent(new ScrollGestureEventArgs(1, new Vector(0, -140)) { RoutedEvent = InputElement.ScrollGestureEvent });
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));

            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after upward touch gesture.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));

            gestureSource.RaiseEvent(new ScrollGestureEventArgs(2, new Vector(0, 5000)) { RoutedEvent = InputElement.ScrollGestureEvent });
            SettleLayout(window);
            AssertAtBottom(scroll);

            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after downward touch gesture returned to tail.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            // 4. Vertical ScrollBar drag back to maximum followed by EndScroll (same value) must resume and keep following.
            window.MouseWheel(new Point(250, 300), new Vector(0, 1));
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y));

            var scrollBar = scroll.GetVisualDescendants().OfType<ScrollBar>()
                .Single(bar => bar is { Orientation: Orientation.Vertical, IsEffectivelyVisible: true } &&
                               ReferenceEquals(bar.FindAncestorOfType<ScrollViewer>(), scroll));
            var thumb = scrollBar.GetVisualDescendants().OfType<Thumb>().FirstOrDefault(control => control.IsVisible)
                ?? throw new AssertionException("Expected a visible vertical ScrollBar thumb.");
            var thumbStart = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)
                ?? throw new AssertionException("Expected the thumb position inside the window.");
            var barBottom = scrollBar.TranslatePoint(new Point(scrollBar.Bounds.Width / 2, scrollBar.Bounds.Height - 2), window)
                ?? throw new AssertionException("Expected the ScrollBar bounds inside the window.");
            window.MouseDown(thumbStart, MouseButton.Left);
            window.MouseMove(barBottom);
            window.MouseUp(barBottom, MouseButton.Left);
            SettleLayout(window);
            AssertAtBottom(scroll);

            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after ScrollBar ThumbTrack + EndScroll.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            // 5. Keyboard PageUp pauses following; PageDown back to tail resumes following.
            scroll.Focus();
            scroll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageUp });
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));

            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after PageUp.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            Assert.That(scroll.Offset.Y, Is.LessThan(scroll.ScrollBarMaximum.Y - 10));

            for (var step = 0; step < 8 && scroll.Offset.Y < scroll.ScrollBarMaximum.Y - 0.5; step++)
            {
                scroll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown });
                SettleLayout(window);
            }
            AssertAtBottom(scroll);

            activeSpan.ContentMarkdownBuilder.Append("\n\nAppend after PageDown returned to tail.");
            await WaitForMarkdownAsync(output, activeSpan.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task TailFollowing_WhenNewUserTurnAppendsWithViewportGrowthAtBottom_StaysPinned()
    {
        await using var context = CreateHistory(10);
        await context.Presentation.PrepareInitialWindowAsync();

        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);
            AssertAtBottom(scroll);

            // Simulate user scrolling downward/releasing thumb while resting at the bottom after the prior turn.
            window.MouseWheel(new Point(250, 300), new Vector(0, -1));
            SettleLayout(window);
            AssertAtBottom(scroll);

            // Simulate composer collapsing slightly on submit while a multi-line user turn + streaming reply arrive.
            window.Height = 680;
            context.Data.StartTurn(new UserChatMessage("Line 1\nLine 2\nLine 3\nLine 4", []));
            var reply = new AssistantChatMessage { IsBusy = true };
            var span = new AssistantChatMessageTextSpan("## New turn reply\n\nFirst chunk.");
            reply.AddSpan(span);
            context.Data.Append(reply);
            Dispatcher.UIThread.RunJobs();
            var output = context.Presentation.Rows.OfType<AssistantTextOutputPresentationRow>().Last();
            await WaitForMarkdownAsync(output, span.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);

            span.ContentMarkdownBuilder.Append("\n\nSecond chunk.\n\nThird chunk with enough lines to exceed the initial slot height.\n\nFourth chunk.");
            await WaitForMarkdownAsync(output, span.ContentMarkdownBuilder.Version);
            SettleLayout(window);
            AssertAtBottom(scroll);
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task TailFollowing_WhenAtHistoryWindowEdge_LoadsLaterTurnsWithoutJumping()
    {
        await using var context = CreateHistory(32);
        await context.Presentation.PrepareInitialWindowAsync();
        var items = new ChatMessageItemsControl { ChatContext = context };
        var scroll = new ScrollViewer { Content = items };
        var window = CreateNavigationWindow(items, scroll);
        try
        {
            window.Show();
            await WaitForNavigationAsync(window, items);

            await items.RevealTurnAsync(context.Data.SelectedTurns[12].UserNode);
            await WaitForNavigationAsync(window, items);
            Assert.That(context.Presentation.HasLaterTurns, Is.True);
            var beforeCount = context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count();

            scroll.Focus();
            for (var step = 0; step < 12 && context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count() == beforeCount; step++)
            {
                scroll.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.PageDown });
                SettleLayout(window);
            }
            await WaitForViewportAsync(window, () =>
                context.Presentation.Rows.OfType<ChatMessagePresentationRow>().Count() > beforeCount);

            // Paging down one batch must not jump straight to the latest turn.
            Assert.That(context.Presentation.HasLaterTurns, Is.True);
            Assert.That(context.Presentation.IsAtLatest, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    private static Window CreateNavigationWindow(ChatMessageItemsControl items, ScrollViewer scroll)
    {
        var window = CreateWindow(scroll, 720, 620);
        items.SetViewportActive(false);
        window.PropertyChanged += (_, e) =>
        {
            if (e.Property == Window.IsVisibleProperty || e.Property == Window.WindowStateProperty)
            {
                items.SetViewportActive(window.IsVisible && window.WindowState != WindowState.Minimized);
            }
        };
        return window;
    }

    private static async Task WaitForNavigationAsync(Window window, ChatMessageItemsControl items)
    {
        var target = typeof(ChatMessageItemsControl).GetField("_navigationTarget", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new AssertionException("Expected the current navigation target.");
        await WaitForViewportAsync(window, () => target.GetValue(items) is null && items.ChatContext?.Presentation.IsWindowOperationActive != true);
    }

    private static async Task WaitForViewportAsync(Window window, Func<bool> isReady)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await Task.Delay(10);
            SettleLayout(window);
            if (isReady())
            {
                return;
            }
        }
        Assert.Fail("The viewport did not settle.");
    }

    private static void AssertTurnNearTop(ChatMessageItemsControl items, ScrollViewer scroll, ChatMessageNode node)
    {
        var row = items.ChatContext?.Presentation.Rows.OfType<ChatMessagePresentationRow>().Single(candidate => candidate.Node == node)
            ?? throw new AssertionException("Expected the target row.");
        var container = items.ContainerFromIndex(items.ItemsView.IndexOf(row)) ?? throw new AssertionException("Expected a realized target.");
        Assert.That(container.TranslatePoint(default, scroll)?.Y, Is.EqualTo(12).Within(2));
    }

    private static void AssertReadingTurn(ChatMessageItemsControl items)
    {
        var panel = items.ItemsPanelRoot as VariableHeightVirtualizingStackPanel ?? throw new AssertionException("Expected the virtualizing panel.");
        var presentation = items.ChatContext?.Presentation ?? throw new AssertionException("Expected a conversation.");
        Assert.That(panel.TryGetViewportSnapshot(out var snapshot), Is.True);
        var turn = presentation.GetUserTurnNode(presentation.Rows[snapshot.AnchorIndex]);
        Assert.That(turn, Is.Not.Null);
        Assert.That(items.ReadingTurnNode, Is.SameAs(turn));
    }
}
