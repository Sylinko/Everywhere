using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reactive.Linq;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Links;
using Everywhere.Common;
using Everywhere.Common.Notification;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Utilities;
using Tabler.Avalonia;
using Microsoft.Extensions.Logging;
using Serilog;
using ShadUI;

namespace Everywhere.Views;

[PseudoClasses(":compact", ":expanded", ":maximized-chrome")]
public sealed partial class ChatWindow :
    ReactiveShadWindow<ChatWindowViewModel>,
    IRecipient<CloakChatWindowMessage>,
    IRecipient<FlashChatWindowMessage>,
    IRecipient<ApplicationMessage>
{
    /// <summary>
    /// Gets the default client width threshold (in device-independent pixels) at which <see cref="ChatWindow"/>
    /// transitions from <see cref="ChatWindowMorphology.Compact"/> to <see cref="ChatWindowMorphology.Expanded"/>.
    /// </summary>
    public const double DefaultExpandedWidthThreshold = 1080d;

    /// <summary>
    /// Gets the minimum protected width (in device-independent pixels) reserved for the main chat content pane.
    /// </summary>
    public const double MinContentWidth = 400d;

    /// <summary>
    /// Gets the width hysteresis (in device-independent pixels) applied when collapsing back from
    /// <see cref="ChatWindowMorphology.Expanded"/> to <see cref="ChatWindowMorphology.Compact"/>.
    /// </summary>
    public const double MorphologyHysteresis = 24d;

    /// <summary>
    /// Defines the <see cref="ExpandedWidthThreshold"/> property.
    /// </summary>
    public static readonly StyledProperty<double> ExpandedWidthThresholdProperty =
        AvaloniaProperty.Register<ChatWindow, double>(nameof(ExpandedWidthThreshold), DefaultExpandedWidthThreshold);

    /// <summary>
    /// Defines the <see cref="Morphology"/> property.
    /// </summary>
    public static readonly DirectProperty<ChatWindow, ChatWindowMorphology> MorphologyProperty =
        AvaloniaProperty.RegisterDirect<ChatWindow, ChatWindowMorphology>(nameof(Morphology), o => o.Morphology);

    /// <summary>
    /// Defines the <see cref="IsWindowPinned"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsWindowPinnedProperty =
        AvaloniaProperty.Register<ChatWindow, bool>(nameof(IsWindowPinned));

    /// <summary>
    /// Gets the model and temporary-chat notices displayed above the input area.
    /// </summary>
    public ObservableCollection<DynamicNotification> ChatInputNotifications =>
        _inputNotificationPresenter.Notifications;

    /// <summary>
    /// Gets this window's native tab workspace, shared by built-in tools and extensions.
    /// </summary>
    public ChatRightSidebar RightSidebar { get; }

    /// <summary>
    /// Gets or sets the client width threshold (in device-independent pixels) at which this window enters
    /// <see cref="ChatWindowMorphology.Expanded"/>.
    /// </summary>
    public double ExpandedWidthThreshold
    {
        get => GetValue(ExpandedWidthThresholdProperty);
        set => SetValue(ExpandedWidthThresholdProperty, value);
    }

    /// <summary>
    /// Gets the current responsive spatial morphology of this window.
    /// </summary>
    public ChatWindowMorphology Morphology
    {
        get;
        private set => SetAndRaise(MorphologyProperty, ref field, value);
    } = ChatWindowMorphology.Compact;

    /// <summary>
    /// Gets or sets a value indicating whether the window is pinned topmost above other windows.
    /// </summary>
    public bool IsWindowPinned
    {
        get => GetValue(IsWindowPinnedProperty);
        set => SetValue(IsWindowPinnedProperty, value);
    }

    /// <summary>
    /// Occurs on the UI thread when <see cref="Morphology"/> transitions between compact and expanded layouts.
    /// </summary>
    public event EventHandler<ChatWindowMorphology>? MorphologyChanged;

    private const string SubagentTabId = "everywhere.tab.subagents";
    private const double MaxInputEditorHeightRatio = 0.5d;
    private const double MinChatMessageAreaHeight = 100d;
    private const double MinPluginHostHeight = 180d;

    private static Size DefaultSize => new(400d, 300d);

    private double EffectiveWidth =>
        double.IsFinite(Bounds.Width) && Bounds.Width > 0
            ? Bounds.Width
            : double.IsFinite(ClientSize.Width) && ClientSize.Width > 0
                ? ClientSize.Width
                : double.IsFinite(Width) && Width > 0
                    ? Width
                    : MinWidth;

    private readonly IWindowHelper _windowHelper;
    private readonly INativeHelper _nativeHelper;
    private readonly Settings _settings;
    private readonly PersistentState _persistentState;
    private readonly IKeyValueStorage _keyValueStorage;
    private readonly ChatModelAvailabilityPresenter _modelAvailabilityPresenter;
    private readonly ChatInputNotificationPresenter _inputNotificationPresenter;
    private readonly NotificationCenter _notificationCenter;
    private readonly ILogger<ChatWindow> _logger;
    private readonly IDisposable _subagentTemplate;

    private IDisposable? _pendingHiddenCompaction;
    private IDisposable? _notificationWindow;

    /// <summary>
    /// Indicates whether the window has been resized by the user.
    /// </summary>
    private bool _isUserResized;

    /// <summary>
    /// Indicates whether the window can be closed.
    /// </summary>
    private bool _canCloseWindow;
    private long _cloakInteractionVersion;

    public ChatWindow(
        IServiceProvider serviceProvider,
        IWindowHelper windowHelper,
        INativeHelper nativeHelper,
        Settings settings,
        PersistentState persistentState,
        NotificationCenter notificationCenter,
        AssistantCatalog assistantCatalog,
        IKeyValueStorage keyValueStorage,
        IScreenSelectionService screenSelectionService,
        ChatVisualService visualService,
        VisualElementEffect visualElementEffect,
        ChatLinkInteraction linkInteraction,
        ILogger<ChatWindow> logger
    ) : base(serviceProvider, disposeOnUnloaded: false)
    {
        _windowHelper = windowHelper;
        _nativeHelper = nativeHelper;
        _settings = settings;
        _persistentState = persistentState;
        _keyValueStorage = keyValueStorage;
        _notificationCenter = notificationCenter;
        _modelAvailabilityPresenter = new ChatModelAvailabilityPresenter(assistantCatalog, keyValueStorage);

        _screenSelectionService = screenSelectionService;
        _visualService = visualService;
        _visualElementEffect = visualElementEffect;
        _logger = logger;
        SetValue(ChatLinkInteraction.InteractionProperty, linkInteraction);

        _inputNotificationPresenter = new ChatInputNotificationPresenter(
            ViewModel.ChatContextManager,
            _modelAvailabilityPresenter.Notifications,
            ViewModel.PersistChatCommand,
            ViewModel.SyncService,
            ViewModel.OpenChatSyncManagementCommand);
        InitializeComponent();
        IsWindowPinned = persistentState.IsChatWindowTopmost;
        SyncWindowChromeState();
        UpdateMorphology(EffectiveWidth);
        RightSidebar = new ChatRightSidebar(this);
        _subagentTemplate = RegisterSubagentTemplate();
        ChatMessages.SetViewportActive(IsVisible && WindowState != WindowState.Minimized);

        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel, true);
        ViewModel.TextSearch.FocusRequested += HandleTextSearchFocusRequested;
        ViewModel.InputFocusRequested += HandleInputFocusRequested;
        ViewModel.SteerSubmitted += HandleSteerSubmitted;

        ViewModel.CaptureHost = this;

        ChatInputArea.AddDisposableHandler(TextBox.PastingFromClipboardEvent, HandleChatInputAreaPastingFromClipboard);
        ChatMessageRootPanel.SizeChanged += HandleChatInputLayoutSizeChanged;
        InputPanel.SizeChanged += HandleChatInputLayoutSizeChanged;
        ChatPluginUserInterfaceHost.SizeChanged += HandleChatInputLayoutSizeChanged;
        TopRightChromeContainer.SizeChanged += HandleTopRightChromeSizeChanged;
        RightSidebarDrawer.PropertyChanged += HandleRightSidebarDrawerPropertyChanged;
        LeftSidebarDrawer.AddHandler(PointerPressedEvent, HandleDrawerSplitterPointerPressed, RoutingStrategies.Tunnel);
        RightSidebarDrawer.AddHandler(PointerPressedEvent, HandleDrawerSplitterPointerPressed, RoutingStrategies.Tunnel);

        _dragDropRegistration = DragDropManager.RegisterHandler(this, new ChatWindowDragDropHandler(this));

        // Don't use RegisterAll because base class has Register one, call to RegisterAll will cause exception.
        WeakReferenceMessenger.Default.Register<CloakChatWindowMessage>(this);
        WeakReferenceMessenger.Default.Register<FlashChatWindowMessage>(this);
        WeakReferenceMessenger.Default.Register<ApplicationMessage>(this);

        settings.Model.PropertyChanged += HandleModelSettingsChanged;
        persistentState.PropertyChanged += HandlePersistentStateChanged;
        _modelAvailabilityPresenter.SetAssistant(settings.Model.SelectedCustomAssistant);
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        _notificationWindow = _notificationCenter.RegisterPopupWindow(this, NotificationWindows.Chat);
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        DisposeHelper.DisposeToDefault(ref _notificationWindow);
        base.OnUnloaded(e);
    }

    /// <summary>
    /// Initializes the chat window.
    /// </summary>
    public void Initialize()
    {
        EnsureInitialized();
        ApplyStyling();
        ApplyTemplate();

        _windowHelper.InitializeWindow(this);
        CornerRadius = new CornerRadius(_windowHelper.SetCornerRadius(this, 20));
        _windowHelper.SetCloaked(this, true);

        // Setup window placement saving after initialization
        WindowPlacementAssist.Attach(this, _keyValueStorage, nameof(ChatWindow), windowHelper: _windowHelper);
        _isUserResized = SizeToContent != SizeToContent.WidthAndHeight;
        SyncWindowChromeState();
        UpdateMorphology(EffectiveWidth);
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e)
        {
            case { Key: Key.Escape }:
            {
                if (ViewModel.TextSearch.IsOpen)
                {
                    ViewModel.TextSearch.CloseSearchCommand.Execute(null);
                }
                else if (TryCancelActivePluginUserInterfaceInput())
                {
                }
                else if (ViewModel.EditingMessageNode is not null)
                {
                    ViewModel.CancelEditing();
                }
                else if (e.KeyModifiers != KeyModifiers.None || !ChatInputArea.TryDismissInputSuggestion())
                {
                    // The window handles Escape in the tunnel before the editor can dismiss its preview.
                    RequestCloaked(true);
                }

                e.Handled = true;
                break;
            }
            case { Key: Key.Up or Key.Down, KeyModifiers: KeyModifiers.None }:
            {
                if (ChatPluginUserInterfaceHost.IsVisible &&
                    ChatInputArea.IsKeyboardFocusWithin &&
                    ChatInputArea.IsInputIdle &&
                    ChatPluginUserInterfaceHost.GetVisualDescendants().OfType<AskQuestionCard>().FirstOrDefault() is { } askCard &&
                    askCard.TryAcceptKeyboardFocusFromInput(e.Key))
                {
                    e.Handled = true;
                }
                break;
            }
            case { Key: Key.G } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                var chatData = ViewModel.ChatContextManager.Current.Data;
                var isTemporaryAllowed = chatData.Metadata.IsTemporary || !chatData.HasHistory;
                var targetTemporary = !chatData.Metadata.IsTemporary;
                if (isTemporaryAllowed && ViewModel.SetTemporaryChatCommand.CanExecute(targetTemporary))
                {
                    ViewModel.SetTemporaryChatCommand.Execute(targetTemporary);
                    e.Handled = true;
                }
                break;
            }
            case { Key: Key.N } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                if (ViewModel.ChatContextManager.CreateNewCommand.CanExecute(null))
                {
                    ViewModel.ChatContextManager.CreateNewCommand.Execute(null);
                    e.Handled = true;
                }
                break;
            }
            case { Key: Key.D } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                if (WindowState is not (WindowState.Maximized or WindowState.FullScreen))
                {
                    IsWindowPinned = !IsWindowPinned;
                    e.Handled = true;
                }
                break;
            }
            case { Key: Key.W } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                RequestCloaked(true);
                e.Handled = true;
                break;
            }
            case { Key: Key.F } when e.KeyModifiers.IsApplicationShortcutModifierOnly(KeyModifiers.Shift):
            {
                HistorySearchToggle.IsChecked = !HistorySearchToggle.IsChecked;
                SwitchHistorySearch();
                e.Handled = true;
                break;
            }
            case { Key: Key.F } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                ViewModel.TextSearch.OpenSearchCommand.Execute(null);
                e.Handled = true;
                break;
            }
            case { Key: Key.H } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                _persistentState.IsChatWindowHistoryOpened = !_persistentState.IsChatWindowHistoryOpened;
                e.Handled = true;
                break;
            }
            case { Key: Key.T } when e.KeyModifiers.IsApplicationShortcutModifierOnly():
            {
                if (ViewModel.Settings.Model.SelectedCustomAssistant is { } assistant)
                {
                    assistant.IsToolCallEnabled = !assistant.IsToolCallEnabled;
                    e.Handled = true;
                }
                break;
            }
        }
    }

    private bool TryCancelActivePluginUserInterfaceInput() =>
        ChatPluginUserInterfaceHost.IsVisible &&
        ChatPluginUserInterfaceHost.GetVisualDescendants().OfType<ConsentDecisionCard>().FirstOrDefault()?.TryCancelReasonInput() is true;

    private void HandleTextSearchFocusRequested(object? sender, EventArgs e)
    {
        Dispatcher.Post(
            () =>
            {
                ChatTextSearchTextBox.Focus();
                ChatTextSearchTextBox.SelectAll();
            },
            DispatcherPriority.Input);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsVisibleProperty || change.Property == WindowStateProperty)
        {
            if (change.Property == IsVisibleProperty)
            {
                ViewModel.IsOpened = IsVisible;
            }
            else if (change.Property == WindowStateProperty)
            {
                SyncWindowChromeState();
                UpdateMorphology(EffectiveWidth);
                InvalidateMeasure();
            }
            var isActive = IsVisible && WindowState != WindowState.Minimized;
            _modelAvailabilityPresenter.SetActive(isActive);
            ChatMessages.SetViewportActive(isActive);

            DisposeHelper.DisposeToDefault(ref _pendingHiddenCompaction);
            if (!isActive)
            {
                ViewModel.CancelSyncDialogs();
                _pendingHiddenCompaction = DispatcherTimer.RunOnce(
                    () =>
                    {
                        _pendingHiddenCompaction = null;
                        if (!IsVisible || WindowState == WindowState.Minimized)
                        {
                            ChatMessages.CompactCurrentViewport();
                        }
                    },
                    TimeSpan.FromSeconds(1));
            }
        }
        else if (change.Property == ExpandedWidthThresholdProperty)
        {
            UpdateMorphology(EffectiveWidth);
        }
        else if (change.Property == SizeToContentProperty)
        {
            if (SizeToContent != SizeToContent.WidthAndHeight)
            {
                _isUserResized = true;
            }
        }
        else if (change.Property == IsWindowPinnedProperty)
        {
            var value = change.GetNewValue<bool>();
            _persistentState.IsChatWindowTopmost = value;
            SyncWindowChromeState();
        }
    }

    private void HandleModelSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModelSettings.SelectedCustomAssistant))
            Dispatcher.PostOnDemand(() => _modelAvailabilityPresenter.SetAssistant(_settings.Model.SelectedCustomAssistant));
    }

    private void HandlePersistentStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PersistentState.IsChatWindowHistoryOpened) &&
            _persistentState.IsChatWindowHistoryOpened)
        {
            ViewModel.ChatContextManager.RefreshHistorySections();
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateMorphology(e.NewSize.Width);
        SyncTopRightChromeSpacers();
    }

    protected override void OnResized(WindowResizedEventArgs e)
    {
        base.OnResized(e);
        UpdateMorphology(e.ClientSize.Width);

#if LINUX
        // A manual resize can be reported as a layout change by the windowing backend.
        if (e.Reason != WindowResizeReason.User &&
            (e.Reason != WindowResizeReason.Layout || SizeToContent != SizeToContent.Manual))
        {
            return;
        }
#else
        if (e.Reason != WindowResizeReason.User) return;
#endif

        if (e.ClientSize.NearlyEquals(new Size(MinWidth, MinHeight)))
        {
            _isUserResized = false;
            SizeToContent = SizeToContent.WidthAndHeight;
        }
        else
        {
            _isUserResized = true;
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var isConstrainedBubble =
            !_isUserResized &&
            WindowState == WindowState.Normal &&
            SizeToContent == SizeToContent.WidthAndHeight;
        if (isConstrainedBubble)
        {
            availableSize = DefaultSize;
        }

        double width = 0;
        double height = 0;

        {
            var visualCount = VisualChildren.Count;
            for (var i = 0; i < visualCount; i++)
            {
                var visual = VisualChildren[i];
                if (visual is not Layoutable layoutable) continue;

                layoutable.Measure(availableSize);
                var childSize = layoutable.DesiredSize;
                if (childSize.Width > width) width = childSize.Width;
                if (childSize.Height > height) height = childSize.Height;
            }
        }

        if (!isConstrainedBubble)
        {
            var clientSize = ClientSize;

            if (!double.IsInfinity(availableSize.Width))
            {
                width = availableSize.Width;
            }
            else
            {
                width = clientSize.Width;
            }

            if (!double.IsInfinity(availableSize.Height))
            {
                height = availableSize.Height;
            }
            else
            {
                height = clientSize.Height;
            }
        }

        return new Size(
            Math.Max(MinWidth, Math.Min(width, MaxWidth)),
            Math.Max(MinHeight, Math.Min(height, MaxHeight)));
    }

    private void UpdateMorphology(double width)
    {
        if (WindowState is WindowState.Maximized or WindowState.FullScreen)
        {
            if (Morphology != ChatWindowMorphology.Expanded)
            {
                Morphology = ChatWindowMorphology.Expanded;
                SyncMorphologyPseudoClasses();
                MorphologyChanged?.Invoke(this, ChatWindowMorphology.Expanded);
            }
            else
            {
                SyncMorphologyPseudoClasses();
            }

            return;
        }

        if (!double.IsFinite(width) || width <= 0)
        {
            SyncMorphologyPseudoClasses();
            return;
        }

        var expandThreshold = Math.Max(MinContentWidth, ExpandedWidthThreshold);
        var collapseThreshold = Math.Max(MinContentWidth, expandThreshold - MorphologyHysteresis);
        var next = Morphology switch
        {
            ChatWindowMorphology.Compact when width >= expandThreshold => ChatWindowMorphology.Expanded,
            ChatWindowMorphology.Expanded when width < collapseThreshold => ChatWindowMorphology.Compact,
            _ => Morphology
        };

        if (next == Morphology)
        {
            SyncMorphologyPseudoClasses();
            return;
        }

        Morphology = next;
        SyncMorphologyPseudoClasses();
        MorphologyChanged?.Invoke(this, next);
    }

    private void SyncMorphologyPseudoClasses()
    {
        PseudoClasses.Set(":compact", Morphology == ChatWindowMorphology.Compact);
        PseudoClasses.Set(":expanded", Morphology == ChatWindowMorphology.Expanded);
    }

    private void SyncWindowChromeState()
    {
        var isMaximizedOrFullScreen = WindowState is WindowState.Maximized or WindowState.FullScreen;
        PseudoClasses.Set(":maximized-chrome", isMaximizedOrFullScreen);
        Topmost = !isMaximizedOrFullScreen && IsWindowPinned;

        MaximizeWindowIcon.Data = WindowState == WindowState.Maximized
            ? Icons.WindowRestore
            : Icons.WindowMaximize;
        SyncTopRightChromeSpacers();
    }

    private void HandleMinimizeWindowClicked(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void HandleMaximizeWindowClicked(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void HandleTopRightChromeSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        SyncTopRightChromeSpacers();
    }

    private void HandleChatInputLayoutSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateChatInputLayoutConstraints();
    }

    private void UpdateChatInputLayoutConstraints()
    {
        var rootHeight = ChatMessageRootPanel.Bounds.Height;
        if (!double.IsFinite(rootHeight) || rootHeight <= 0d)
        {
            return;
        }

        var inputPanelHeight = InputPanel.Bounds.Height + InputPanel.Margin.Top + InputPanel.Margin.Bottom;
        var pluginHostHeight = ChatPluginUserInterfaceHost.IsVisible ? ChatPluginUserInterfaceHost.Bounds.Height : 0d;
        var composerNonEditorHeight = Math.Max(0d, inputPanelHeight - ChatInputArea.ActualEditorHeight - pluginHostHeight);

        var maxPluginHostHeight = Math.Max(
            MinPluginHostHeight,
            rootHeight - composerNonEditorHeight - ChatInputArea.ActualEditorHeight - MinChatMessageAreaHeight);
        if (!double.IsFinite(ChatPluginUserInterfaceHost.MaxHeight) ||
            Math.Abs(ChatPluginUserInterfaceHost.MaxHeight - maxPluginHostHeight) > 0.5d)
        {
            ChatPluginUserInterfaceHost.MaxHeight = maxPluginHostHeight;
        }

        var reservedAboveEditor = ChatPluginUserInterfaceHost.IsVisible
            ? Math.Min(pluginHostHeight + MinChatMessageAreaHeight, Math.Max(MinChatMessageAreaHeight, MinPluginHostHeight))
            : MinChatMessageAreaHeight;
        var maxByRatio = rootHeight * MaxInputEditorHeightRatio;
        var maxByRemaining = rootHeight - composerNonEditorHeight - reservedAboveEditor;
        var maxEditorHeight = Math.Max(ChatInputArea.MinEditorHeight, Math.Min(maxByRatio, maxByRemaining));

        if (!double.IsFinite(ChatInputArea.MaxEditorHeight) ||
            Math.Abs(ChatInputArea.MaxEditorHeight - maxEditorHeight) > 0.5d)
        {
            ChatInputArea.MaxEditorHeight = maxEditorHeight;
        }
    }

    /// <summary>
    /// Opens the agent's conversation on the current branch without changing its execution path.
    /// </summary>
    public void OpenSubagent(Guid agentId)
    {
        var root = ViewModel.ChatContextManager.Current;
        if (!root.Data.Subagents.TryGetValue(agentId, out var data) ||
            !root.Data.IsSubagentOnCurrentBranch(data) ||
            !root.HasNested(data))
        {
            return;
        }

        RightSidebar.OpenTabFromTemplate(SubagentTabId);
        if (RightSidebarContentHost.Child is ChatSubagentSidebar sidebar)
        {
            sidebar.OpenSubagent(root.GetNested(data));
        }
    }

    private IDisposable RegisterSubagentTemplate()
    {
        var manager = ViewModel.ChatContextManager;
        var tab = new ChatRightSidebarTab(
            SubagentTabId,
            new DynamicLocaleKey(LocaleKey.ChatSubagentSidebar_Title),
            () =>
            {
                var view = new ChatSubagentSidebar();
                var binding = view.Bind(ChatSubagentSidebar.ChatContextProperty, manager.WhenValueChanged(x => x.Current));
                return (view, binding);
            });
        var template = new ChatRightSidebarTemplate(tab.Id, tab.TitleKey, () => tab);

        // Switching between chats with subagents rebinds the open view, not the tab.
        var registration = new SerialDisposable();
        var subscription = manager.WhenValueChanged(x => x.Current.HasSubagents)
            .DistinctUntilChanged()
            .ObserveOnAvaloniaDispatcher()
            .Subscribe(hasSubagents =>
            {
                registration.Disposable = hasSubagents ? RightSidebar.RegisterTabTemplate(template) : null;
            });
        return new CompositeDisposable(subscription, registration);
    }

    private void HandleCloseRightSidebarTab(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatRightSidebarTab tab }) return;

        e.Handled = true;
        RightSidebar.CloseTab(tab.Id);
    }

    private void HandleRightSidebarDrawerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Drawer.IsOpenedProperty || e.Property == Drawer.DisplayModeProperty)
        {
            SyncTopRightChromeSpacers();
        }
    }

    private void HandleDrawerSplitterPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Drawer { IsOpened: true, IsResizable: true } drawer ||
            e.ClickCount < 2 ||
            e.GetCurrentPoint(drawer).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed ||
            e.Source is not Visual source)
        {
            return;
        }

        // Handle in Tunnel so Drawer's Bubble press handler captures the reset width if the pointer moves before release,
        // and verify TemplatedParent because RightSidebarDrawer is nested inside LeftSidebarDrawer.
        var thumb = source.FindAncestorOfType<Thumb>(includeSelf: true);
        if (thumb is not { Name: "PART_Splitter" } || !ReferenceEquals(thumb.TemplatedParent, drawer))
        {
            return;
        }

        var defaultWidth = ReferenceEquals(drawer, LeftSidebarDrawer)
            ? PersistentState.DefaultChatWindowHistoryDrawerWidth
            : ReferenceEquals(drawer, RightSidebarDrawer)
                ? PersistentState.DefaultChatWindowRightSidebarDrawerWidth
                : double.NaN;
        if (!double.IsFinite(defaultWidth))
        {
            return;
        }

        var minWidth = drawer.DrawerMinWidth;
        var maxWidth = Math.Max(minWidth, drawer.DrawerMaxWidth);
        drawer.SetCurrentValue(Drawer.DrawerWidthProperty, Math.Clamp(defaultWidth, minWidth, maxWidth));
        e.Handled = true;
    }

    private void HandleRightSidebarTabsPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollViewer scrollViewer || Math.Abs(e.Delta.Y) <= 0.001d)
        {
            return;
        }

        var maxOffsetX = Math.Max(0d, scrollViewer.Extent.Width - scrollViewer.Viewport.Width);
        if (maxOffsetX <= 0d)
        {
            return;
        }

        var nextX = Math.Clamp(scrollViewer.Offset.X - e.Delta.Y * 40d, 0d, maxOffsetX);
        scrollViewer.Offset = new Vector(nextX, scrollViewer.Offset.Y);
        e.Handled = true;
    }

    private void SyncTopRightChromeSpacers()
    {
        if (!TopRightChromeContainer.IsMeasureValid)
        {
            TopRightChromeContainer.Measure(new Size(double.PositiveInfinity, 44d));
        }

        var chromeWidth = double.IsFinite(TopRightChromeContainer.Bounds.Width) && TopRightChromeContainer.Bounds.Width > 0d
            ? TopRightChromeContainer.Bounds.Width
            : TopRightChromeContainer.DesiredSize.Width;
        var reservedWidth = chromeWidth > 0d ? chromeWidth + 4d : 0d;
        var isRightInlineOpened = RightSidebarDrawer.DisplayMode == DrawerDisplayMode.Inline && RightSidebarDrawer.IsOpened;

        TitleBarRightChromeSpacer.Width = isRightInlineOpened ? 0d : reservedWidth;
        RightSidebarRightChromeSpacer.Width = reservedWidth;
    }

    protected override AutomationPeer OnCreateAutomationPeer()
    {
        return new NoneAutomationPeer(this); // Disable automation peer to avoid being detected by self
    }

    void IRecipient<CloakChatWindowMessage>.Receive(CloakChatWindowMessage message)
    {
        Dispatcher.Invoke(() => RequestCloaked(message.IsCloaked));
    }

    void IRecipient<FlashChatWindowMessage>.Receive(FlashChatWindowMessage message)
    {
        // Notifications are presentation-only. A producer may finish after the UI loop has exited.
        Dispatcher.PostOnDemand(() =>
        {
            if (_canCloseWindow) return;
            if (!IsFocused) _windowHelper.RequestUserAttention(this);

            if (!_windowHelper.GetEffectiveVisible(this) && message.Prompt is { Length: > 0 } prompt)
            {
                ShowDesktopNotificationAsync(prompt).Detach(_logger.ToExceptionHandler());
            }
        });
    }

    private async Task ShowDesktopNotificationAsync(string prompt)
    {
        if (await _nativeHelper.ShowDesktopNotificationAsync(prompt).ConfigureAwait(false))
        {
            Dispatcher.PostOnDemand(() =>
            {
                if (!_canCloseWindow) RequestCloaked(false);
            });
        }
    }

    void IRecipient<ApplicationMessage>.Receive(ApplicationMessage message)
    {
        if (message is ShowWindowMessage { Name: ShowWindowMessage.ChatWindow })
        {
            Dispatcher.Invoke(() => RequestCloaked(false));
        }
    }

    /// <summary>
    /// Records a new visibility request before applying it. Advancing the version prevents an earlier
    /// asynchronous capture from restoring the window over this request, even when the requested value is unchanged.
    /// </summary>
    private void RequestCloaked(bool value)
    {
        _cloakInteractionVersion++;
        ApplyCloakedCore(value);
    }

    /// <summary>
    /// Applies visibility without recording a new request. Showing also restores the initial pin mode
    /// when needed and focuses the input. Capture uses this for temporary hiding and version-checked restoration;
    /// ordinary visibility requests should use <see cref="RequestCloaked"/>.
    /// </summary>
    private void ApplyCloakedCore(bool value)
    {
        if (value)
        {
            _windowHelper.SetCloaked(this, true);
        }
        else
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            _windowHelper.SetCloaked(this, false);
            ChatEmptyStateView.RefreshGreeting();
            ChatInputArea.Focus();
        }
    }

    private void HandleHistorySearchClicked(object? sender, RoutedEventArgs e)
    {
        SwitchHistorySearch();
    }

    private void SwitchHistorySearch()
    {
        if (HistorySearchToggle.IsChecked == true)
        {
            _persistentState.IsChatWindowHistoryOpened = true;
            Dispatcher.UIThread.Post(
                () =>
                {
                    HistorySearchBox.Focus();
                    HistorySearchBox.SelectAll();
                },
                DispatcherPriority.Input);
        }
        else
        {
            HistorySearchBox.SetCurrentValue(TextBox.TextProperty, null);
            ViewModel.ChatContextManager.HistorySearchQuery = null;
        }
    }

    private void HandleChatInputAreaPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        if (!ViewModel.AddClipboardCommand.CanExecute(null)) return;

        ViewModel.AddClipboardCommand.Execute(null);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // allow closing only on application or OS shutdown
        // otherwise, Windows will say "Everywhere is preventing shutdown"
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown)
        {
            _canCloseWindow = true;
            base.OnClosing(e);
            return;
        }

        // do not allow closing, just hide the window
        e.Cancel = true;
        RequestCloaked(true);

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!_canCloseWindow)
            Log.ForContext<ChatWindow>().Error("Chat window was closed unexpectedly. This should not happen.");

        DisposeHelper.DisposeToDefault(ref _pendingHiddenCompaction);
        DisposeHelper.DisposeToDefault(ref _dragDropRegistration);
        ChatMessageRootPanel.SizeChanged -= HandleChatInputLayoutSizeChanged;
        InputPanel.SizeChanged -= HandleChatInputLayoutSizeChanged;
        ChatPluginUserInterfaceHost.SizeChanged -= HandleChatInputLayoutSizeChanged;
        TopRightChromeContainer.SizeChanged -= HandleTopRightChromeSizeChanged;
        RightSidebarDrawer.PropertyChanged -= HandleRightSidebarDrawerPropertyChanged;
        LeftSidebarDrawer.RemoveHandler(PointerPressedEvent, HandleDrawerSplitterPointerPressed);
        RightSidebarDrawer.RemoveHandler(PointerPressedEvent, HandleDrawerSplitterPointerPressed);
        _settings.Model.PropertyChanged -= HandleModelSettingsChanged;
        _persistentState.PropertyChanged -= HandlePersistentStateChanged;
        ViewModel.InputFocusRequested -= HandleInputFocusRequested;
        ViewModel.SteerSubmitted -= HandleSteerSubmitted;
        ViewModel.CancelSyncDialogs();
        RightSidebar.Shutdown();
        _subagentTemplate.Dispose();
        _inputNotificationPresenter.Dispose();
        _modelAvailabilityPresenter.Dispose();

        base.OnClosed(e);
    }

    private void HandleInputFocusRequested(object? sender, EventArgs e)
    {
        ChatInputArea.Focus();
    }

    private void HandleSteerSubmitted(object? sender, EventArgs e)
    {
        ChatMessages.ShowLatestCommand.Execute(null);
    }

    private sealed class ChatWindowDragDropHandler(ChatWindow owner) : IDragDropHandler
    {
        public DragDropPreview? Evaluate(DragEventArgs e)
        {
            var hasFiles = e.DataTransfer.Contains(DataFormat.File);
            var hasText = e.DataTransfer.Contains(DataFormat.Text);
            if (!hasFiles && !hasText)
            {
                return null;
            }

            if (hasFiles)
            {
                var files = e.DataTransfer.TryGetFiles();
                if (files?.AsValueEnumerable().Any(TryGetLocalFilePath) is true)
                {
                    if (owner.ViewModel.ChatAttachments.Count >= owner._persistentState.MaxChatAttachmentCount)
                    {
                        return null;
                    }

                    return new DragDropPreview(
                        DragDropEffects.Copy,
                        TablerIconKind.FileUpload,
                        LocaleKey.ChatWindow_DragDrop_Overlay_DropFilesHere.I18N());
                }
            }

            if (hasText)
            {
                return new DragDropPreview(
                    DragDropEffects.Copy,
                    TablerIconKind.Forms,
                    LocaleKey.ChatWindow_DragDrop_Overlay_DropTextHere.I18N());
            }

            return null;
        }

        public async Task HandleDropAsync(DragEventArgs e, CancellationToken cancellationToken)
        {
            if (e.DataTransfer.Contains(DataFormat.File))
            {
                var files = e.DataTransfer.TryGetFiles();
                if (files is null) return;

                var paths = files.Select(item => TryGetLocalFilePath(item, out var path) ? path : null).OfType<string>();
                await owner.ViewModel.AddFilesFromDragDropAsync(paths, cancellationToken);
            }

            if (e.DataTransfer.Contains(DataFormat.Text))
            {
                var text = e.DataTransfer.TryGetText();
                if (string.IsNullOrWhiteSpace(text)) return;

                owner.ChatInputArea.SelectedText = text;
            }
        }
    }

    private static bool TryGetLocalFilePath(IStorageItem storageItem) => TryGetLocalFilePath(storageItem, out _);

    private static bool TryGetLocalFilePath(IStorageItem storageItem, out string localPath)
    {
        if (!storageItem.Path.IsFile || storageItem.TryGetLocalPath() is not { } path)
        {
            localPath = string.Empty;
            return false;
        }

        localPath = path;
        return true;
    }

    private IDisposable? _dragDropRegistration;
}
