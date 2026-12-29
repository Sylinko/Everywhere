using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Views;
using NSubstitute;
using ShadUI;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
[NonParallelizable]
public sealed class ChatInputResizeAndLayoutTests
{
    [AvaloniaTest]
    public void ConsentDecisionCard_WhenHeightConstrained_KeepsActionButtonsVisibleAndScrollsBody()
    {
        var tallContent = string.Join(Environment.NewLine, Enumerable.Range(1, 80).Select(i => $"line {i}: invoke-webrequest"));
        var card = new ConsentDecisionCard
        {
            Header = "About to run script",
            Content = new ChatPluginTextDisplayBlock(tallContent)
        };
        var host = new DockPanel
        {
            Width = 400,
            Height = 260,
            LastChildFill = true
        };
        host.Children.Add(card);

        var window = CreateThemedWindow(host, width: 400, height: 260);
        try
        {
            card.ApplyTemplate();
            window.UpdateLayout();

            var allowButton = card.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => Equals(b.Content, LocaleKey.ConsentDecision_AllowOnce.I18N()))
                ?? throw new AssertionException("AllowOnce button was not found in ConsentDecisionCard.");
            var denyButton = card.GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(b => Equals(b.Content, LocaleKey.ConsentDecision_Deny.I18N()))
                ?? throw new AssertionException("Deny button was not found in ConsentDecisionCard.");
            var bodyScrollViewer = card.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault(sv => sv.Content is ChatPluginDisplayBlockPresenter)
                ?? throw new AssertionException("Content ScrollViewer was not found in ConsentDecisionCard.");

            // Assert the bottom of the card's buttons has no extra phantom spacing when hidden siblings exist.
            var allowBounds = GetBoundsIn(allowButton, host);
            var denyBounds = GetBoundsIn(denyButton, host);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(allowBounds.Bottom, Is.LessThanOrEqualTo(host.Bounds.Height + 0.5d));
                Assert.That(denyBounds.Bottom, Is.LessThanOrEqualTo(host.Bounds.Height + 0.5d));
                Assert.That(bodyScrollViewer.Viewport.Height, Is.LessThan(bodyScrollViewer.Extent.Height));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ConsentDecisionCard_WhenSwitchingChatsDuringReview_IgnoresLateApprovalAndKeepsRequestsSeparate()
    {
        var decision = new TaskCompletionSource<ToolApprovalResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewToken = CancellationToken.None;
        var reviewer = Substitute.For<IConsentApprovalReviewHandler>();
        reviewer.ReviewOnceAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            // Simulate a response already in transit when the UI cancels its review.
            reviewToken = call.Arg<CancellationToken>();
            return decision.Task;
        });

        var first = new ChatPluginUserInterfaceConsentRequestItem(
            new DirectLocaleKey("First chat"),
            null,
            RequestConsentRememberMasks.All,
            null,
            reviewer,
            CancellationToken.None);
        var second = new ChatPluginUserInterfaceConsentRequestItem(
            new DirectLocaleKey("Second chat"),
            null,
            RequestConsentRememberMasks.AllowOnce,
            null,
            Substitute.For<IConsentApprovalReviewHandler>(),
            CancellationToken.None);
        var host = new ChatPluginUserInterfaceHost { ItemsSource = [first] };
        var window = CreateThemedWindow(host, width: 600, height: 400);
        try
        {
            var firstCard = host.GetVisualDescendants().OfType<ConsentDecisionCard>().Single();
            firstCard.Reason = "First chat only";
            var review = firstCard.ReviewOnceCommand.ExecuteAsync(null);

            host.ItemsSource = [first];
            window.UpdateLayout();
            Assert.That(firstCard.IsReviewing, Is.True);
            Assert.That(reviewToken.IsCancellationRequested, Is.False);

            host.ItemsSource = [second];
            window.UpdateLayout();
            var secondCard = host.GetVisualDescendants().OfType<ConsentDecisionCard>().Single();
            var rememberButton = secondCard.GetVisualDescendants()
                .OfType<Button>()
                .Single(button => button.Classes.Contains("Primary") && button.Flyout is not null);
            decision.SetResult(ToolApprovalResult.Allow("Reviewed first chat"));
            await review;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(reviewToken.IsCancellationRequested, Is.True);
                Assert.That(first.Task.IsCompleted, Is.False);
                Assert.That(second.Task.IsCompleted, Is.False);
                Assert.That(secondCard.Reason, Is.Null.Or.Empty);
                Assert.That(rememberButton.IsVisible, Is.False);
                Assert.That(secondCard.IsReviewing, Is.False);
            }

            secondCard.SubmitCommand.Execute(ConsentDecisionKind.AllowOnce);
            Assert.That(second.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(first.Task.IsCompleted, Is.False);

            host.ItemsSource = [first];
            window.UpdateLayout();
            var restoredCard = host.GetVisualDescendants().OfType<ConsentDecisionCard>().Single();
            await restoredCard.ReviewOnceCommand.ExecuteAsync(null);
            Assert.That(first.Task.IsCompletedSuccessfully, Is.True);
            Assert.That(await first.Task, Is.EqualTo(ConsentDecision.AllowOnce));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(500d)]
    [TestCase(256d)]
    public void ChatMessageRootPanel_WithTallConsentCard_KeepsChatInputAreaWithinBounds(double rootHeight)
    {
        var tallContent = string.Join(Environment.NewLine, Enumerable.Range(1, 80).Select(i => $"script line {i}"));
        var consentItem = new ChatPluginUserInterfaceConsentRequestItem(
            new DynamicLocaleKey("About to run script"),
            new ChatPluginTextDisplayBlock(tallContent),
            RequestConsentRememberMasks.All,
            customOptions: null,
            reviewHandler: null,
            CancellationToken.None);

        var (root, inputPanel, composerBorder, pluginHost, inputArea) = BuildChatPanelLayout(items: [consentItem]);
        var window = CreateThemedWindow(root, width: 400, height: rootHeight);
        try
        {
            window.UpdateLayout();

            var inputAreaBounds = GetBoundsIn(inputArea, root);
            var composerBounds = GetBoundsIn(composerBorder, root);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(inputAreaBounds.Height, Is.GreaterThan(40d));
                Assert.That(inputAreaBounds.Bottom, Is.LessThanOrEqualTo(root.Bounds.Height + 0.5d));
                Assert.That(composerBounds.Bottom, Is.LessThanOrEqualTo(root.Bounds.Height + 0.5d));
                Assert.That(pluginHost.Bounds.Top, Is.GreaterThanOrEqualTo(0d));
            }

            // Hide optional sections and verify DockPanel VerticalSpacing does not add phantom padding above the composer.
            pluginHost.ItemsSource = null;
            pluginHost.IsVisible = false;
            window.UpdateLayout();

            var collapsedInputPanelHeight = inputPanel.Bounds.Height;
            Assert.That(
                collapsedInputPanelHeight,
                Is.EqualTo(composerBorder.Bounds.Height).Within(1d),
                "Hidden siblings in InputPanel must not introduce phantom VerticalSpacing.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ChatInputArea_ResizeThumb_SubThresholdMoveDoesNotSetManualHeight()
    {
        var (window, inputArea, thumb) = CreateResizableInputWindow();
        try
        {
            var thumbCenter = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2d, thumb.Bounds.Height / 2d), window)
                ?? throw new AssertionException("Could not translate resize thumb center to window coordinates.");

            // Sub-threshold drag (< 3px) must not lock the editor into manual height mode.
            window.MouseDown(thumbCenter, MouseButton.Left);
            window.MouseMove(new Point(thumbCenter.X, thumbCenter.Y - 2d));
            window.MouseUp(new Point(thumbCenter.X, thumbCenter.Y - 2d), MouseButton.Left);
            window.UpdateLayout();

            Assert.That(inputArea.PreferredEditorHeight, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ChatInputArea_ResizeThumb_DragUpAndDoubleClick_UpdatesAndResetsHeight()
    {
        var (window, inputArea, thumb) = CreateResizableInputWindow();
        try
        {
            var thumbCenter = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2d, thumb.Bounds.Height / 2d), window)
                ?? throw new AssertionException("Could not translate resize thumb center to window coordinates.");
            var initialEditorHeight = inputArea.ActualEditorHeight;

            // Dragging upward beyond the threshold sets a manual PreferredEditorHeight.
            window.MouseDown(thumbCenter, MouseButton.Left);
            var dragTarget = new Point(thumbCenter.X, thumbCenter.Y - 40d);
            window.MouseMove(dragTarget);
            window.MouseUp(dragTarget, MouseButton.Left);
            window.UpdateLayout();
            Assert.That(inputArea.PreferredEditorHeight, Is.GreaterThan(initialEditorHeight + 20d));

            // Recompute thumb position after the editor grew, then double-click to reset back to auto height.
            var grownThumbCenter = thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2d, thumb.Bounds.Height / 2d), window)
                ?? throw new AssertionException("Could not translate grown resize thumb center to window coordinates.");
            window.MouseDown(grownThumbCenter, MouseButton.Left);
            window.MouseUp(grownThumbCenter, MouseButton.Left);
            window.MouseDown(grownThumbCenter, MouseButton.Left);
            window.MouseUp(grownThumbCenter, MouseButton.Left);
            window.UpdateLayout();
            Assert.That(inputArea.PreferredEditorHeight, Is.Null);
        }
        finally
        {
            window.Close();
        }
    }

    private static (Window Window, ChatInputArea InputArea, Thumb Thumb) CreateResizableInputWindow()
    {
        var inputArea = new ChatInputArea
        {
            IsHeightResizable = true,
            Padding = new Thickness(10, 10, 10, 0),
            MaxEditorHeight = 200d,
            PlaceholderText = "Type a message..."
        };
        var root = new DockPanel
        {
            LastChildFill = true
        };
        DockPanel.SetDock(inputArea, Dock.Bottom);
        root.Children.Add(inputArea);
        root.Children.Add(new Border());

        var window = CreateThemedWindow(root, width: 400, height: 400);
        inputArea.ApplyTemplate();
        window.UpdateLayout();

        var thumb = inputArea.GetTemplateDescendants().OfType<Thumb>().FirstOrDefault(t => t.Name == "PART_ResizeThumb")
            ?? throw new AssertionException("PART_ResizeThumb was not found in ChatInputArea template.");
        return (window, inputArea, thumb);
    }

    private static (
        DockPanel Root,
        DockPanel InputPanel,
        SmoothBorder ComposerBorder,
        ChatPluginUserInterfaceHost PluginHost,
        ChatInputArea InputArea) BuildChatPanelLayout(IList<ChatPluginUserInterfaceItem> items)
    {
        var inputArea = new ChatInputArea
        {
            IsHeightResizable = true,
            Padding = new Thickness(10, 10, 10, 0),
            PlaceholderText = "Continue..."
        };
        DockPanel.SetDock(inputArea, Dock.Bottom);

        var composerInner = new DockPanel { LastChildFill = true };
        composerInner.Children.Add(inputArea);
        composerInner.Children.Add(
            new ScrollViewer
            {
                MaxHeight = 160,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new StackPanel()
            });

        var composerBorder = new SmoothBorder
        {
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            CornerRadius = new CornerRadius(16),
            Child = composerInner
        };
        DockPanel.SetDock(composerBorder, Dock.Bottom);

        var pluginHost = new ChatPluginUserInterfaceHost
        {
            ItemsSource = items,
            IsVisible = items.Count > 0,
            Margin = new Thickness(0, 0, 0, 8)
        };

        var inputPanel = new DockPanel
        {
            MaxWidth = 800,
            Margin = new Thickness(10),
            LastChildFill = true
        };
        DockPanel.SetDock(inputPanel, Dock.Bottom);
        inputPanel.Children.Add(composerBorder);
        inputPanel.Children.Add(pluginHost);

        var root = new DockPanel { LastChildFill = true };
        root.Children.Add(inputPanel);
        root.Children.Add(new Panel { Children = { new ScrollViewer() } });

        return (root, inputPanel, composerBorder, pluginHost, inputArea);
    }

    private static Window CreateThemedWindow(Control content, double width, double height)
    {
        var window = new Window
        {
            Width = width,
            Height = height
        };

        var application = Application.Current ?? throw new InvalidOperationException("The test application is not initialized.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        window.Styles.Add((IStyle)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Assets/AvaloniaEditStyles.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Assets/Resources.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatAttachmentItemsControl.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatTextEditor.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatInputArea.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatPluginDisplayBlockPresenter.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ConsentDecisionCard.axaml")));
        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Views/Chat/ChatPluginUserInterfaceHost.axaml")));

        window.Content = content;
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static Rect GetBoundsIn(Visual target, Visual ancestor)
    {
        var topLeft = target.TranslatePoint(new Point(0, 0), ancestor)
            ?? throw new AssertionException($"Could not translate {target.GetType().Name} to {ancestor.GetType().Name}.");
        return new Rect(topLeft, target.Bounds.Size);
    }
}
