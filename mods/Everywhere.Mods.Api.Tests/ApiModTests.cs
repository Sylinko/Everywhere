using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using DynamicData.Binding;
using Everywhere.Chat;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Interactions;
using Everywhere.Interop;
using Everywhere.Modding;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Testing;
using Everywhere.Views;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using ShadUI;

namespace Everywhere.Mods.Api.Tests;

/// <summary>
/// Exercises <see cref="ChatWindow"/> responsive morphology, auto-cloak suppression,
/// and the staged <c>everywhere.api</c> built-in mod inside <see cref="ModTestHost"/>,
/// including dependent consumer compilation, all four reversible slot levels, lazy side panels,
/// companion projection, and full collectible hot unload.
/// </summary>
[NonParallelizable]
public sealed class ApiModTests
{
    private const string ApiModId = "everywhere.api";
    private const string ConsumerModId = "api.consumer";
    private const string HighOverrideModId = "api.high.override";

    /// <summary>
    /// Verifies width-driven <see cref="ChatWindowMorphology"/> transitions (with hysteresis),
    /// zero reparenting of <c>ChatMessages</c> and <c>ChatInputArea</c>, native caption icons,
    /// and pure two-state <see cref="ChatWindow.IsWindowPinned"/> topmost toggling.
    /// </summary>
    [EverywhereModTest]
    public async Task ChatWindowMorphology_ResizeAcrossThresholdAndTwoStateTopmostPin_TransitionsWithoutReparentingAndPreservesPin()
    {
        var host = ModTestHost.Current;
        var chatWindow = host.Services.GetRequiredService<ChatWindow>();
        var observedMorphologies = new List<ChatWindowMorphology>();

        void HandleMorphologyChanged(object? sender, ChatWindowMorphology morphology) =>
            observedMorphologies.Add(morphology);

        chatWindow.MorphologyChanged += HandleMorphologyChanged;
        chatWindow.Show();
        try
        {
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            var chatMessages = chatWindow.FindControl<ChatMessageItemsControl>("ChatMessages")!;
            var chatInputArea = chatWindow.FindControl<ChatInputArea>("ChatInputArea")!;
            var leftDrawer = chatWindow.FindControl<Drawer>("LeftSidebarDrawer")!;
            var rightDrawer = chatWindow.FindControl<Drawer>("RightSidebarDrawer")!;

            var messagesParentBefore = chatMessages.GetVisualParent();
            var inputParentBefore = chatInputArea.GetVisualParent();
            Assert.That(messagesParentBefore, Is.Not.Null);
            Assert.That(inputParentBefore, Is.Not.Null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Compact));
                Assert.That(chatWindow.Classes.Contains(":compact"), Is.True);
                Assert.That(chatWindow.Classes.Contains(":expanded"), Is.False);
                Assert.That(leftDrawer.Placement, Is.EqualTo(ShadUI.DrawerPlacement.Left));
                Assert.That(leftDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Overlay));
                Assert.That(rightDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Overlay));
            }

            // Opening the full-height sidebar in Compact mode floats an Overlay drawer without moving the window frame or crossing into Expanded morphology.
            chatWindow.SizeToContent = SizeToContent.Manual;
            chatWindow.Position = new PixelPoint(500, 120);
            chatWindow.Width = 500d;
            chatWindow.Height = 600d;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            var persistentState = host.Services.GetRequiredService<PersistentState>();
            var historyButtonContainer = chatWindow.FindControl<Panel>("HistoryButtonContainer")!;
            var historyRootBorder = chatWindow.FindControl<SmoothBorder>("HistoryRootBorder")!;
            var leftSplitter = leftDrawer.GetVisualDescendants()
                .OfType<Thumb>()
                .Single(c => string.Equals(c.Name, "PART_Splitter", StringComparison.Ordinal) &&
                             ReferenceEquals(c.TemplatedParent, leftDrawer));
            var createNewChatButton = chatWindow.FindControl<Button>("CreateNewChatButton")!;
            var autoCloseBehavior = Interaction.GetBehaviors(leftDrawer)
                .OfType<AutoCloseOverlayDrawerBehavior>()
                .Single();
            var expectedLeftMargin = OperatingSystem.IsMacOS() ? 76d : 8d;

            Assert.That(historyButtonContainer.Margin.Left, Is.EqualTo(expectedLeftMargin).Within(0.5d));
            Assert.That(chatWindow.MinWidth, Is.EqualTo(ChatWindow.MinContentWidth).Within(0.5d));
            Assert.That(leftDrawer.OverlayTitleBarHeight, Is.EqualTo(44d));
            Assert.That(leftDrawer.AnimationDuration, Is.EqualTo(TimeSpan.FromMilliseconds(220)));

            // Headless does not run a live compositor render clock unless ticked manually;
            // disable animation duration here so layout state transitions settle synchronously.
            leftDrawer.AnimationDuration = TimeSpan.Zero;
            rightDrawer.AnimationDuration = TimeSpan.Zero;

            persistentState.IsChatWindowHistoryOpened = true;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Compact));
                Assert.That(chatWindow.Position.X, Is.EqualTo(500));
                Assert.That(chatWindow.Width, Is.EqualTo(500d).Within(1d));
                Assert.That(chatWindow.MinWidth, Is.EqualTo(ChatWindow.MinContentWidth).Within(0.5d));
                Assert.That(leftDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Overlay));
                Assert.That(leftDrawer.DrawerMaxWidth, Is.EqualTo(450d).Within(1d));
                Assert.That(leftSplitter.IsVisible, Is.True);
                Assert.That(historyButtonContainer.Margin.Left, Is.EqualTo(expectedLeftMargin).Within(0.5d));
                Assert.That(ReferenceEquals(chatMessages.GetVisualParent(), messagesParentBefore), Is.True);
                Assert.That(ReferenceEquals(chatInputArea.GetVisualParent(), inputParentBefore), Is.True);
            }

            // Responsive Overlay sizing preserves opposite-edge backdrop margin at 400px without mutating saved DrawerWidth,
            // and expands to 100% below OverlayFullWidthThreshold (hiding resize splitter while full-width forced).
            var savedDrawerWidth = persistentState.ChatWindowHistoryDrawerWidth;
            try
            {
                chatWindow.Width = 400d;
                persistentState.ChatWindowHistoryDrawerWidth = 420d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(leftDrawer.DrawerWidth, Is.EqualTo(420d).Within(0.5d));
                    Assert.That(historyRootBorder.Bounds.Width, Is.EqualTo(400d - leftDrawer.OverlayEdgeMargin).Within(1d));
                    Assert.That(leftSplitter.IsVisible, Is.True);
                }

                leftDrawer.OverlayFullWidthThreshold = 420d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(historyRootBorder.Bounds.Width, Is.EqualTo(400d).Within(1d));
                    Assert.That(leftSplitter.IsVisible, Is.False);
                }
            }
            finally
            {
                leftDrawer.OverlayFullWidthThreshold = 360d;
                persistentState.ChatWindowHistoryDrawerWidth = savedDrawerWidth;
                chatWindow.Width = 500d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
            }

            // AutoCloseOverlayDrawerBehavior: clicking CreateNewChatButton closes Overlay only when enabled.
            autoCloseBehavior.IsEnabled = false;
            createNewChatButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await host.DrainUIAsync();
            Assert.That(leftDrawer.IsOpened, Is.True);

            autoCloseBehavior.IsEnabled = true;
            createNewChatButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(leftDrawer.IsOpened, Is.False);
                Assert.That(persistentState.IsChatWindowHistoryOpened, Is.False);
                Assert.That(historyButtonContainer.Margin.Left, Is.EqualTo(expectedLeftMargin).Within(0.5d));
                Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Compact));
            }

            // Expand past 1080 DIPs.
            chatWindow.Width = 1120d;
            chatWindow.Height = 760d;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Expanded));
                Assert.That(observedMorphologies, Is.EqualTo(new[] { ChatWindowMorphology.Expanded }));
                Assert.That(chatWindow.Classes.Contains(":expanded"), Is.True);
                Assert.That(chatWindow.Classes.Contains(":compact"), Is.False);
                Assert.That(leftDrawer.Placement, Is.EqualTo(ShadUI.DrawerPlacement.Left));
                Assert.That(leftDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Inline));
                Assert.That(rightDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Inline));
                Assert.That(ReferenceEquals(chatMessages.GetVisualParent(), messagesParentBefore), Is.True);
                Assert.That(ReferenceEquals(chatInputArea.GetVisualParent(), inputParentBefore), Is.True);
            }

            // In Expanded mode, opening the sidebar docks Inline without moving the window frame, keeps MinWidth at 400,
            // and leaves the sidebar open when CreateNewChatButton is clicked.
            var expandedX = chatWindow.Position.X;
            persistentState.IsChatWindowHistoryOpened = true;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(leftDrawer.IsOpened, Is.True);
                Assert.That(leftSplitter.IsVisible, Is.True);
                Assert.That(chatWindow.Position.X, Is.EqualTo(expandedX));
                Assert.That(chatWindow.Width, Is.EqualTo(1120d).Within(1d));
                Assert.That(chatWindow.MinWidth, Is.EqualTo(ChatWindow.MinContentWidth).Within(0.5d));
                Assert.That(leftDrawer.DrawerMaxWidth, Is.EqualTo(450d).Within(1d));
                Assert.That(historyButtonContainer.Margin.Left, Is.EqualTo(expectedLeftMargin).Within(0.5d));
            }

            createNewChatButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await host.DrainUIAsync();
            Assert.That(leftDrawer.IsOpened, Is.True);

            persistentState.IsChatWindowHistoryOpened = false;
            await host.DrainUIAsync();

            // Hysteresis band (1080 - 24 = 1056): 1065 remains Expanded.
            chatWindow.Width = 1065d;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();
            Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Expanded));

            // Below 1056: collapses cleanly from Inline to Overlay without reparenting.
            chatWindow.Width = 1045d;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Compact));
                Assert.That(observedMorphologies, Is.EqualTo(new[] { ChatWindowMorphology.Expanded, ChatWindowMorphology.Compact }));
                Assert.That(leftDrawer.Placement, Is.EqualTo(ShadUI.DrawerPlacement.Left));
                Assert.That(leftDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Overlay));
                Assert.That(ReferenceEquals(chatMessages.GetVisualParent(), messagesParentBefore), Is.True);
                Assert.That(ReferenceEquals(chatInputArea.GetVisualParent(), inputParentBefore), Is.True);
            }

            // Maximized state hides PinWindowButton and suspends Topmost without mutating IsWindowPinned.
            var pinWindowButton = chatWindow.FindControl<ToggleButton>("PinWindowButton")!;
            var minimizeWindowButton = chatWindow.FindControl<Button>("MinimizeWindowButton")!;
            var maximizeWindowButton = chatWindow.FindControl<Button>("MaximizeWindowButton")!;
            var closeWindowButton = chatWindow.FindControl<Button>("CloseWindowButton")!;
            var maximizeIcon = chatWindow.FindControl<PathIcon>("MaximizeWindowIcon")!;
            var titleBarRightChromeSpacer = chatWindow.FindControl<Panel>("TitleBarRightChromeSpacer")!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(minimizeWindowButton.Content, Is.TypeOf<PathIcon>());
                Assert.That(closeWindowButton.Content, Is.TypeOf<PathIcon>());
                Assert.That(maximizeWindowButton.Content, Is.SameAs(maximizeIcon));
                Assert.That(maximizeIcon.Data, Is.SameAs(ShadUI.Icons.WindowMaximize));
                Assert.That(titleBarRightChromeSpacer.Width, Is.GreaterThan(0d));
            }

            chatWindow.IsWindowPinned = true;
            chatWindow.WindowState = WindowState.Maximized;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Classes.Contains(":maximized-chrome"), Is.True);
                Assert.That(pinWindowButton.IsVisible, Is.False);
                Assert.That(chatWindow.Topmost, Is.False);
                Assert.That(chatWindow.IsWindowPinned, Is.True);
                Assert.That(maximizeIcon.Data, Is.SameAs(ShadUI.Icons.WindowRestore));
            }

            chatWindow.WindowState = WindowState.Normal;
            await host.DrainUIAsync();
            chatWindow.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Classes.Contains(":maximized-chrome"), Is.False);
                Assert.That(pinWindowButton.IsVisible, Is.True);
                Assert.That(chatWindow.Topmost, Is.True);
                Assert.That(persistentState.IsChatWindowTopmost, Is.True);
                Assert.That(maximizeIcon.Data, Is.SameAs(ShadUI.Icons.WindowMaximize));
            }

            chatWindow.IsWindowPinned = false;
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(chatWindow.Topmost, Is.False);
                Assert.That(persistentState.IsChatWindowTopmost, Is.False);
            }
        }
        finally
        {
            var leftDrawer = chatWindow.FindControl<Drawer>("LeftSidebarDrawer");
            var rightDrawer = chatWindow.FindControl<Drawer>("RightSidebarDrawer");
            leftDrawer?.AnimationDuration = TimeSpan.FromMilliseconds(220);
            rightDrawer?.AnimationDuration = TimeSpan.FromMilliseconds(220);
            chatWindow.MorphologyChanged -= HandleMorphologyChanged;
            chatWindow.Hide();
        }
    }

    /// <summary>
    /// Verifies that <see cref="WindowPlacementAssist"/> preserves pre-maximize normal bounds across
    /// first-time maximization, restored maximized startup, and unmaximizing back to <see cref="WindowState.Normal"/>.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task WindowPlacementAssist_MaximizedStartup_PreservesAndRestoresNormalBounds()
    {
        var host = ModTestHost.Current;
        var storage = host.Services.GetRequiredService<IKeyValueStorage>();
        var windowHelper = host.Services.GetRequiredService<IWindowHelper>();
        const string key = "Test.WindowPlacement.Maximized";
        var storageKey = $"WindowPlacement.{key}";

        storage.Set<WindowPlacement?>(storageKey, null);

        var firstWindow = new Window
        {
            Position = new PixelPoint(160, 90),
            Width = 640d,
            Height = 480d,
            WindowStartupLocation = WindowStartupLocation.Manual
        };

        WindowPlacementAssist.Attach(firstWindow, storage, key, windowHelper: windowHelper);
        firstWindow.Show();
        try
        {
            await host.DrainUIAsync();
            firstWindow.UpdateLayout();

            // Simulate user resizing, then maximizing: stored bounds must keep 640x480 rather than maximized dimensions.
            firstWindow.WindowState = WindowState.Maximized;
            await host.DrainUIAsync();

            var savedOnMax = storage.Get<WindowPlacement?>(storageKey);
            Assert.That(savedOnMax, Is.Not.Null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(savedOnMax!.Value.WindowState, Is.EqualTo(WindowState.Maximized));
                Assert.That(savedOnMax.Value.Width, Is.EqualTo(640));
                Assert.That(savedOnMax.Value.Height, Is.EqualTo(480));
            }
        }
        finally
        {
            firstWindow.Close();
        }

        // Second session opens maximized from stored placement and restores to pre-maximize geometry when unmaximized.
        var restoredWindow = new Window();
        WindowPlacementAssist.Attach(restoredWindow, storage, key, windowHelper: windowHelper);
        restoredWindow.Show();
        try
        {
            await host.DrainUIAsync();
            Assert.That(restoredWindow.WindowState, Is.EqualTo(WindowState.Maximized));

            restoredWindow.WindowState = WindowState.Normal;
            await host.DrainUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(restoredWindow.WindowState, Is.EqualTo(WindowState.Normal));
                Assert.That(restoredWindow.Width, Is.EqualTo(640d).Within(1d));
                Assert.That(restoredWindow.Height, Is.EqualTo(480d).Within(1d));
            }
        }
        finally
        {
            restoredWindow.Close();
            storage.Set<WindowPlacement?>(storageKey, null);
        }
    }

    /// <summary>
    /// Verifies zero-extension hiding, TitleBar 3-zone isolation, Chrome-style <c>🧩</c> drawer
    /// pin toggling + persistence, and narrow-width right-to-left adaptive overflow.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task TitleBarZones_ExtensionDrawerPinningPersistenceAndNarrowOverflow_ManagesZonesAndProtectsTitleWidth()
    {
        var tempRoot = CreateTempDirectory("TitleBarZones");
        try
        {
            var host = ModTestHost.Current;
            var chatWindow = host.Services.GetRequiredService<ChatWindow>();
            chatWindow.Show();
            try
            {
                var apiStagePath = host.StagedModPaths.Single();
                var consumerDir = BuildConsumerMod(
                    tempRoot,
                    ConsumerModId,
                    apiStagePath,
                    TitleBarConsumerSource);

                var apiOnly = await host.ModManager.ImportLocalBatchAsync(
                    [new ModLocalImportItem(apiStagePath, ModLocalImportKind.Directory)]);
                Assert.That(apiOnly.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(apiOnly));
                await host.DrainUIAsync();

                var extensionsHost = chatWindow.FindControl<Panel>("TitleBarExtensionsHost")!;
                Assert.That(extensionsHost.IsVisible, Is.False, "0 extensions must keep TitleBarExtensionsHost hidden.");

                chatWindow.SizeToContent = SizeToContent.Manual;
                chatWindow.Width = 1120d;
                chatWindow.Height = 760d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var consumerLoaded = await host.ModManager.ImportLocalBatchAsync(
                    [new ModLocalImportItem(consumerDir, ModLocalImportKind.Directory)]);
                Assert.That(consumerLoaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(consumerLoaded));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var pinnedPanel = FindDescendantByName<StackPanel>(chatWindow, "PART_ApiTitleBarPinnedPanel");
                var drawerButton = FindDescendantByName<Button>(chatWindow, "PART_ApiExtensionsDrawerButton");
                var actionsPanel = chatWindow.FindControl<StackPanel>("TitleBarActionsPanel")!;
                var topRightChrome = chatWindow.FindControl<StackPanel>("TopRightChromeContainer")!;
                var pinWindowButton = chatWindow.FindControl<Control>("PinWindowButton")!;

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(extensionsHost.IsVisible, Is.True);
                    Assert.That(pinnedPanel.Children, Has.Count.EqualTo(3));
                    Assert.That(pinnedPanel.Children.All(static c => c.IsVisible), Is.True);
                    Assert.That(actionsPanel.Children, Has.Count.GreaterThanOrEqualTo(3));
                    Assert.That(topRightChrome.Children, Has.Count.EqualTo(5));
                    Assert.That(topRightChrome.Children.IndexOf(pinWindowButton), Is.EqualTo(0));
                }

                // Open Extension Drawer, verify 4 mod extension rows + built-in controls, and pin the unpinned extension.
                FlyoutBase.ShowAttachedFlyout(drawerButton);
                await host.DrainUIAsync();

                var drawerFlyout = FlyoutBase.GetAttachedFlyout(drawerButton) as Flyout;
                Assert.That(drawerFlyout, Is.Not.Null);
                var drawerPinToggles = FindVisualChildren<ToggleButton>(drawerFlyout!.Content)
                    .Where(static t => t.Classes.Contains("ApiExtensionPinToggle"))
                    .ToList();
                Assert.That(drawerPinToggles, Has.Count.EqualTo(4));
                Assert.That(drawerPinToggles.Select(static t => t.IsChecked is true), Is.EqualTo(new[] { true, true, true, false }));

                drawerPinToggles[3].IsChecked = true;
                drawerPinToggles[3].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                Assert.That(pinnedPanel.Children, Has.Count.EqualTo(4));

                // Also verify built-in window control unpinning keeps drawer active and hides the built-in control.
                var builtInPinToggles = FindVisualChildren<ToggleButton>(drawerFlyout.Content)
                    .Where(static t => t.Classes.Contains("ApiBuiltInPinToggle"))
                    .ToList();
                Assert.That(builtInPinToggles, Has.Count.GreaterThanOrEqualTo(2));
                var pinToggleRow = builtInPinToggles[1];
                pinToggleRow.IsChecked = false;
                pinToggleRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                Assert.That(pinWindowButton.IsVisible, Is.False);

                // Re-pin built-in PinWindowButton so overflow budget restores consistently.
                builtInPinToggles = FindVisualChildren<ToggleButton>(drawerFlyout.Content)
                    .Where(static t => t.Classes.Contains("ApiBuiltInPinToggle"))
                    .ToList();
                builtInPinToggles[1].IsChecked = true;
                builtInPinToggles[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
                Assert.That(pinWindowButton.IsVisible, Is.True);

                drawerFlyout.Hide();
                await host.DrainUIAsync();

                // Pin preference should be persisted in everywhere.api's settings storage.
                var apiSettingsPath = Path.Combine(host.GetModDataDirectory(ApiModId), "settings.json");
                var persistedJson = string.Empty;
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    if (File.Exists(apiSettingsPath))
                    {
                        persistedJson = await File.ReadAllTextAsync(apiSettingsPath);
                        if (persistedJson.Contains("api.consumer.ext.unpin3", StringComparison.Ordinal))
                        {
                            break;
                        }
                    }

                    await Task.Delay(50);
                }

                Assert.That(File.Exists(apiSettingsPath), Is.True);
                Assert.That(persistedJson, Does.Contain("api.consumer.ext.unpin3"));

                // Narrow window to 400 DIPs: excess pinned items overflow right-to-left protecting title width.
                chatWindow.Width = 400d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
                await host.DrainUIAsync();

                Assert.That(pinnedPanel.Children.Any(static c => !c.IsVisible), Is.True);

                // Re-widen to 1120 DIPs: overflowed pinned items restore automatically.
                chatWindow.Width = 1120d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
                await host.DrainUIAsync();

                Assert.That(pinnedPanel.Children.All(static c => c.IsVisible), Is.True);

                var disabledConsumer = await host.ModManager.SetEnabledAsync(ConsumerModId, isEnabled: false);
                var disabledApi = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(disabledConsumer.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(disabledConsumer));
                    Assert.That(disabledApi.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(disabledApi));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                }
            }
            finally
            {
                chatWindow.Hide();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Verifies all four reversible slot primitives (<c>Contribute</c>, <c>ContributeMenuItem</c>,
    /// <c>ContributeFlyoutSection</c>, priority-stacked <c>OverrideSlot</c>, and symmetric
    /// <c>DecorateSlot</c>) across Composer, Context-Usage Flyout, and Transcript Footer rows,
    /// while preserving underlying host bindings after override removal.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task SlotPrimitives_ContributeMenuFlyoutOverrideAndDecorate_AppliesPriorityStackAndPreservesBuiltInBindings()
    {
        var tempRoot = CreateTempDirectory("SlotPrimitives");
        try
        {
            var host = ModTestHost.Current;
            var chatWindow = host.Services.GetRequiredService<ChatWindow>();
            chatWindow.SizeToContent = SizeToContent.Manual;
            chatWindow.Width = 900d;
            chatWindow.Height = 680d;
            chatWindow.Show();
            try
            {
                var apiStagePath = host.StagedModPaths.Single();
                var baseConsumerDir = BuildConsumerMod(tempRoot, ConsumerModId, apiStagePath, SlotBaseConsumerSource);
                var highOverrideDir = BuildConsumerMod(tempRoot, HighOverrideModId, apiStagePath, SlotHighOverrideSource);

                var loaded = await host.ModManager.ImportLocalBatchAsync(
                [
                    new ModLocalImportItem(apiStagePath, ModLocalImportKind.Directory),
                    new ModLocalImportItem(baseConsumerDir, ModLocalImportKind.Directory)
                ]);
                Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var baseEventsPath = Path.Combine(host.GetModDataDirectory(ConsumerModId), "events.log");

                var leadingPanel = chatWindow.FindControl<DockPanel>("ComposerLeadingPanel")!;
                var approvalSelector = chatWindow.FindControl<Control>("ToolApprovalSelector")!;
                var trailingPanel = chatWindow.FindControl<StackPanel>("ComposerTrailingPanel")!;
                var contextUsageButton = chatWindow.FindControl<Button>("ContextUsageButton")!;
                var submitButton = chatWindow.FindControl<Control>("PART_PrimaryComposerSlot")!;
                var submitStopContainer = submitButton.Parent!;
                var attachmentsButton = chatWindow.FindControl<Button>("AddAttachmentButton")!;

                // 1. Contribute placement check (Leading Before(Approval), Trailing Before(Submit)).
                var leadingActionIndex = leadingPanel.Children
                    .Select((c, idx) => (c, idx))
                    .Single(static x => x.c.Tag as string == "slot.leading.item").idx;
                Assert.That(leadingActionIndex, Is.LessThan(leadingPanel.Children.IndexOf(approvalSelector)));

                var trailingActionIndex = trailingPanel.Children
                    .Select((c, idx) => (c, idx))
                    .Single(static x => x.c.Tag as string == "slot.trailing.item").idx;
                var submitContainerIndex = trailingPanel.Children.IndexOf((Control)submitStopContainer);
                Assert.That(trailingActionIndex, Is.LessThan(submitContainerIndex));

                // 2. ContributeMenuItem check in Attachments menu.
                var attachmentFlyout = (Flyout)attachmentsButton.Flyout!;
                var menuItemsControl = FindVisualChildren<ItemsControl>(attachmentFlyout.Content)
                    .Single(static c => c.Name == "AddAttachmentMenuItemsControl");
                var menuNames = menuItemsControl.Items.OfType<MenuItem>().Select(static m => m.Name).ToList();
                var screenshotIdx = menuNames.IndexOf("TakeScreenshotMenuItem");
                Assert.That(screenshotIdx, Is.GreaterThanOrEqualTo(0));
                Assert.That(menuNames[screenshotIdx + 1], Is.EqualTo("api.consumer.menu.capture"));

                // 3. ContributeFlyoutSection lazy creation & disposal on ContextUsage Flyout open/close.
                Assert.That(CountLogLines(baseEventsPath, "flyout:created"), Is.EqualTo(0));
                var usageFlyout = (Flyout)contextUsageButton.Flyout!;
                usageFlyout.ShowAt(trailingPanel);
                await host.DrainUIAsync();
                Assert.That(CountLogLines(baseEventsPath, "flyout:created"), Is.EqualTo(1));
                usageFlyout.Hide();
                await host.DrainUIAsync();
                Assert.That(CountLogLines(baseEventsPath, "flyout:disposed"), Is.EqualTo(1));

                // 4. Priority 5 OverrideSlot + DecorateSlot active on ContextUsageButton (replaced after initial attach).
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(contextUsageButton.IsVisible, Is.False, "Overridden built-in ContextUsageButton must be hidden via Animation binding.");
                    Assert.That(CountLogLines(baseEventsPath, "dec:attach"), Is.EqualTo(2));
                    Assert.That(CountLogLines(baseEventsPath, "dec:dispose"), Is.EqualTo(1));
                    Assert.That(trailingPanel.GetVisualDescendants().OfType<Control>().Any(static c => c.Tag as string == "ov5:decorated"), Is.True);
                }

                // 5. Push Priority 20 override: Priority 5 tears down cleanly, Priority 20 receives decorator symmetrically!
                var highLoaded = await host.ModManager.ImportLocalBatchAsync(
                    [new ModLocalImportItem(highOverrideDir, ModLocalImportKind.Directory)]);
                Assert.That(highLoaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(highLoaded));
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(CountLogLines(baseEventsPath, "dec:dispose"), Is.EqualTo(2));
                    Assert.That(CountLogLines(baseEventsPath, "dec:attach"), Is.EqualTo(3));
                    Assert.That(trailingPanel.GetVisualDescendants().OfType<Control>().Any(static c => c.Tag as string == "ov20:decorated"), Is.True);
                    Assert.That(trailingPanel.GetVisualDescendants().OfType<Control>().Any(static c => c.Tag as string == "ov5:decorated"), Is.False);
                }

                // 6. Transcript footer row check: add a turn so ChatMessages realizes ChatTurnFooterPanel.
                var contextManager = chatWindow.ViewModel.ChatContextManager;
                var data = contextManager.Current.Data;
                var userNode = data.StartTurn(data.RootNode, new UserChatMessage("Hello", []));
                var assistantMessage = new AssistantChatMessage { FinishedAt = DateTimeOffset.UtcNow };
                data.Append(userNode, assistantMessage);
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var footerPanels = chatWindow.GetVisualDescendants().OfType<ChatTurnFooterPanel>().ToList();
                Assert.That(footerPanels, Is.Not.Empty);
                Assert.That(
                    footerPanels[0].GetVisualDescendants().OfType<Control>().Any(static c => c.Tag as string == "slot.footer.item"),
                    Is.True);

                // Pop Priority 20 -> Priority 5 returns.
                var highDisabled = await host.ModManager.SetEnabledAsync(HighOverrideModId, isEnabled: false);
                Assert.That(highDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(highDisabled));
                await host.DrainUIAsync();

                Assert.That(trailingPanel.GetVisualDescendants().OfType<Control>().Any(static c => c.Tag as string == "ov5:decorated"), Is.True);

                // Pop Priority 5 / base mod -> built-in ContextUsageButton reappears with live HasMessages == true binding preserved!
                var baseDisabled = await host.ModManager.SetEnabledAsync(ConsumerModId, isEnabled: false);
                Assert.That(baseDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(baseDisabled));
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(contextManager.Current.Presentation.HasMessages, Is.True);
                    Assert.That(contextUsageButton.IsVisible, Is.True, "Built-in IsVisible MultiBinding must resume intact after override pops.");
                    Assert.That(CountLogLines(baseEventsPath, "dec:dispose"), Is.EqualTo(CountLogLines(baseEventsPath, "dec:attach")));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                }

                var apiDisabled = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
                Assert.That(apiDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(apiDisabled));
                Assert.That(host.ModManager.IsRestartRequired, Is.False);
            }
            finally
            {
                chatWindow.Hide();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task SubagentTab_WhenSwitchingChatsAndUnloadingApi_FollowsTheCurrentRootWithoutTakingFocus()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        window.Show();
        try
        {
            var manager = window.ViewModel.ChatContextManager;
            var drawer = window.FindControl<Drawer>("RightSidebarDrawer")!;
            var toggle = window.FindControl<ToggleButton>("RightSidebarToggleButton")!;
            var content = window.FindControl<Border>("RightSidebarContentHost")!;
            Assert.That(toggle.IsVisible, Is.False);

            var first = manager.CreateChat(isTemporary: true);
            AddSubagent(first, "Research");
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(toggle.IsVisible, Is.True);
                Assert.That(drawer.IsOpened, Is.False);
                Assert.That(content.Child, Is.Null);
            }

            var second = manager.CreateChat(isTemporary: true);
            await host.DrainUIAsync();
            Assert.That(toggle.IsVisible, Is.False);

            var review = AddSubagent(second, "Review");
            await host.DrainUIAsync();
            Assert.That(window.RightSidebar.Tabs, Is.Empty);
            window.OpenSubagent(review);
            await host.DrainUIAsync();
            var sidebar = content.Child as ChatSubagentSidebar ?? throw new AssertionException("The subagent tab did not open.");
            Assert.That(sidebar.ChatContext, Is.SameAs(second));

            manager.CurrentMetadata = first.Data.Metadata;
            await manager.WhenValueChanged(owner => owner.Current)
                .FirstAsync(current => ReferenceEquals(current, first))
                .Timeout(TimeSpan.FromSeconds(5))
                .ToTask();
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(content.Child, Is.SameAs(sidebar));
                Assert.That(sidebar.ChatContext, Is.SameAs(first));
            }

            // The window owns the tab even if the extension API is loaded or removed mid-conversation.
            var loaded = await host.ModManager.ImportLocalBatchAsync(
            [
                new ModLocalImportItem(host.StagedModPaths.Single(), ModLocalImportKind.Directory)
            ]);
            await host.DrainUIAsync();
            Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));
            Assert.That(content.Child, Is.SameAs(sidebar));
            Assert.That(window.RightSidebar.Tabs.Count(), Is.EqualTo(1));

            var disabled = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(disabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(disabled));
                Assert.That(host.ModManager.IsRestartRequired, Is.False);
                Assert.That(content.Child, Is.SameAs(sidebar));
                Assert.That(drawer.IsOpened, Is.True);
                Assert.That(toggle.IsVisible, Is.True);
            }

            manager.CreateChat(isTemporary: true);
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(content.Child, Is.Null);
                Assert.That(drawer.IsOpened, Is.False);
                Assert.That(toggle.IsVisible, Is.False);
            }
        }
        finally
        {
            window.Hide();
        }
    }

    [EverywhereModTest(AutoLoadStagedMods = false)]
    public void RightSidebar_WhenViewFactoryThrows_RemovesUnownedTabAndAllowsRetry()
    {
        var window = ModTestHost.Current.Services.GetRequiredService<ChatWindow>();
        var sidebar = window.RightSidebar;
        using var working = sidebar.OpenTab(new ChatRightSidebarTab(
            "test.working",
            new DirectLocaleKey("Working"),
            () => (new TextBlock(), null)));
        var failed = new ChatRightSidebarTab(
            "test.retry",
            new DirectLocaleKey("Retry"),
            () => throw new InvalidOperationException("View creation failed."),
            IsClosable: false);

        Assert.Throws<InvalidOperationException>(() => sidebar.OpenTab(failed));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sidebar.Tabs.Select(tab => tab.Id), Is.EqualTo(new[] { "test.working" }));
            Assert.That(sidebar.ActiveTabId, Is.EqualTo("test.working"));
        }

        var replacement = new TextBlock();
        using var retry = sidebar.OpenTab(failed with { CreateView = () => (replacement, null) });
        Assert.That(window.FindControl<Border>("RightSidebarContentHost")?.Child, Is.SameAs(replacement));
    }

    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task SubagentTab_WhenClosed_RestoresOnlyOnExplicitNavigation()
    {
        var host = ModTestHost.Current;
        var window = host.Services.GetRequiredService<ChatWindow>();
        window.Show();
        try
        {
            var manager = window.ViewModel.ChatContextManager;
            var root = manager.CreateChat(isTemporary: true);
            var toggle = window.FindControl<ToggleButton>("RightSidebarToggleButton")!;
            var content = window.FindControl<Border>("RightSidebarContentHost")!;
            var add = window.FindControl<Button>("RightSidebarNewTabButton")!;
            var sidebar = window.RightSidebar;
            window.FindControl<Drawer>("RightSidebarDrawer")!.AnimationDuration = TimeSpan.Zero;
            AddSubagent(root, "Research");
            await host.DrainUIAsync();
            window.SizeToContent = SizeToContent.Manual;
            window.Width = 1160;
            window.Height = 690;
            await host.DrainUIAsync();
            Assert.That(sidebar.Tabs, Is.Empty);

            await ClickAsync(toggle);
            var start = sidebar.Tabs.Single();
            Assert.That(start.IsClosable, Is.True);
            await ClickAsync(add);
            Assert.That(sidebar.Tabs.Single().Id, Is.EqualTo(start.Id));
            await ClickAsync(TemplateButton());
            var tab = sidebar.Tabs.Single();
            Assert.That(tab.Id, Is.Not.EqualTo(start.Id));
            Assert.That(content.Child, Is.TypeOf<ChatSubagentSidebar>());
            Assert.That(sidebar.CloseTab(tab.Id), Is.True);
            var common = root.Data.SelectedNodes[^1];
            var otherId = AddSubagent(root, "Review");
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sidebar.Tabs, Is.Empty);
                Assert.That(sidebar.IsOpened, Is.False);
                Assert.That(content.Child, Is.Null);
                Assert.That(toggle.IsVisible, Is.True);
            }

            await ClickAsync(toggle);
            Assert.That(sidebar.Tabs.Single().Id, Is.EqualTo(start.Id));
            await ClickAsync(TemplateButton());
            Assert.That(content.Child, Is.TypeOf<ChatSubagentSidebar>());

            using var inspector = sidebar.OpenTab(new ChatRightSidebarTab(
                "test.inspector",
                new DirectLocaleKey("Inspector"),
                () => (new TextBlock(), null)));
            Assert.That(sidebar.CloseTab(tab.Id), Is.True);
            Assert.That(await root.SelectChildAsync(common, null), Is.True);
            window.OpenSubagent(otherId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sidebar.ActiveTabId, Is.EqualTo("test.inspector"));
                Assert.That(sidebar.Tabs.Count(), Is.EqualTo(1));
            }

            await ClickAsync(add);
            Assert.That(sidebar.ActiveTabId, Is.EqualTo(start.Id));
            await ClickAsync(TemplateButton());
            Assert.That(sidebar.ActiveTabId, Is.EqualTo(tab.Id));
            Assert.That(content.Child, Is.TypeOf<ChatSubagentSidebar>());

            // Selecting an already open singleton consumes the start page, not the existing tab.
            await ClickAsync(add);
            await ClickAsync(TemplateButton());
            Assert.That(sidebar.Tabs.Select(item => item.Id), Is.EquivalentTo(new[] { "test.inspector", tab.Id }));

            manager.CreateChat(isTemporary: true);
            await host.DrainUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(sidebar.ActiveTabId, Is.EqualTo("test.inspector"));
                Assert.That(sidebar.Tabs.Count(), Is.EqualTo(1));
                Assert.That(add.IsVisible, Is.False);
            }

            Button TemplateButton()
            {
                return content.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is ChatRightSidebarTemplate);
            }

            // Exercise the actual hit targets. The old flyout contained items that were
            // never realized, which a direct invocation of the menu item failed to detect.
            async Task ClickAsync(Button button)
            {
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var center = new Point(button.Bounds.Width / 2, button.Bounds.Height / 2);
                var point = button.TranslatePoint(center, window) ?? throw new AssertionException("Missing sidebar button.");
                window.MouseMove(point);
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await host.DrainUIAsync();
                window.UpdateLayout();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
        }
        finally
        {
            window.Hide();
        }
    }

    /// <summary>
    /// Verifies lazy visual-tree instantiation &amp; disposal of <c>inspector.right</c> and
    /// <c>sidebar.left</c> panels plus live companion <c>IChatSurfaceProjector.MountZone</c> projection.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task SidePanelsAndProjector_LazyInspectorAndCapsuleProjection_InstantiatesLazilyAndUpdatesLive()
    {
        var tempRoot = CreateTempDirectory("SidePanelsProjector");
        try
        {
            var host = ModTestHost.Current;
            var chatWindow = host.Services.GetRequiredService<ChatWindow>();
            chatWindow.SizeToContent = SizeToContent.Manual;
            chatWindow.Width = 500d;
            chatWindow.Height = 600d;
            chatWindow.Show();
            try
            {
                var apiStagePath = host.StagedModPaths.Single();
                var consumerDir = BuildConsumerMod(tempRoot, ConsumerModId, apiStagePath, SidePanelProjectorConsumerSource);

                var loaded = await host.ModManager.ImportLocalBatchAsync(
                [
                    new ModLocalImportItem(apiStagePath, ModLocalImportKind.Directory),
                    new ModLocalImportItem(consumerDir, ModLocalImportKind.Directory)
                ]);
                Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));
                await host.DrainUIAsync();

                var eventsPath = Path.Combine(host.GetModDataDirectory(ConsumerModId), "events.log");
                var rightDrawer = chatWindow.FindControl<Drawer>("RightSidebarDrawer")!;
                var leftDrawer = chatWindow.FindControl<Drawer>("LeftSidebarDrawer")!;
                var leftHeaderHost = chatWindow.FindControl<Border>("LeftSidebarHeaderHost")!;
                var rightTabsPanel = chatWindow.FindControl<StackPanel>("RightSidebarTabsPanel")!;
                var rightNewTabButton = chatWindow.FindControl<Button>("RightSidebarNewTabButton")!;
                var titleBarRightChromeSpacer = chatWindow.FindControl<Panel>("TitleBarRightChromeSpacer")!;
                var rightChromeSpacer = chatWindow.FindControl<Panel>("RightSidebarRightChromeSpacer")!;
                var rightToggle = chatWindow.FindControl<ToggleButton>("RightSidebarToggleButton")!;

                // Compact mode: RightSidebar starts closed, zero ViewFactory calls until opened!
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightToggle.IsVisible, Is.True);
                    Assert.That(rightNewTabButton.IsVisible, Is.True);
                    Assert.That(rightDrawer.IsOpened, Is.False);
                    Assert.That(titleBarRightChromeSpacer.Width, Is.GreaterThan(0d));
                    Assert.That(CountLogLines(eventsPath, "right-lazy:create"), Is.EqualTo(0));
                    Assert.That(CountLogLines(eventsPath, "right-keepalive:create"), Is.EqualTo(0));
                    Assert.That(CountLogLines(eventsPath, "left:create"), Is.EqualTo(0));
                }

                // Expand window width >= 1080: RightSidebar tab marked ShouldAutoOpenInExpanded opens lazily.
                chatWindow.Width = 1160d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightDrawer.IsOpened, Is.True);
                    Assert.That(rightDrawer.DisplayMode, Is.EqualTo(DrawerDisplayMode.Inline));
                    Assert.That(titleBarRightChromeSpacer.Width, Is.EqualTo(0d));
                    Assert.That(rightChromeSpacer.Width, Is.GreaterThan(0d));
                    Assert.That(rightTabsPanel.Children, Has.Count.EqualTo(2));
                    Assert.That(CountLogLines(eventsPath, "right-lazy:create"), Is.EqualTo(1));
                    Assert.That(CountLogLines(eventsPath, "right-lazy:dispose"), Is.EqualTo(0));
                }

                // A new template must neither open a tab nor replace the active view.
                var manager = chatWindow.ViewModel.ChatContextManager;
                var content = chatWindow.FindControl<Border>("RightSidebarContentHost")!;
                var workbench = content.Child;
                AddSubagent(manager.Current, "Research");
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightTabsPanel.Children, Has.Count.EqualTo(2));
                    Assert.That(content.Child, Is.SameAs(workbench));
                }

                manager.CreateChat(isTemporary: true);
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightTabsPanel.Children, Has.Count.EqualTo(2));
                    Assert.That(content.Child, Is.SameAs(workbench));
                }

                // Switching to the KeepAliveWhenInactive tab disposes the lazy tab and creates the keep-alive tab.
                var terminalTabButton = FindDescendantByName<Button>(rightTabsPanel, "PART_RightTab_api.consumer.tab.terminal");
                terminalTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(CountLogLines(eventsPath, "right-lazy:dispose"), Is.EqualTo(1));
                    Assert.That(CountLogLines(eventsPath, "right-keepalive:create"), Is.EqualTo(1));
                }

                // Switching back to workbench re-creates lazy tab while keeping terminal tab alive.
                var workbenchTabButton = FindDescendantByName<Button>(rightTabsPanel, "PART_RightTab_api.consumer.tab.workbench");
                workbenchTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(CountLogLines(eventsPath, "right-lazy:create"), Is.EqualTo(2));
                    Assert.That(CountLogLines(eventsPath, "right-keepalive:dispose"), Is.EqualTo(0));
                }

                // Switching back to terminal reuses the existing KeepAliveWhenInactive lease without calling ViewFactory again.
                terminalTabButton = FindDescendantByName<Button>(rightTabsPanel, "PART_RightTab_api.consumer.tab.terminal");
                terminalTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                Assert.That(CountLogLines(eventsPath, "right-keepalive:create"), Is.EqualTo(1));

                // Closing the closable terminal tab via its inline close button fires TabClosed and disposes its keep-alive lease.
                chatWindow.UpdateLayout();
                terminalTabButton = FindDescendantByName<Button>(rightTabsPanel, "PART_RightTab_api.consumer.tab.terminal");
                var closeTabButton = FindVisualChildren<Button>(terminalTabButton).First(b => !ReferenceEquals(b, terminalTabButton));
                closeTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightTabsPanel.Children, Has.Count.EqualTo(1));
                    Assert.That(CountLogLines(eventsPath, "tab:closed:api.consumer.tab.terminal"), Is.EqualTo(1));
                    Assert.That(CountLogLines(eventsPath, "right-keepalive:dispose"), Is.EqualTo(1));
                }

                // Closing RightSidebar tears down remaining lazy visual tree lease cleanly and restores center TitleBar spacer.
                rightToggle.IsChecked = false;
                rightToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightDrawer.IsOpened, Is.False);
                    Assert.That(titleBarRightChromeSpacer.Width, Is.GreaterThan(0d));
                    Assert.That(CountLogLines(eventsPath, "right-lazy:create"), Is.EqualTo(3));
                    Assert.That(CountLogLines(eventsPath, "right-lazy:dispose"), Is.EqualTo(3));
                }

                // LeftSidebar custom tab switching + lazy disposal.
                leftDrawer.IsOpened = true;
                await host.DrainUIAsync();
                Assert.That(leftHeaderHost.IsVisible, Is.True);
                Assert.That(CountLogLines(eventsPath, "left:create"), Is.EqualTo(0));

                // Dual-open deconfliction: opening both Inline drawers in Expanded then narrowing closes Right overlay while keeping Left open.
                rightToggle.IsChecked = true;
                rightToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(leftDrawer.IsOpened, Is.True);
                    Assert.That(rightDrawer.IsOpened, Is.True);
                }

                chatWindow.Width = 900d;
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(chatWindow.Morphology, Is.EqualTo(ChatWindowMorphology.Compact));
                    Assert.That(leftDrawer.IsOpened, Is.True);
                    Assert.That(rightDrawer.IsOpened, Is.False);
                }

                // Overlay mutual exclusion: opening Right overlay in Compact closes Left overlay.
                rightToggle.IsChecked = true;
                rightToggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(rightDrawer.IsOpened, Is.True);
                    Assert.That(leftDrawer.IsOpened, Is.False);
                    Assert.That(titleBarRightChromeSpacer.Width, Is.GreaterThan(0d));
                }

                // Re-open Left in Compact to close Right overlay cleanly before tab tests.
                leftDrawer.IsOpened = true;
                await host.DrainUIAsync();
                Assert.That(rightDrawer.IsOpened, Is.False);

                var leftTabButtons = FindVisualChildren<Button>(leftHeaderHost.Child).ToList();
                Assert.That(leftTabButtons, Has.Count.EqualTo(2));
                leftTabButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                Assert.That(CountLogLines(eventsPath, "left:create"), Is.EqualTo(1));

                leftTabButtons = FindVisualChildren<Button>(leftHeaderHost.Child).ToList();
                leftTabButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                Assert.That(CountLogLines(eventsPath, "left:dispose"), Is.EqualTo(1));

                leftDrawer.IsOpened = false;
                await host.DrainUIAsync();

                // Capsule MountZone assertion via companion host tag written by consumer mod.
                Assert.That(CountLogLines(eventsPath, "capsule:mounted-once:1"), Is.EqualTo(1));
                Assert.That(CountLogLines(eventsPath, "capsule:unmounted:0"), Is.EqualTo(1));

                // The template and the tab it creates have different IDs. Neither the
                // new-tab page nor its icons may pin the consumer after unregistering.
                chatWindow.RightSidebar.IsOpened = true;
                rightNewTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();
                content.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.DataContext is ChatRightSidebarTemplate { Id: "api.consumer.tpl.note" })
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(chatWindow.RightSidebar.ActiveTabId, Is.EqualTo("api.consumer.tab.note"));
                Assert.That(content.Child, Is.TypeOf<TextBlock>());
                rightNewTabButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await host.DrainUIAsync();

                var disabledConsumer = await host.ModManager.SetEnabledAsync(ConsumerModId, isEnabled: false);
                var disabledApi = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
                await host.DrainUIAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(chatWindow.RightSidebar.Tabs, Is.Empty);
                    Assert.That(rightDrawer.IsOpened, Is.False);
                    Assert.That(rightToggle.IsVisible, Is.False);
                    Assert.That(disabledConsumer.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(disabledConsumer));
                    Assert.That(disabledApi.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(disabledApi));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                }
            }
            finally
            {
                chatWindow.Hide();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Exercises a full consumer mod activating all <c>everywhere.api</c> surfaces and verifies that
    /// hot-unloading the consumer mod first and <c>everywhere.api</c> second collects both ALCs with
    /// zero restart diagnostics and leaves host controls restored.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task DependentConsumerMod_HotUnloadConsumerThenApiMod_ReversesMutationsAndCollectsWithoutRestart()
    {
        var tempRoot = CreateTempDirectory("FullUnload");
        try
        {
            var host = ModTestHost.Current;
            var chatWindow = host.Services.GetRequiredService<ChatWindow>();
            chatWindow.SizeToContent = SizeToContent.Manual;
            chatWindow.Width = 1140d;
            chatWindow.Height = 760d;
            chatWindow.Show();
            try
            {
                var apiStagePath = host.StagedModPaths.Single();
                var consumerDir = BuildConsumerMod(tempRoot, ConsumerModId, apiStagePath, FullIntegrationConsumerSource);

                var loaded = await host.ModManager.ImportLocalBatchAsync(
                [
                    new ModLocalImportItem(apiStagePath, ModLocalImportKind.Directory),
                    new ModLocalImportItem(consumerDir, ModLocalImportKind.Directory)
                ]);
                Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var settingsRegistry = host.Services.GetRequiredService<IModSettingsRegistry>();
                Assert.That(settingsRegistry.HasSettings(ApiModId), Is.True);

                var extensionsHost = chatWindow.FindControl<Panel>("TitleBarExtensionsHost")!;
                var titleBarTitle = chatWindow.FindControl<TextBlock>("TitleBarTitleTextBlock")!;
                var rightDrawer = chatWindow.FindControl<Drawer>("RightSidebarDrawer")!;
                var leftHeaderHost = chatWindow.FindControl<Border>("LeftSidebarHeaderHost")!;
                var sidebarHeaderActions = chatWindow.FindControl<StackPanel>("SidebarHeaderActionsPanel")!;
                var sidebarFooterPanel = chatWindow.FindControl<StackPanel>("SidebarFooterPanel")!;
                var rightSidebarActionsPanel = chatWindow.FindControl<StackPanel>("RightSidebarActionsPanel")!;
                var rightSidebarFooterPanel = chatWindow.FindControl<StackPanel>("RightSidebarFooterPanel")!;
                var composerAbovePanel = chatWindow.FindControl<StackPanel>("ComposerAbovePanel")!;
                var chatStageOverlayPanel = chatWindow.FindControl<Panel>("ChatStageOverlayPanel")!;
                var rightToggle = chatWindow.FindControl<ToggleButton>("RightSidebarToggleButton")!;
                var footerContributedButton = sidebarFooterPanel.Children
                    .OfType<Button>()
                    .FirstOrDefault(b => !string.Equals(b.Name, "OpenSettingsButton", StringComparison.Ordinal));
                var rightFooterButton = rightSidebarFooterPanel.Children.OfType<Button>().FirstOrDefault();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(extensionsHost.IsVisible, Is.True);
                    Assert.That(titleBarTitle.IsVisible, Is.True);
                    Assert.That(rightDrawer.IsOpened, Is.True);
                    Assert.That(leftHeaderHost.IsVisible, Is.True);
                    Assert.That(rightToggle.IsVisible, Is.True);
                    Assert.That(sidebarHeaderActions.Children, Has.Count.EqualTo(2));
                    Assert.That(sidebarFooterPanel.Children, Has.Count.EqualTo(2));
                    Assert.That(rightSidebarActionsPanel.Children, Has.Count.EqualTo(1));
                    Assert.That(rightSidebarFooterPanel.Children, Has.Count.EqualTo(1));
                    Assert.That(footerContributedButton, Is.Not.Null);
                    if (footerContributedButton is not null)
                    {
                        Assert.That(footerContributedButton.HorizontalAlignment, Is.EqualTo(Avalonia.Layout.HorizontalAlignment.Stretch));
                        Assert.That(AutoCloseOverlayDrawerBehavior.GetClosesDrawerOnClick(footerContributedButton), Is.True);
                    }
                    Assert.That(rightFooterButton, Is.Not.Null);
                    if (rightFooterButton is not null)
                    {
                        Assert.That(rightFooterButton.HorizontalAlignment, Is.EqualTo(Avalonia.Layout.HorizontalAlignment.Stretch));
                    }
                    Assert.That(composerAbovePanel.IsVisible, Is.True);
                    Assert.That(composerAbovePanel.Children, Has.Count.EqualTo(1));
                    Assert.That(chatStageOverlayPanel.IsVisible, Is.True);
                    Assert.That(chatStageOverlayPanel.Children, Has.Count.EqualTo(1));
                }

                // Unload consumer mod cleanly without restart.
                var unloadConsumer = await host.ModManager.SetEnabledAsync(ConsumerModId, isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloadConsumer.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadConsumer));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(extensionsHost.IsVisible, Is.False);
                    Assert.That(titleBarTitle.IsVisible, Is.True);
                    Assert.That(rightDrawer.IsOpened, Is.False);
                    Assert.That(leftHeaderHost.IsVisible, Is.False);
                    Assert.That(rightToggle.IsVisible, Is.False);
                    Assert.That(sidebarHeaderActions.Children, Has.Count.EqualTo(1));
                    Assert.That(sidebarFooterPanel.Children, Has.Count.EqualTo(1));
                    Assert.That(rightSidebarActionsPanel.Children, Is.Empty);
                    Assert.That(rightSidebarFooterPanel.Children, Is.Empty);
                    Assert.That(composerAbovePanel.IsVisible, Is.False);
                    Assert.That(composerAbovePanel.Children, Is.Empty);
                    Assert.That(chatStageOverlayPanel.IsVisible, Is.False);
                    Assert.That(chatStageOverlayPanel.Children, Is.Empty);
                }

                // Unload everywhere.api itself cleanly without restart.
                var unloadApi = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloadApi.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadApi));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(settingsRegistry.HasSettings(ApiModId), Is.False);
                }
            }
            finally
            {
                chatWindow.Hide();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    /// <summary>
    /// Verifies that empty-state Level 1 footer contributions, Level 3 avatar and full empty-state overrides,
    /// and Level 4 strategies decorations integrate with <see cref="ChatEmptyStateView"/>'s <c>MotionPanel</c>
    /// and reverse cleanly on collectible hot unload.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task EmptyStateSlots_ContributeOverrideDecorateAndUnload_ReversesCleanly()
    {
        var tempRoot = CreateTempDirectory("EmptyStateSlots");
        try
        {
            var host = ModTestHost.Current;
            var chatWindow = host.Services.GetRequiredService<ChatWindow>();
            chatWindow.SizeToContent = SizeToContent.Manual;
            chatWindow.Width = 960d;
            chatWindow.Height = 720d;
            chatWindow.Show();
            try
            {
                var apiStagePath = host.StagedModPaths.Single();
                var consumerDir = BuildConsumerMod(tempRoot, ConsumerModId, apiStagePath, EmptyStateConsumerSource);
                var overrideDir = BuildConsumerMod(tempRoot, HighOverrideModId, apiStagePath, EmptyStateFullOverrideSource);

                var loaded = await host.ModManager.ImportLocalBatchAsync(
                [
                    new ModLocalImportItem(apiStagePath, ModLocalImportKind.Directory),
                    new ModLocalImportItem(consumerDir, ModLocalImportKind.Directory)
                ]);
                Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var emptyStateSlotHost = chatWindow.FindControl<Panel>("EmptyStateSlotHost")!;
                var emptyStateView = chatWindow.FindControl<ChatEmptyStateView>("ChatEmptyStateView")!;
                var evyHost = emptyStateView.FindControl<Panel>("EmptyStateEvy")!;
                var evyControl = emptyStateView.FindControl<Control>("EmptyStateEvyControl")!;
                var strategiesItemsControl = emptyStateView.FindControl<Control>("EmptyStateStrategiesItemsControl")!;
                var footerPanel = emptyStateView.FindControl<StackPanel>("EmptyStateFooterPanel")!;

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(footerPanel.IsVisible, Is.True);
                    Assert.That(footerPanel.Children, Has.Count.EqualTo(1));
                    Assert.That(evyControl.IsVisible, Is.False);
                    Assert.That(evyHost.Children.Any(static c => c is Border { Child: TextBlock { Name: "ConsumerEmptyStateAvatar" } }), Is.True);
                    Assert.That(strategiesItemsControl.Classes.Contains("consumer-decorated-strategies"), Is.True);
                }

                // Trigger a responsive MotionPanel resize while the avatar override is mounted.
                chatWindow.Width = 420d;
                chatWindow.Height = 320d;
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                var unloadedConsumer = await host.ModManager.SetEnabledAsync(ConsumerModId, isEnabled: false);
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloadedConsumer.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadedConsumer));
                    Assert.That(footerPanel.Children, Is.Empty);
                    Assert.That(footerPanel.IsVisible, Is.False);
                    Assert.That(evyControl.IsVisible, Is.True);
                    Assert.That(evyHost.Children, Has.Count.EqualTo(1));
                    Assert.That(strategiesItemsControl.Classes.Contains("consumer-decorated-strategies"), Is.False);
                }

                var loadedOverride = await host.ModManager.ImportLocalBatchAsync(
                [
                    new ModLocalImportItem(overrideDir, ModLocalImportKind.Directory)
                ]);
                Assert.That(loadedOverride.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loadedOverride));
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(emptyStateView.IsVisible, Is.False);
                    Assert.That(emptyStateSlotHost.Children.Any(static c => c is Border { Child: TextBlock { Name: "ConsumerFullEmptyState" } }), Is.True);
                }

                var unloadedOverride = await host.ModManager.SetEnabledAsync(HighOverrideModId, isEnabled: false);
                await host.DrainUIAsync();
                chatWindow.UpdateLayout();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloadedOverride.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadedOverride));
                    Assert.That(emptyStateView.IsVisible, Is.True);
                    Assert.That(emptyStateSlotHost.Children, Has.Count.EqualTo(1));
                }

                var unloadedApi = await host.ModManager.SetEnabledAsync(ApiModId, isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(unloadedApi.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadedApi));
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                }
            }
            finally
            {
                chatWindow.Close();
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static Guid AddSubagent(RootChatContext root, string topic)
    {
        var user = root.Data.StartTurn(new UserChatMessage(topic, []));
        var assistant = root.Data.Append(user, new AssistantChatMessage { FinishedAt = DateTimeOffset.UtcNow });
        var child = NewSubagent(null, topic, assistant.Id);
        child.StartTurn(new UserChatMessage(topic, []));
        AttachSubagent(root, child);
        return child.Metadata.Id;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod)]
    private static extern ChatData NewSubagent(ChatData? type, string topic, Guid? spawnNodeId);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern NestedChatContext AttachSubagent(RootChatContext root, ChatData data);

    private static string BuildConsumerMod(
        string tempRoot,
        string modId,
        string apiStagedPath,
        string sourceCode)
    {
        var packageDir = Path.Combine(tempRoot, modId);
        Directory.CreateDirectory(packageDir);

        var assemblySimpleName = $"Fixture_{modId.Replace('.', '_')}";
        var outputDll = Path.Combine(packageDir, assemblySimpleName + ".dll");

        var syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        var references = BuildCompilationReferences(apiStagedPath);
        var compilation = CSharpCompilation.Create(
            assemblySimpleName,
            [syntaxTree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var emitResult = compilation.Emit(outputDll);
        if (!emitResult.Success)
        {
            var errors = string.Join(Environment.NewLine, emitResult.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error));
            throw new AssertionException($"Failed to compile fixture mod '{modId}':{Environment.NewLine}{errors}");
        }

        var manifest = new ModManifest
        {
            Id = modId,
            Version = "1.0.0",
            Entry = new UniversalModEntry
            {
                Assembly = assemblySimpleName + ".dll",
                Type = "ApiConsumer.ConsumerMod",
                Assemblies = [assemblySimpleName + ".dll"],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)",
                Dependencies =
                [
                    new ModDependency
                    {
                        Id = ApiModId,
                        Version = "[1.0.0,)",
                        IsOptional = false,
                        Assemblies = ["Everywhere.Mods.Api"]
                    }
                ]
            }
        };
        ModManifestFile.Write(packageDir, manifest);
        return packageDir;
    }

    private static List<MetadataReference> BuildCompilationReferences(string apiStagedPath)
    {
        var refsByName = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSSEMBLIES") is string tpa)
        {
            foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var fileName = Path.GetFileName(path);
                if (string.Equals(fileName, "Everywhere.Mods.Api.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(path))
                {
                    refsByName.TryAdd(fileName, MetadataReference.CreateFromFile(path));
                }
            }
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || string.IsNullOrEmpty(assembly.Location))
            {
                continue;
            }

            if (AssemblyLoadContext.GetLoadContext(assembly)?.IsCollectible == true)
            {
                continue;
            }

            var fileName = Path.GetFileName(assembly.Location);
            if (string.Equals(fileName, "Everywhere.Mods.Api.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            refsByName.TryAdd(fileName, MetadataReference.CreateFromFile(assembly.Location));
        }

        var apiDll = Path.Combine(apiStagedPath, "Everywhere.Mods.Api.dll");
        refsByName["Everywhere.Mods.Api.dll"] = MetadataReference.CreateFromFile(apiDll);
        return [.. refsByName.Values];
    }

    private static int CountLogLines(string filePath, string token)
    {
        if (!File.Exists(filePath))
        {
            return 0;
        }

        return File.ReadAllLines(filePath).Count(line => string.Equals(line, token, StringComparison.Ordinal));
    }

    private static T FindDescendantByName<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
        ?? throw new AssertionException($"Could not find visual descendant '{name}' of type {typeof(T).Name}.");

    private static IEnumerable<T> FindVisualChildren<T>(object? root) where T : Visual
    {
        if (root is not Visual visual)
        {
            return [];
        }

        return visual.GetVisualDescendants().OfType<T>();
    }

    private static string CreateTempDirectory(string suffix)
    {
        var path = Path.Combine(Path.GetTempPath(), "Everywhere.Api.Tests", $"{suffix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Describe(ModOperationResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));

    private const string TitleBarConsumerSource = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;
        using Everywhere.Utilities;
        using Tabler.Avalonia;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                var chat = EverywhereApi.Chat;
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarExtensions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.ext.pin1",
                        TitleKey = new DirectLocaleKey("Pin 1"),
                        IconKind = TablerIconKind.Sparkles,
                        DefaultPinHint = ChatExtensionPinHint.Pinned
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarExtensions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.ext.pin2",
                        TitleKey = new DirectLocaleKey("Pin 2"),
                        IconKind = TablerIconKind.Adjustments,
                        DefaultPinHint = ChatExtensionPinHint.Pinned
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarExtensions,
                    new ChatViewContribution
                    {
                        Id = "api.consumer.ext.pill",
                        TitleKey = new DirectLocaleKey("Status Pill"),
                        DefaultPinHint = ChatExtensionPinHint.Pinned,
                        ViewFactory = _ => new ChatSurfaceViewLease(new Border { Width = 96, Height = 24 })
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarExtensions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.ext.unpin3",
                        TitleKey = new DirectLocaleKey("Unpin 3"),
                        IconKind = TablerIconKind.Bolt,
                        DefaultPinHint = ChatExtensionPinHint.Unpinned
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarActions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.actions.extra",
                        TitleKey = new DirectLocaleKey("Action"),
                        IconKind = TablerIconKind.Sparkles
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInTitleBarTemporary)));
                return ValueTask.CompletedTask;
            }
        }
        """;

    private const string SlotBaseConsumerSource = """
        using System;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;
        using Everywhere.Utilities;
        using Tabler.Avalonia;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                var logPath = Path.Combine(context.DataDirectory, "events.log");
                void Log(string line) => File.AppendAllLines(logPath, [line]);

                var chat = EverywhereApi.Chat;

                context.Register(chat.UI.Contribute(
                    ChatSlotIds.ComposerLeading,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.leading.effort",
                        TitleKey = new DirectLocaleKey("Effort"),
                        IconKind = TablerIconKind.Gauge,
                        AttachInteraction = static (_, ctrl) =>
                        {
                            ctrl.Tag = "slot.leading.item";
                            return Disposable.Empty;
                        }
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInComposerApproval)));

                context.Register(chat.UI.Contribute(
                    ChatSlotIds.ComposerTrailing,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.trailing.voice",
                        TitleKey = new DirectLocaleKey("Voice"),
                        IconKind = TablerIconKind.Microphone,
                        AttachInteraction = static (_, ctrl) =>
                        {
                            ctrl.Tag = "slot.trailing.item";
                            return Disposable.Empty;
                        }
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInComposerSubmit)));

                context.Register(chat.UI.ContributeMenuItem(
                    ChatSlotIds.ComposerAttachmentsMenu,
                    new ChatMenuItemContribution
                    {
                        Id = "api.consumer.menu.capture",
                        TitleKey = new DirectLocaleKey("Custom Capture"),
                        IconKind = TablerIconKind.Camera
                    },
                    ChatSlotPlacement.After(ChatSlotIds.BuiltInAttachmentsScreenshot)));

                context.Register(chat.UI.ContributeFlyoutSection(
                    ChatSlotIds.ComposerContextUsageFlyout,
                    new ChatFlyoutSectionContribution
                    {
                        Id = "api.consumer.flyout.extra",
                        TitleKey = new DirectLocaleKey("Breakdown"),
                        SectionFactory = _ =>
                        {
                            Log("flyout:created");
                            return new ChatSurfaceViewLease(
                                new TextBlock { Text = "Cost" },
                                Disposable.Create(() => Log("flyout:disposed")));
                        }
                    }));

                context.Register(chat.UI.DecorateSlot(
                    ChatSlotIds.BuiltInComposerContextUsage,
                    new ChatSlotDecorator(
                        "api.consumer.dec",
                        ctx =>
                        {
                            Log("dec:attach");
                            var prev = ctx.Control.Tag;
                            ctx.Control.Tag = (prev as string ?? "") + ":decorated";
                            return Disposable.Create(() =>
                            {
                                ctx.Control.Tag = prev;
                                Log("dec:dispose");
                            });
                        })));

                context.Register(chat.UI.OverrideSlot(
                    ChatSlotIds.BuiltInComposerContextUsage,
                    new ChatSlotOverride(
                        "api.consumer.ov5",
                        new ChatViewContribution
                        {
                            Id = "api.consumer.ov5.view",
                            TitleKey = new DirectLocaleKey("Ov5"),
                            ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock { Text = "ov5", Tag = "ov5" })
                        },
                        Priority: 5)));

                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TranscriptMessageFooter,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.footer.act",
                        TitleKey = new DirectLocaleKey("Share"),
                        IconKind = TablerIconKind.Share,
                        AttachInteraction = static (_, ctrl) =>
                        {
                            ctrl.Tag = "slot.footer.item";
                            return Disposable.Empty;
                        }
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInTranscriptRetry)));

                return ValueTask.CompletedTask;
            }
        }
        """;

    private const string SlotHighOverrideSource = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                var chat = EverywhereApi.Chat;
                context.Register(chat.UI.OverrideSlot(
                    ChatSlotIds.BuiltInComposerContextUsage,
                    new ChatSlotOverride(
                        "api.high.ov20",
                        new ChatViewContribution
                        {
                            Id = "api.high.ov20.view",
                            TitleKey = new DirectLocaleKey("Ov20"),
                            ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock { Text = "ov20", Tag = "ov20" })
                        },
                        Priority: 20)));
                return ValueTask.CompletedTask;
            }
        }
        """;

    private const string SidePanelProjectorConsumerSource = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Avalonia.Threading;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;
        using Everywhere.Utilities;
        using Everywhere.Views;
        using Tabler.Avalonia;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                var logPath = Path.Combine(context.DataDirectory, "events.log");
                void Log(string line) => File.AppendAllLines(logPath, [line]);

                var chat = EverywhereApi.Chat;
                EventHandler<string> tabClosedHandler = (_, tabId) => Log($"tab:closed:{tabId}");
                chat.RightSidebar.TabClosed += tabClosedHandler;
                context.Register(Disposable.Create(() => chat.RightSidebar.TabClosed -= tabClosedHandler));

                context.Register(chat.RightSidebar.OpenTab(new ChatRightSidebarTabDescriptor(
                    "api.consumer.tab.workbench",
                    new DirectLocaleKey("Workbench"),
                    _ =>
                    {
                        Log("right-lazy:create");
                        return new ChatSurfaceViewLease(
                            new TextBlock { Text = "Workbench body" },
                            Disposable.Create(() => Log("right-lazy:dispose")));
                    },
                    IconKind: TablerIconKind.Checklist,
                    IsClosable: false,
                    KeepAliveWhenInactive: false,
                    ShouldAutoOpenInExpanded: true), shouldActivate: false));

                context.Register(chat.RightSidebar.OpenTab(new ChatRightSidebarTabDescriptor(
                    "api.consumer.tab.terminal",
                    new DirectLocaleKey("Terminal"),
                    _ =>
                    {
                        Log("right-keepalive:create");
                        return new ChatSurfaceViewLease(
                            new TextBlock { Text = "Terminal body" },
                            Disposable.Create(() => Log("right-keepalive:dispose")));
                    },
                    IconKind: TablerIconKind.Terminal2,
                    IsClosable: true,
                    KeepAliveWhenInactive: true), shouldActivate: false));

                context.Register(chat.RightSidebar.RegisterTabTemplate(new ChatRightSidebarTabTemplate(
                    "api.consumer.tpl.note",
                    new DirectLocaleKey("Quick Note"),
                    () => new ChatRightSidebarTabDescriptor(
                        "api.consumer.tab.note",
                        new DirectLocaleKey("Quick Note"),
                        _ => new ChatSurfaceViewLease(new TextBlock { Text = "Note body" })),
                    IconKind: TablerIconKind.Notes)));

                context.Register(chat.UI.RegisterLeftSidebarPanel(new ChatLeftSidebarPanelDescriptor(
                    "api.consumer.panel.left",
                    new DirectLocaleKey("Files"),
                    TablerIconKind.Folder,
                    _ =>
                    {
                        Log("left:create");
                        return new ChatSurfaceViewLease(
                            new TextBlock { Text = "Left body" },
                            Disposable.Create(() => Log("left:dispose")));
                    })));

                var capsuleAction = new ChatActionContribution
                {
                    Id = "api.consumer.capsule.btn",
                    TitleKey = new DirectLocaleKey("Capsule Action"),
                    IconKind = TablerIconKind.Bolt,
                    SupportedSurfaces = new HashSet<ChatSurfaceKind> { ChatSurfaceKind.PrimaryWindow, ChatSurfaceKind.Capsule }
                };
                var primaryOnlyAction = new ChatActionContribution
                {
                    Id = "api.consumer.primaryonly.btn",
                    TitleKey = new DirectLocaleKey("Primary Only"),
                    IconKind = TablerIconKind.Settings,
                    SupportedSurfaces = new HashSet<ChatSurfaceKind> { ChatSurfaceKind.PrimaryWindow }
                };
                context.Register(chat.UI.Contribute(ChatSlotIds.ComposerTrailing, capsuleAction));
                context.Register(chat.UI.Contribute(ChatSlotIds.ComposerTrailing, primaryOnlyAction));

                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var capsulePanel = new StackPanel();
                    var mount = chat.Projector.MountZone(
                        ChatSlotIds.ComposerTrailing,
                        new ChatSurfaceContext("capsule.1", ChatSurfaceKind.Capsule, chat.Window.ActiveWindow, ChatWindowMorphology.Compact),
                        capsulePanel);
                    Log($"capsule:mounted-once:{capsulePanel.Children.Count}");
                    mount.Dispose();
                    Log($"capsule:unmounted:{capsulePanel.Children.Count}");
                }).GetTask().GetAwaiter().GetResult();

                return ValueTask.CompletedTask;
            }
        }
        """;

    private const string FullIntegrationConsumerSource = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Avalonia.Threading;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;
        using Everywhere.Utilities;
        using Tabler.Avalonia;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                var chat = EverywhereApi.Chat;
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.TitleBarExtensions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.ext",
                        TitleKey = new DirectLocaleKey("Opacity"),
                        IconKind = TablerIconKind.Brightness,
                        DefaultPinHint = ChatExtensionPinHint.Pinned
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.ComposerLeading,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.leading",
                        TitleKey = new DirectLocaleKey("Mode"),
                        IconKind = TablerIconKind.Bolt
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInComposerApproval)));
                context.Register(chat.RightSidebar.OpenTab(new ChatRightSidebarTabDescriptor(
                    "api.consumer.full.righttab",
                    new DirectLocaleKey("Tasks"),
                    _ => new ChatSurfaceViewLease(new TextBlock { Text = "Tasks" }),
                    IconKind: TablerIconKind.ListCheck,
                    IsClosable: false,
                    ShouldAutoOpenInExpanded: true)));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.RightSidebarActions,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.right.action",
                        TitleKey = new DirectLocaleKey("Clear"),
                        IconKind = TablerIconKind.Trash
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.RightSidebarFooter,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.right.footer",
                        TitleKey = new DirectLocaleKey("Right Footer"),
                        IconKind = TablerIconKind.Settings
                    }));
                context.Register(chat.UI.RegisterLeftSidebarPanel(new ChatLeftSidebarPanelDescriptor(
                    "api.consumer.full.sidebar",
                    new DirectLocaleKey("Workspace"),
                    TablerIconKind.Folder,
                    _ => new ChatSurfaceViewLease(new TextBlock { Text = "Workspace" }))));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.LeftSidebarHeader,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.sidebar.header",
                        TitleKey = new DirectLocaleKey("Header Action"),
                        IconKind = TablerIconKind.Sparkles
                    },
                    ChatSlotPlacement.Before(ChatSlotIds.BuiltInLeftSidebarNewChat)));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.LeftSidebarFooter,
                    new ChatActionContribution
                    {
                        Id = "api.consumer.full.sidebar.footer",
                        TitleKey = new DirectLocaleKey("Footer Action"),
                        IconKind = TablerIconKind.InfoCircle
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.ComposerAbove,
                    new ChatViewContribution
                    {
                        Id = "api.consumer.full.composer.above",
                        TitleKey = new DirectLocaleKey("Composer Above"),
                        ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock
                        {
                            Name = "ConsumerComposerAboveBanner",
                            Text = "Composer Above Banner"
                        })
                    }));
                context.Register(chat.UI.Contribute(
                    ChatSlotIds.StageOverlay,
                    new ChatViewContribution
                    {
                        Id = "api.consumer.full.stage.overlay",
                        TitleKey = new DirectLocaleKey("Stage Overlay"),
                        ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock
                        {
                            Name = "ConsumerStageOverlayHud",
                            Text = "Stage Overlay HUD"
                        })
                    }));
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (chat.UI.TryGetZoneHost(ChatSlotIds.LeftSidebarFooter)?.Name != "SidebarFooterPanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.RightSidebarActions)?.Name != "RightSidebarActionsPanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.RightSidebarFooter)?.Name != "RightSidebarFooterPanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.ComposerAbove)?.Name != "ComposerAbovePanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.StageOverlay)?.Name != "ChatStageOverlayPanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.EmptyStateFooter)?.Name != "EmptyStateFooterPanel" ||
                        chat.UI.TryGetZoneHost(ChatSlotIds.TranscriptMessageFooter) is not null ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInTitleBarTitle) is not { Name: "TitleBarTitleTextBlock", IsVisible: true } ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInLeftSidebarNewChat) is null ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInRightSidebarToggle) is not { Name: "RightSidebarToggleButton" } ||
                        chat.UI.TryGetSlotControl("api.consumer.full.sidebar.footer") is not Button ||
                        chat.UI.TryGetSlotControl("api.consumer.full.composer.above")?.Name != "ConsumerComposerAboveBanner" ||
                        chat.UI.TryGetSlotControl("api.consumer.full.stage.overlay")?.Name != "ConsumerStageOverlayHud")
                    {
                        throw new InvalidOperationException("Unexpected zone host or slot lookup result.");
                    }
                });
            }
        }
        """;

    private const string EmptyStateConsumerSource = """
        using System;
        using System.Reactive.Disposables;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Avalonia.Threading;
        using Everywhere.Common;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!EverywhereApi.TryGetChat(out var chat))
                    {
                        throw new InvalidOperationException("everywhere.api chat service unavailable.");
                    }

                    if (chat.UI.TryGetZoneHost(ChatSlotIds.EmptyStateFooter)?.Name != "EmptyStateFooterPanel" ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInEmptyState)?.Name != "ChatEmptyStateView" ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInEmptyStateAvatar)?.Name != "EmptyStateEvyControl" ||
                        chat.UI.TryGetSlotControl(ChatSlotIds.BuiltInEmptyStateStrategies)?.Name != "EmptyStateStrategiesItemsControl")
                    {
                        throw new InvalidOperationException("Unexpected empty-state zone host or built-in slot control.");
                    }

                    context.Register(chat.UI.Contribute(
                        ChatSlotIds.EmptyStateFooter,
                        new ChatViewContribution
                        {
                            Id = "api.consumer.empty-state.footer",
                            TitleKey = new DirectLocaleKey("Empty State Footer"),
                            ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock
                            {
                                Name = "ConsumerEmptyStateFooter",
                                Text = "Empty State Footer"
                            })
                        }));

                    context.Register(chat.UI.OverrideSlot(
                        ChatSlotIds.BuiltInEmptyStateAvatar,
                        new ChatSlotOverride(
                            "api.consumer.empty-state.avatar",
                            new ChatViewContribution
                            {
                                Id = "api.consumer.empty-state.avatar.view",
                                TitleKey = new DirectLocaleKey("Custom Avatar"),
                                ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock
                                {
                                    Name = "ConsumerEmptyStateAvatar",
                                    Text = "Custom Avatar"
                                })
                            },
                            Priority: 10)));

                    context.Register(chat.UI.DecorateSlot(
                        ChatSlotIds.BuiltInEmptyStateStrategies,
                        new ChatSlotDecorator(
                            "api.consumer.empty-state.strategies",
                            ctx =>
                            {
                                ctx.Control.Classes.Add("consumer-decorated-strategies");
                                return Disposable.Create(() => ctx.Control.Classes.Remove("consumer-decorated-strategies"));
                            })));
                });
            }
        }
        """;

    private const string EmptyStateFullOverrideSource = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Avalonia.Controls;
        using Avalonia.Threading;
        using Everywhere.I18N;
        using Everywhere.Modding.Abstractions;
        using Everywhere.Mods.Api;

        namespace ApiConsumer;

        public sealed class ConsumerMod : IMod
        {
            public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!EverywhereApi.TryGetChat(out var chat))
                    {
                        throw new InvalidOperationException("everywhere.api chat service unavailable.");
                    }

                    context.Register(chat.UI.OverrideSlot(
                        ChatSlotIds.BuiltInEmptyState,
                        new ChatSlotOverride(
                            "api.high.override.empty-state",
                            new ChatViewContribution
                            {
                                Id = "api.high.override.empty-state.view",
                                TitleKey = new DirectLocaleKey("Custom Empty State"),
                                ViewFactory = _ => new ChatSurfaceViewLease(new TextBlock
                                {
                                    Name = "ConsumerFullEmptyState",
                                    Text = "Custom Empty State"
                                })
                            },
                            Priority: 100)));
                });
            }
        }
        """;
}
