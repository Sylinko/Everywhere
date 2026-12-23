using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.I18N;
using Everywhere.Utilities;
using Everywhere.Views;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.Mods.Api.Internal;

/// <summary>
/// Owns all UI-thread-affine Chat extensibility state, host-anchor reconciliation, TitleBar <c>🧩</c>
/// overflow/pinning management, four-level reversible slot mutation, full-height multi-tab right sidebar
/// hosting, left sidebar navigation panels, and companion surface projection for <c>everywhere.api</c>.
/// </summary>
internal sealed class ChatUICoordinator :
    IChatApi,
    IChatUIRegistry,
    IChatRightSidebar,
    IChatSurfaceProjector,
    IChatWindowController
{
    private const double MinProtectedTitleWidth = 96d;

    private readonly ApiSettings _settings;
    private readonly Action _saveSettingsCallback;
    private readonly List<ZoneContributionEntry> _zoneContributions = [];
    private readonly List<MenuItemEntry> _menuItems = [];
    private readonly List<FlyoutSectionEntry> _flyoutSections = [];
    private readonly List<SlotOverrideEntry> _slotOverrides = [];
    private readonly List<SlotDecoratorEntry> _slotDecorators = [];
    private readonly List<LeftSidebarPanelEntry> _leftSidebarPanels = [];
    private readonly List<RightSidebarTabEntry> _rightTabs = [];
    private readonly List<RightSidebarTabTemplateEntry> _rightTabTemplates = [];
    private readonly List<ProjectionSurfaceState> _projections = [];
    private readonly Dictionary<string, RealizedSlotBinding> _primaryWindowSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RealizedSlotBinding> _builtInSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BuiltInAnchorSpec> _builtInAnchors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RealizedMenuSlotBinding> _menuSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RealizedFlyoutSectionBinding> _flyoutSectionBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatSurfaceViewLease> _rightTabViewLeases = new(StringComparer.Ordinal);
    private readonly Dictionary<(Control Control, int DecoratorToken), IDisposable> _activeDecorations = [];
    private readonly Dictionary<ChatTurnFooterPanel, TurnFooterSurfaceState> _turnFooterStates = [];
    private readonly Dictionary<string, IDisposable> _pinnedExtensionWrappers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDisposable> _builtInPinSuppressedSubscriptions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _overflowedExtensionIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _overflowedBuiltInIds = new(StringComparer.Ordinal);
    private readonly List<(string Id, Border Wrapper, RealizedNodeLease Lease)> _titleBarPinnedNodes = [];
    private readonly ApiCompositeDisposable _windowHooks = new();

    private ChatWindow? _window;
    private DockPanel? _titleBarDockPanel;
    private Control? _macTrafficLightsSpacer;
    private Control? _titleBarLeftButtonSpacer;
    private Control? _titleBarRightChromeSpacer;
    private Control? _historyButtonContainer;
    private Control? _titleBarTitleTextBlock;
    private Panel? _titleBarExtensionsHost;
    private StackPanel? _titleBarPinnedPanel;
    private Flyout? _extensionsDrawerFlyout;
    private StackPanel? _extensionsDrawerListPanel;
    private ApiCompositeDisposable? _extensionsDrawerRowLeases;
    private StackPanel? _titleBarActionsPanel;
    private StackPanel? _topRightChromeContainer;
    private ToggleButton? _rightSidebarToggleButton;
    private StackPanel? _leftSidebarHeaderActionsPanel;
    private StackPanel? _leftSidebarFooterPanel;

    private StackPanel? _composerAbovePanel;
    private Panel? _stageOverlayPanel;
    private Panel? _emptyStateSlotHost;
    private ChatEmptyStateView? _chatEmptyStateView;
    private Panel? _emptyStateEvyHost;
    private Control? _emptyStateEvyControl;
    private Panel? _emptyStateStrategiesPanel;
    private Control? _emptyStateStrategiesItemsControl;
    private StackPanel? _emptyStateFooterPanel;
    private DockPanel? _composerLeadingPanel;
    private Button? _addAttachmentButton;
    private ItemsControl? _addAttachmentMenuItemsControl;
    private StackPanel? _composerTrailingPanel;
    private StackPanel? _composerSubmitStopPanel;
    private StackPanel? _contextUsageFlyoutPanel;

    private Drawer? _leftSidebarDrawer;
    private Border? _leftSidebarHeaderHost;
    private DockPanel? _builtInHistoryPanel;
    private Border? _leftSidebarCustomContentHost;
    private string? _activeLeftPanelId;
    private ChatSurfaceViewLease? _activeLeftViewLease;
    private ApiCompositeDisposable? _leftSidebarTabLeases;

    private Drawer? _rightSidebarDrawer;
    private StackPanel? _rightSidebarTabsPanel;
    private Button? _rightSidebarNewTabButton;
    private MenuFlyout? _rightSidebarNewTabFlyout;
    private StackPanel? _rightSidebarActionsPanel;
    private StackPanel? _rightSidebarFooterPanel;
    private Border? _rightSidebarContentHost;
    private string? _activeRightTabId;
    private ApiCompositeDisposable? _rightSidebarTabLeases;
    private bool _hasUserClosedRightSidebarInSession;
    private bool _isUpdatingRightSidebarOpen;
    private bool _isContextUsageFlyoutOpen;

    private ChatMessageItemsControl? _chatMessages;
    private int _nextToken = 1;
    private long _nextSequence = 1;
    private bool _isDisposed;

    /// <inheritdoc />
    public IChatUIRegistry UI => this;

    /// <inheritdoc />
    public IChatRightSidebar RightSidebar => this;

    /// <inheritdoc />
    public IChatSurfaceProjector Projector => this;

    /// <inheritdoc />
    public IChatWindowController Window => this;

    /// <inheritdoc />
    public ChatWindow? ActiveWindow => _window;

    /// <inheritdoc />
    public ChatWindowMorphology Morphology => _window?.Morphology ?? ChatWindowMorphology.Compact;

    /// <inheritdoc />
    bool IChatRightSidebar.IsOpened
    {
        get => RunOnUIThread(() => _rightSidebarDrawer?.IsOpened is true);
        set => SetRightSidebarOpened(value);
    }

    /// <inheritdoc />
    public string? ActiveTabId => RunOnUIThread(() => _activeRightTabId);

    /// <inheritdoc />
    public IReadOnlyList<ChatRightSidebarTabInfo> Tabs => RunOnUIThread(BuildRightSidebarTabSnapshots);

    /// <inheritdoc />
    public event EventHandler<ChatWindowMorphology>? MorphologyChanged;

    /// <inheritdoc />
    public event EventHandler<bool>? IsOpenedChanged;

    /// <inheritdoc />
    public event EventHandler<string?>? ActiveTabChanged;

    /// <inheritdoc />
    public event EventHandler<string>? TabClosed;

    internal ChatUICoordinator(ApiSettings settings, Action saveSettingsCallback)
    {
        _settings = settings;
        _saveSettingsCallback = saveSettingsCallback;
    }

    internal void AttachWindowOnUIThread(ChatWindow? window)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_isDisposed || window is null)
        {
            return;
        }

        _window = window;

        _titleBarDockPanel = window.FindControl<DockPanel>("TitleBarDockPanel");
        _macTrafficLightsSpacer = window.FindControl<Control>("MacTrafficLightsSpacer");
        _titleBarLeftButtonSpacer = window.FindControl<Control>("TitleBarLeftButtonSpacer");
        _titleBarRightChromeSpacer = window.FindControl<Control>("TitleBarRightChromeSpacer");
        _historyButtonContainer = window.FindControl<Control>("HistoryButtonContainer");
        _titleBarTitleTextBlock = window.FindControl<Control>("TitleBarTitleTextBlock");
        _titleBarExtensionsHost = window.FindControl<Panel>("TitleBarExtensionsHost");
        _titleBarActionsPanel = window.FindControl<StackPanel>("TitleBarActionsPanel");
        _topRightChromeContainer = window.FindControl<StackPanel>("TopRightChromeContainer");
        _rightSidebarToggleButton = window.FindControl<ToggleButton>("RightSidebarToggleButton");
        _leftSidebarHeaderActionsPanel = window.FindControl<StackPanel>("SidebarHeaderActionsPanel");
        _leftSidebarFooterPanel = window.FindControl<StackPanel>("SidebarFooterPanel");

        _composerAbovePanel = window.FindControl<StackPanel>("ComposerAbovePanel");
        _stageOverlayPanel = window.FindControl<Panel>("ChatStageOverlayPanel");
        _emptyStateSlotHost = window.FindControl<Panel>("EmptyStateSlotHost");
        _chatEmptyStateView = window.FindControl<ChatEmptyStateView>("ChatEmptyStateView");
        _emptyStateEvyHost = _chatEmptyStateView?.FindControl<Panel>("EmptyStateEvy");
        _emptyStateEvyControl = _chatEmptyStateView?.FindControl<Control>("EmptyStateEvyControl");
        _emptyStateStrategiesPanel = _chatEmptyStateView?.FindControl<Panel>("EmptyStateStrategiesPanel");
        _emptyStateStrategiesItemsControl = _chatEmptyStateView?.FindControl<Control>("EmptyStateStrategiesItemsControl");
        _emptyStateFooterPanel = _chatEmptyStateView?.FindControl<StackPanel>("EmptyStateFooterPanel");
        _composerLeadingPanel = window.FindControl<DockPanel>("ComposerLeadingPanel");
        var addAttachmentButton = window.FindControl<Button>("AddAttachmentButton");
        _addAttachmentButton = addAttachmentButton;
        if (addAttachmentButton?.Flyout is Flyout attachmentFlyout)
        {
            _addAttachmentMenuItemsControl = FindLogicalByName<ItemsControl>(attachmentFlyout.Content, "AddAttachmentMenuItemsControl");
        }

        _composerTrailingPanel = window.FindControl<StackPanel>("ComposerTrailingPanel");
        var contextUsageButton = window.FindControl<Button>("ContextUsageButton");
        _composerSubmitStopPanel = FindSubmitStopPanel(_composerTrailingPanel);
        if (contextUsageButton?.Flyout is Flyout usageFlyout)
        {
            _contextUsageFlyoutPanel = FindLogicalByName<StackPanel>(usageFlyout.Content, "ContextUsageFlyoutPanel");
            EventHandler openedHandler = (_, _) =>
            {
                _isContextUsageFlyoutOpen = true;
                ReconcileContextUsageFlyout();
            };
            EventHandler closedHandler = (_, _) =>
            {
                _isContextUsageFlyoutOpen = false;
                TearDownContextUsageFlyoutDynamicNodes();
            };
            usageFlyout.Opened += openedHandler;
            usageFlyout.Closed += closedHandler;
            _windowHooks.Add(Disposable.Create(() =>
            {
                usageFlyout.Opened -= openedHandler;
                usageFlyout.Closed -= closedHandler;
            }));
        }

        _leftSidebarDrawer = window.FindControl<Drawer>("LeftSidebarDrawer");
        _leftSidebarHeaderHost = window.FindControl<Border>("LeftSidebarHeaderHost");
        _builtInHistoryPanel = window.FindControl<DockPanel>("BuiltInHistoryPanel");
        _leftSidebarCustomContentHost = window.FindControl<Border>("LeftSidebarCustomContentHost");

        _rightSidebarDrawer = window.FindControl<Drawer>("RightSidebarDrawer");
        _rightSidebarTabsPanel = window.FindControl<StackPanel>("RightSidebarTabsPanel");
        _rightSidebarNewTabButton = window.FindControl<Button>("RightSidebarNewTabButton");
        _rightSidebarActionsPanel = window.FindControl<StackPanel>("RightSidebarActionsPanel");
        _rightSidebarFooterPanel = window.FindControl<StackPanel>("RightSidebarFooterPanel");
        _rightSidebarContentHost = window.FindControl<Border>("RightSidebarContentHost");

        _chatMessages = window.FindControl<ChatMessageItemsControl>("ChatMessages");

        InitializeBuiltInExtensionUI();
        RegisterBuiltInAnchors(window, addAttachmentButton, contextUsageButton);
        HookWindowAndDrawerEvents(window);
        AttachExistingTurnFooters();
        ReconcileAll();
    }

    internal void DisposeOnUIThread(bool isProcessExit)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        MorphologyChanged = null;
        IsOpenedChanged = null;
        ActiveTabChanged = null;
        TabClosed = null;

        if (isProcessExit)
        {
            return;
        }

        _windowHooks.Dispose();
        TearDownAllUIMounts();
        _emptyStateSlotHost = null;
        _chatEmptyStateView = null;
        _emptyStateEvyHost = null;
        _emptyStateEvyControl = null;
        _emptyStateStrategiesPanel = null;
        _emptyStateStrategiesItemsControl = null;
        _emptyStateFooterPanel = null;
        _window = null;
    }

    /// <inheritdoc />
    public IDisposable Contribute(
        string zoneId,
        ChatContribution contribution,
        ChatSlotPlacement? placement = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zoneId);
        ArgumentNullException.ThrowIfNull(contribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(contribution.Id);

        if (contribution is not (ChatActionContribution or ChatViewContribution))
        {
            throw new ArgumentException(
                $"Zone contributions must inherit {nameof(ChatActionContribution)} or {nameof(ChatViewContribution)}.",
                nameof(contribution));
        }

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var normalizedZoneId = zoneId.Trim();
            var normalizedId = contribution.Id.Trim();
            foreach (var existing in _zoneContributions)
            {
                if (string.Equals(existing.ZoneId, normalizedZoneId, StringComparison.Ordinal) &&
                    string.Equals(existing.Contribution.Id, normalizedId, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"A contribution with ID '{normalizedId}' is already registered in zone '{normalizedZoneId}'.",
                        nameof(contribution));
                }
            }

            var token = _nextToken++;
            var entry = new ZoneContributionEntry(
                token,
                _nextSequence++,
                normalizedZoneId,
                contribution,
                placement ?? ChatSlotPlacement.Default);
            _zoneContributions.Add(entry);
            ReconcileZone(normalizedZoneId);
            ReconcileProjectionsForZone(normalizedZoneId);
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable ContributeMenuItem(
        string menuSlotId,
        ChatMenuItemContribution item,
        ChatSlotPlacement? placement = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(menuSlotId);
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Id);

        var normalizedSlot = menuSlotId.Trim();
        if (!string.Equals(normalizedSlot, ChatSlotIds.ComposerAttachmentsMenu, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Unknown extensible menu slot '{menuSlotId}'.", nameof(menuSlotId));
        }

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var normalizedId = item.Id.Trim();
            foreach (var existing in _menuItems)
            {
                if (string.Equals(existing.MenuSlotId, normalizedSlot, StringComparison.Ordinal) &&
                    string.Equals(existing.Item.Id, normalizedId, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Menu item '{normalizedId}' is already registered in '{normalizedSlot}'.",
                        nameof(item));
                }
            }

            var token = _nextToken++;
            _menuItems.Add(new MenuItemEntry(token, _nextSequence++, normalizedSlot, item, placement ?? ChatSlotPlacement.Default));
            ReconcileAttachmentsMenu();
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable ContributeFlyoutSection(
        string flyoutSlotId,
        ChatFlyoutSectionContribution section,
        ChatSlotPlacement? placement = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flyoutSlotId);
        ArgumentNullException.ThrowIfNull(section);
        ArgumentException.ThrowIfNullOrWhiteSpace(section.Id);

        var normalizedSlot = flyoutSlotId.Trim();
        if (!string.Equals(normalizedSlot, ChatSlotIds.ComposerContextUsageFlyout, StringComparison.Ordinal))
        {
            throw new ArgumentException($"Unknown extensible flyout slot '{flyoutSlotId}'.", nameof(flyoutSlotId));
        }

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var normalizedId = section.Id.Trim();
            foreach (var existing in _flyoutSections)
            {
                if (string.Equals(existing.FlyoutSlotId, normalizedSlot, StringComparison.Ordinal) &&
                    string.Equals(existing.Section.Id, normalizedId, StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Flyout section '{normalizedId}' is already registered in '{normalizedSlot}'.",
                        nameof(section));
                }
            }

            var token = _nextToken++;
            _flyoutSections.Add(new FlyoutSectionEntry(token, _nextSequence++, normalizedSlot, section, placement ?? ChatSlotPlacement.Default));
            if (_isContextUsageFlyoutOpen)
            {
                ReconcileContextUsageFlyout();
            }

            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable OverrideSlot(string targetSlotId, ChatSlotOverride overrideSpec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSlotId);
        ArgumentNullException.ThrowIfNull(overrideSpec);
        ArgumentException.ThrowIfNullOrWhiteSpace(overrideSpec.OverrideId);
        ArgumentNullException.ThrowIfNull(overrideSpec.Replacement);

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();
            var token = _nextToken++;
            var normalizedTarget = targetSlotId.Trim();
            _slotOverrides.Add(new SlotOverrideEntry(token, _nextSequence++, normalizedTarget, overrideSpec));
            ReconcileForTargetSlot(normalizedTarget);
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable DecorateSlot(string targetSlotId, ChatSlotDecorator decorator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetSlotId);
        ArgumentNullException.ThrowIfNull(decorator);
        ArgumentException.ThrowIfNullOrWhiteSpace(decorator.DecoratorId);
        ArgumentNullException.ThrowIfNull(decorator.Attach);

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();
            var token = _nextToken++;
            var normalizedTarget = targetSlotId.Trim();
            _slotDecorators.Add(new SlotDecoratorEntry(token, _nextSequence++, normalizedTarget, decorator));
            ReconcileForTargetSlot(normalizedTarget);
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable RegisterLeftSidebarPanel(ChatLeftSidebarPanelDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentException.ThrowIfNullOrWhiteSpace(descriptor.Id);
        ArgumentNullException.ThrowIfNull(descriptor.TitleKey);
        ArgumentNullException.ThrowIfNull(descriptor.ViewFactory);

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var normalizedId = descriptor.Id.Trim();
            foreach (var existing in _leftSidebarPanels)
            {
                if (string.Equals(existing.Descriptor.Id, normalizedId, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"A left sidebar panel with ID '{normalizedId}' is already registered.", nameof(descriptor));
                }
            }

            var token = _nextToken++;
            _leftSidebarPanels.Add(new LeftSidebarPanelEntry(token, _nextSequence++, descriptor));
            ReconcileLeftSidebar();
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable OpenTab(ChatRightSidebarTabDescriptor tab, bool shouldActivate = true)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentException.ThrowIfNullOrWhiteSpace(tab.Id);
        ArgumentNullException.ThrowIfNull(tab.TitleKey);
        ArgumentNullException.ThrowIfNull(tab.ViewFactory);

        return RunOnUIThread(() => OpenTabCore(tab, templateToken: null, shouldActivate));
    }

    /// <inheritdoc />
    public bool ActivateTab(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        var normalizedId = tabId.Trim();

        return RunOnUIThread(() =>
        {
            if (_isDisposed || !HasRightTab(normalizedId))
            {
                return false;
            }

            SetActiveRightTabAndOpen(normalizedId);
            return true;
        });
    }

    /// <inheritdoc />
    public bool CloseTab(string tabId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tabId);
        var normalizedId = tabId.Trim();

        return RunOnUIThread(() =>
        {
            if (_isDisposed)
            {
                return false;
            }

            var index = FindRightTabIndex(normalizedId);
            if (index < 0 || !_rightTabs[index].Descriptor.IsClosable)
            {
                return false;
            }

            RemoveRightTabAt(index, raiseTabClosed: true);
            return true;
        });
    }

    /// <inheritdoc />
    public IDisposable RegisterTabTemplate(ChatRightSidebarTabTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrWhiteSpace(template.TemplateId);
        ArgumentNullException.ThrowIfNull(template.TitleKey);
        ArgumentNullException.ThrowIfNull(template.CreateTab);

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var normalizedId = template.TemplateId.Trim();
            foreach (var existing in _rightTabTemplates)
            {
                if (string.Equals(existing.Template.TemplateId, normalizedId, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"A right sidebar tab template with ID '{normalizedId}' is already registered.", nameof(template));
                }
            }

            var token = _nextToken++;
            _rightTabTemplates.Add(new RightSidebarTabTemplateEntry(token, _nextSequence++, template));
            ReconcileRightSidebar();
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public IDisposable MountZone(
        string zoneId,
        ChatSurfaceContext surfaceContext,
        Panel targetContainer,
        ChatSurfaceProjectionOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zoneId);
        ArgumentNullException.ThrowIfNull(surfaceContext);
        ArgumentNullException.ThrowIfNull(targetContainer);

        return RunOnUIThread(() =>
        {
            ThrowIfDisposed();

            var token = _nextToken++;
            var projection = new ProjectionSurfaceState(token, zoneId.Trim(), surfaceContext, targetContainer, options);
            _projections.Add(projection);
            ReconcileProjection(projection);
            return new ApiRegistrationHandle(this, token);
        });
    }

    /// <inheritdoc />
    public Control? TryGetSlotControl(string slotId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(slotId);

        var normalizedId = slotId.Trim();
        return RunOnUIThread(() =>
        {
            if (_isDisposed || _window is null)
            {
                return null;
            }

            if (_builtInSlots.TryGetValue(normalizedId, out var builtInOverride))
            {
                return builtInOverride.Lease.SlotTargetControl;
            }

            if (_builtInAnchors.TryGetValue(normalizedId, out var builtInAnchor))
            {
                return builtInAnchor.TargetControl;
            }

            return _primaryWindowSlots.TryGetValue(normalizedId, out var contributedSlot)
                ? contributedSlot.Lease.SlotTargetControl
                : null;
        });
    }

    /// <inheritdoc />
    public Panel? TryGetZoneHost(string zoneId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zoneId);

        var normalizedZoneId = zoneId.Trim();
        return RunOnUIThread(() =>
        {
            if (_isDisposed || _window is null)
            {
                return null;
            }

            return normalizedZoneId switch
            {
                ChatSlotIds.TitleBarExtensions => _titleBarExtensionsHost,
                ChatSlotIds.TitleBarActions => _titleBarActionsPanel,
                ChatSlotIds.LeftSidebarHeader => _leftSidebarHeaderActionsPanel,
                ChatSlotIds.LeftSidebarContent => _builtInHistoryPanel,
                ChatSlotIds.LeftSidebarFooter => _leftSidebarFooterPanel,
                ChatSlotIds.RightSidebarTabs => _rightSidebarTabsPanel,
                ChatSlotIds.RightSidebarActions => _rightSidebarActionsPanel,
                ChatSlotIds.RightSidebarFooter => _rightSidebarFooterPanel,
                ChatSlotIds.ComposerAbove => _composerAbovePanel,
                ChatSlotIds.ComposerLeading => _composerLeadingPanel,
                ChatSlotIds.ComposerTrailing => _composerTrailingPanel,
                ChatSlotIds.StageOverlay => _stageOverlayPanel,
                ChatSlotIds.EmptyStateFooter => _emptyStateFooterPanel,
                _ => null
            };
        });
    }

    /// <inheritdoc />
    public void MinimizeToTaskbar()
    {
        RunOnUIThread(() =>
        {
            if (_window is not null)
            {
                _window.WindowState = WindowState.Minimized;
            }
        });
    }

    /// <inheritdoc />
    public void SetLeftSidebarOpened(bool isOpened)
    {
        RunOnUIThread(() =>
        {
            if (_leftSidebarDrawer is not null)
            {
                _leftSidebarDrawer.IsOpened = isOpened;
            }
        });
    }

    /// <inheritdoc />
    public void SetRightSidebarOpened(bool isOpened)
    {
        RunOnUIThread(() =>
        {
            if (_rightSidebarDrawer is null)
            {
                return;
            }

            _hasUserClosedRightSidebarInSession = !isOpened;
            _isUpdatingRightSidebarOpen = true;
            try
            {
                _rightSidebarDrawer.IsOpened = isOpened;
            }
            finally
            {
                _isUpdatingRightSidebarOpen = false;
            }

            ReconcileRightSidebar();
        });
    }

    internal IReadOnlyList<ExtensionSettingsSnapshot> GetExtensionSettingsSnapshots()
    {
        var list = new List<ExtensionSettingsSnapshot>();
        foreach (var entry in _zoneContributions)
        {
            if (string.Equals(entry.ZoneId, ChatSlotIds.TitleBarExtensions, StringComparison.Ordinal))
            {
                list.Add(new ExtensionSettingsSnapshot(
                    entry.Contribution.Id,
                    entry.Contribution.TitleKey,
                    IsExtensionPinned(entry.Contribution)));
            }
        }

        foreach (var builtIn in GetPinnableBuiltInSpecs())
        {
            list.Add(new ExtensionSettingsSnapshot(
                builtIn.SlotId,
                new DynamicLocaleKey(builtIn.TitleKey),
                IsBuiltInControlPinned(builtIn.SlotId)));
        }

        return list;
    }

    internal IReadOnlyList<SlotRuleSnapshot> GetSlotRuleSnapshots()
    {
        var list = new List<SlotRuleSnapshot>(_slotOverrides.Count + _slotDecorators.Count);
        foreach (var ov in _slotOverrides)
        {
            list.Add(new SlotRuleSnapshot(ov.TargetSlotId, ov.Override.OverrideId, ov.Override.Priority, IsOverride: true));
        }

        foreach (var dec in _slotDecorators)
        {
            list.Add(new SlotRuleSnapshot(dec.TargetSlotId, dec.Decorator.DecoratorId, dec.Decorator.Priority, IsOverride: false));
        }

        return list;
    }

    internal void SetExtensionPinned(string contributionId, bool isPinned)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetExtensionPinned(contributionId, isPinned));
            return;
        }

        var nextOverrides = new Dictionary<string, bool>(_settings.ExtensionPinOverrides, StringComparer.Ordinal)
        {
            [contributionId] = isPinned
        };
        _settings.ExtensionPinOverrides = nextOverrides;

        var nextOrder = new List<string>(_settings.PinnedExtensionOrder);
        if (isPinned)
        {
            if (!nextOrder.Contains(contributionId, StringComparer.Ordinal))
            {
                nextOrder.Add(contributionId);
            }
        }
        else
        {
            nextOrder.Remove(contributionId);
        }

        _settings.PinnedExtensionOrder = nextOrder;
        _saveSettingsCallback();
        ReconcileTitleBarExtensions();
        RefreshExtensionsDrawerIfOpen();
    }

    internal void ResetExtensionPins()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ResetExtensionPins);
            return;
        }

        _settings.ExtensionPinOverrides = new Dictionary<string, bool>(StringComparer.Ordinal);
        _settings.PinnedExtensionOrder = [];
        _saveSettingsCallback();
        ReconcileTitleBarExtensions();
        RefreshExtensionsDrawerIfOpen();
    }

    internal void UnregisterOnUIThread(int token)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_isDisposed)
        {
            return;
        }

        for (var i = 0; i < _zoneContributions.Count; i++)
        {
            if (_zoneContributions[i].Token == token)
            {
                var zoneId = _zoneContributions[i].ZoneId;
                _zoneContributions.RemoveAt(i);
                ReconcileZone(zoneId);
                ReconcileProjectionsForZone(zoneId);
                return;
            }
        }

        for (var i = 0; i < _menuItems.Count; i++)
        {
            if (_menuItems[i].Token == token)
            {
                _menuItems.RemoveAt(i);
                ReconcileAttachmentsMenu();
                return;
            }
        }

        for (var i = 0; i < _flyoutSections.Count; i++)
        {
            if (_flyoutSections[i].Token == token)
            {
                _flyoutSections.RemoveAt(i);
                if (_isContextUsageFlyoutOpen)
                {
                    ReconcileContextUsageFlyout();
                }

                return;
            }
        }

        for (var i = 0; i < _slotOverrides.Count; i++)
        {
            if (_slotOverrides[i].Token == token)
            {
                var targetSlotId = _slotOverrides[i].TargetSlotId;
                _slotOverrides.RemoveAt(i);
                ReconcileForTargetSlot(targetSlotId);
                return;
            }
        }

        for (var i = 0; i < _slotDecorators.Count; i++)
        {
            if (_slotDecorators[i].Token == token)
            {
                var targetSlotId = _slotDecorators[i].TargetSlotId;
                _slotDecorators.RemoveAt(i);
                RemoveDecorationsByDecoratorToken(token);
                ReconcileForTargetSlot(targetSlotId);
                return;
            }
        }

        for (var i = 0; i < _leftSidebarPanels.Count; i++)
        {
            if (_leftSidebarPanels[i].Token == token)
            {
                _leftSidebarPanels.RemoveAt(i);
                ReconcileLeftSidebar();
                return;
            }
        }

        for (var i = 0; i < _rightTabs.Count; i++)
        {
            if (_rightTabs[i].Token == token)
            {
                RemoveRightTabAt(i, raiseTabClosed: false);
                return;
            }
        }

        for (var i = 0; i < _rightTabTemplates.Count; i++)
        {
            if (_rightTabTemplates[i].Token == token)
            {
                _rightTabTemplates.RemoveAt(i);
                var removedAny = false;
                for (var tabIdx = _rightTabs.Count - 1; tabIdx >= 0; tabIdx--)
                {
                    if (_rightTabs[tabIdx].TemplateToken == token)
                    {
                        RemoveRightTabAt(tabIdx, raiseTabClosed: false, skipReconcile: true);
                        removedAny = true;
                    }
                }

                if (removedAny || _rightTabTemplates.Count >= 0)
                {
                    ReconcileRightSidebar();
                }

                return;
            }
        }

        for (var i = 0; i < _projections.Count; i++)
        {
            if (_projections[i].Token == token)
            {
                var projection = _projections[i];
                _projections.RemoveAt(i);
                DisposeProjection(projection);
                return;
            }
        }
    }

    private void InitializeBuiltInExtensionUI()
    {
        if (_titleBarExtensionsHost is not null)
        {
            var pinnedPanel = new StackPanel
            {
                Name = "PART_ApiTitleBarPinnedPanel",
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };

            var flyout = new Flyout
            {
                Placement = PlacementMode.BottomEdgeAlignedRight
            };
            var listPanel = new StackPanel
            {
                Spacing = 6
            };
            var headerBlock = new TextBlock
            {
                FontWeight = FontWeight.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            var headerSub = headerBlock.Bind(TextBlock.TextProperty, new DynamicLocaleKey(LocaleKey.Api_ExtensionsDrawer_Header));
            var outerPanel = new StackPanel
            {
                Width = 260,
                Margin = new Thickness(12),
                Spacing = 6
            };
            outerPanel.Children.Add(headerBlock);
            outerPanel.Children.Add(new ScrollViewer
            {
                MaxHeight = 320,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = listPanel
            });
            flyout.Content = outerPanel;

            EventHandler openedHandler = (_, _) => PopulateExtensionsDrawer();
            EventHandler closedHandler = (_, _) => DisposeExtensionsDrawerRows();
            flyout.Opened += openedHandler;
            flyout.Closed += closedHandler;

            var drawerButton = new Button
            {
                Name = "PART_ApiExtensionsDrawerButton",
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TablerIcon
                {
                    Kind = TablerIconKind.Puzzle,
                    Size = 16
                }
            };
            drawerButton.Classes.Add("TitleBar");
            WindowDecorationProperties.SetElementRole(drawerButton, WindowDecorationsElementRole.User);
            var tipSub = drawerButton.Bind(ToolTip.TipProperty, new DynamicLocaleKey(LocaleKey.Api_ExtensionsButton_ToolTip));
            FlyoutBase.SetAttachedFlyout(drawerButton, flyout);

            EventHandler<RoutedEventArgs> clickHandler = (_, _) => FlyoutBase.ShowAttachedFlyout(drawerButton);
            drawerButton.Click += clickHandler;

            var root = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center
            };
            root.Children.Add(pinnedPanel);
            root.Children.Add(drawerButton);

            _titleBarPinnedPanel = pinnedPanel;
            _extensionsDrawerFlyout = flyout;
            _extensionsDrawerListPanel = listPanel;
            _titleBarExtensionsHost.Children.Add(root);

            _windowHooks.Add(Disposable.Create(() =>
            {
                drawerButton.Click -= clickHandler;
                flyout.Opened -= openedHandler;
                flyout.Closed -= closedHandler;
                DisposeExtensionsDrawerRows();
                headerSub.Dispose();
                tipSub.Dispose();
                flyout.Hide();
                flyout.Content = null;
                FlyoutBase.SetAttachedFlyout(drawerButton, null);
                _titleBarExtensionsHost.Children.Remove(root);
                _titleBarExtensionsHost.IsVisible = false;
            }));
        }

        if (_rightSidebarToggleButton is { } rightToggle)
        {
            EventHandler<RoutedEventArgs> toggleHandler = (_, _) =>
            {
                SetRightSidebarOpened(rightToggle.IsChecked is true);
            };
            rightToggle.Click += toggleHandler;

            _windowHooks.Add(Disposable.Create(() =>
            {
                rightToggle.Click -= toggleHandler;
                rightToggle.IsVisible = false;
                rightToggle.IsChecked = false;
            }));
        }

        if (_rightSidebarNewTabButton is { } newTabButton)
        {
            var menuFlyout = new MenuFlyout
            {
                Placement = PlacementMode.BottomEdgeAlignedRight
            };
            _rightSidebarNewTabFlyout = menuFlyout;
            EventHandler closedHandler = (_, _) => menuFlyout.Items.Clear();
            menuFlyout.Closed += closedHandler;
            EventHandler<RoutedEventArgs> clickHandler = (_, _) => PopulateAndShowRightSidebarNewTabMenu();
            newTabButton.Click += clickHandler;

            _windowHooks.Add(Disposable.Create(() =>
            {
                newTabButton.Click -= clickHandler;
                menuFlyout.Closed -= closedHandler;
                menuFlyout.Hide();
                menuFlyout.Items.Clear();
                FlyoutBase.SetAttachedFlyout(newTabButton, null);
                newTabButton.IsVisible = false;
                _rightSidebarNewTabFlyout = null;
            }));
        }
    }

    private void RegisterBuiltInAnchors(
        ChatWindow window,
        Button? addAttachmentButton,
        Button? contextUsageButton)
    {
        if (_titleBarDockPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.TitleBarActions, ChatSlotIds.BuiltInTitleBarTitle, _titleBarTitleTextBlock, _titleBarDockPanel);
        }

        if (_titleBarActionsPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.TitleBarActions, ChatSlotIds.BuiltInTitleBarUpdate, window.FindControl<Control>("SoftwareUpdateButton"), _titleBarActionsPanel);
            AddBuiltInAnchor(ChatSlotIds.TitleBarActions, ChatSlotIds.BuiltInTitleBarTemporary, window.FindControl<Control>("TemporaryChatButton"), _titleBarActionsPanel);
            AddBuiltInAnchor(
                ChatSlotIds.TitleBarActions,
                ChatSlotIds.BuiltInLeftSidebarToggle,
                _historyButtonContainer,
                _historyButtonContainer?.Parent as Panel,
                window.FindControl<Control>("HistoryButton"));
        }

        if (_topRightChromeContainer is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.TitleBarActions, ChatSlotIds.BuiltInTitleBarPin, window.FindControl<Control>("PinWindowButton"), _topRightChromeContainer);
            AddBuiltInAnchor(ChatSlotIds.RightSidebarActions, ChatSlotIds.BuiltInRightSidebarToggle, _rightSidebarToggleButton, _topRightChromeContainer);
        }

        if (_leftSidebarHeaderActionsPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.LeftSidebarHeader, ChatSlotIds.BuiltInLeftSidebarNewChat, window.FindControl<Control>("CreateNewChatButton"), _leftSidebarHeaderActionsPanel);
        }

        if (_leftSidebarFooterPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.LeftSidebarFooter, ChatSlotIds.BuiltInLeftSidebarSettings, window.FindControl<Control>("OpenSettingsButton"), _leftSidebarFooterPanel);
        }

        if (_composerLeadingPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.ComposerLeading, ChatSlotIds.BuiltInComposerAttachments, addAttachmentButton, _composerLeadingPanel);
            AddBuiltInAnchor(ChatSlotIds.ComposerLeading, ChatSlotIds.BuiltInComposerAssistant, window.FindControl<Control>("CustomAssistantSelector"), _composerLeadingPanel);
            AddBuiltInAnchor(ChatSlotIds.ComposerLeading, ChatSlotIds.BuiltInComposerApproval, window.FindControl<Control>("ToolApprovalSelector"), _composerLeadingPanel);
        }

        if (_composerTrailingPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.ComposerTrailing, ChatSlotIds.BuiltInComposerContextUsage, contextUsageButton, _composerTrailingPanel);
            if (_composerSubmitStopPanel is not null)
            {
                AddBuiltInAnchor(
                    ChatSlotIds.ComposerTrailing,
                    ChatSlotIds.BuiltInComposerSubmit,
                    window.FindControl<Control>("PART_PrimaryComposerSlot"),
                    _composerSubmitStopPanel,
                    window.FindControl<Control>("PART_PrimaryComposerButton"));
                AddBuiltInAnchor(
                    ChatSlotIds.ComposerTrailing,
                    ChatSlotIds.BuiltInComposerStop,
                    window.FindControl<Control>("PART_StopComposerSlot"),
                    _composerSubmitStopPanel,
                    window.FindControl<Control>("PART_StopComposerButton"));
            }
        }

        if (_addAttachmentMenuItemsControl is not null)
        {
            AddBuiltInAnchor(
                ChatSlotIds.ComposerAttachmentsMenu,
                ChatSlotIds.BuiltInAttachmentsVisualElement,
                FindMenuItem(_addAttachmentMenuItemsControl, "PickVisualElementMenuItem"),
                null);
            AddBuiltInAnchor(
                ChatSlotIds.ComposerAttachmentsMenu,
                ChatSlotIds.BuiltInAttachmentsScreenshot,
                FindMenuItem(_addAttachmentMenuItemsControl, "TakeScreenshotMenuItem"),
                null);
            AddBuiltInAnchor(
                ChatSlotIds.ComposerAttachmentsMenu,
                ChatSlotIds.BuiltInAttachmentsClipboard,
                FindMenuItem(_addAttachmentMenuItemsControl, "PasteClipboardMenuItem"),
                null);
            AddBuiltInAnchor(
                ChatSlotIds.ComposerAttachmentsMenu,
                ChatSlotIds.BuiltInAttachmentsFile,
                FindMenuItem(_addAttachmentMenuItemsControl, "AttachFileMenuItem"),
                null);
        }

        if (_emptyStateSlotHost is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.EmptyStateFooter, ChatSlotIds.BuiltInEmptyState, _chatEmptyStateView, _emptyStateSlotHost);
        }

        if (_emptyStateEvyHost is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.EmptyStateFooter, ChatSlotIds.BuiltInEmptyStateAvatar, _emptyStateEvyControl, _emptyStateEvyHost);
        }

        if (_emptyStateStrategiesPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.EmptyStateFooter, ChatSlotIds.BuiltInEmptyStateStrategies, _emptyStateStrategiesItemsControl, _emptyStateStrategiesPanel);
        }

        if (_contextUsageFlyoutPanel is not null)
        {
            AddBuiltInAnchor(
                ChatSlotIds.ComposerContextUsageFlyout,
                ChatSlotIds.BuiltInContextUsageSummary,
                FindLogicalByName<Control>(_contextUsageFlyoutPanel, "ContextUsageSummarySection"),
                _contextUsageFlyoutPanel);
            AddBuiltInAnchor(
                ChatSlotIds.ComposerContextUsageFlyout,
                ChatSlotIds.BuiltInContextUsageCompact,
                FindLogicalByName<Control>(_contextUsageFlyoutPanel, "CompactContextButton"),
                _contextUsageFlyoutPanel);
        }
    }

    private void AddBuiltInAnchor(
        string zoneId,
        string slotId,
        Control? visualElement,
        Panel? ownerPanel,
        Control? targetControl = null)
    {
        if (visualElement is null)
        {
            return;
        }

        _builtInAnchors[slotId] = new BuiltInAnchorSpec(
            zoneId,
            slotId,
            visualElement,
            targetControl ?? visualElement,
            ownerPanel);
    }

    private void HookWindowAndDrawerEvents(ChatWindow window)
    {
        EventHandler<ChatWindowMorphology> morphologyHandler = (_, morphology) =>
        {
            MorphologyChanged?.Invoke(this, morphology);
            RefreshAfterMorphologyChange(morphology);
        };
        window.MorphologyChanged += morphologyHandler;
        _windowHooks.Add(Disposable.Create(() => window.MorphologyChanged -= morphologyHandler));

        EventHandler<SizeChangedEventArgs> titleBarSizeHandler = (_, _) => RecalculateTitleBarOverflow();
        if (_titleBarDockPanel is not null)
        {
            _titleBarDockPanel.SizeChanged += titleBarSizeHandler;
            _windowHooks.Add(Disposable.Create(() => _titleBarDockPanel.SizeChanged -= titleBarSizeHandler));
        }

        if (_titleBarDockPanel is not null)
        {
            AddBuiltInAnchor(ChatSlotIds.TitleBarActions, ChatSlotIds.BuiltInTitleBarTitle, _titleBarTitleTextBlock, _titleBarDockPanel);
        }

        if (_titleBarActionsPanel is not null)
        {
            _titleBarActionsPanel.SizeChanged += titleBarSizeHandler;
            _windowHooks.Add(Disposable.Create(() => _titleBarActionsPanel.SizeChanged -= titleBarSizeHandler));
        }

        if (_topRightChromeContainer is not null)
        {
            _topRightChromeContainer.SizeChanged += titleBarSizeHandler;
            _windowHooks.Add(Disposable.Create(() => _topRightChromeContainer.SizeChanged -= titleBarSizeHandler));
        }

        if (_leftSidebarDrawer is not null)
        {
            EventHandler<AvaloniaPropertyChangedEventArgs> leftChanged = (_, args) =>
            {
                if (args.Property == Drawer.IsOpenedProperty)
                {
                    ReconcileLeftSidebar();
                    RecalculateTitleBarOverflow();
                }
                else if (args.Property == Drawer.DisplayModeProperty ||
                         args.Property == Drawer.DrawerWidthProperty)
                {
                    RecalculateTitleBarOverflow();
                }
            };
            _leftSidebarDrawer.PropertyChanged += leftChanged;
            _windowHooks.Add(Disposable.Create(() => _leftSidebarDrawer.PropertyChanged -= leftChanged));
        }

        EventHandler<AvaloniaPropertyChangedEventArgs> windowStateChanged = (_, args) =>
        {
            if (args.Property == Avalonia.Controls.Window.WindowStateProperty)
            {
                RecalculateTitleBarOverflow();
            }
        };
        window.PropertyChanged += windowStateChanged;
        _windowHooks.Add(Disposable.Create(() => window.PropertyChanged -= windowStateChanged));

        if (_rightSidebarDrawer is not null)
        {
            EventHandler<AvaloniaPropertyChangedEventArgs> rightChanged = (_, args) =>
            {
                if (args.Property == Drawer.IsOpenedProperty)
                {
                    var isOpened = _rightSidebarDrawer.IsOpened;
                    if (!_isUpdatingRightSidebarOpen && !isOpened)
                    {
                        _hasUserClosedRightSidebarInSession = true;
                    }

                    if (_rightSidebarToggleButton is not null)
                    {
                        _rightSidebarToggleButton.IsChecked = isOpened;
                    }

                    ReconcileRightSidebar();
                    RecalculateTitleBarOverflow();
                    IsOpenedChanged?.Invoke(this, isOpened);
                }
                else if (args.Property == Drawer.DisplayModeProperty ||
                         args.Property == Drawer.DrawerWidthProperty)
                {
                    RecalculateTitleBarOverflow();
                }
            };
            _rightSidebarDrawer.PropertyChanged += rightChanged;
            _windowHooks.Add(Disposable.Create(() => _rightSidebarDrawer.PropertyChanged -= rightChanged));
        }

        if (_chatMessages is not null)
        {
            EventHandler<ChatTurnFooterPanel> attachedHandler = (_, panel) => OnTurnFooterAttached(panel);
            EventHandler<ChatTurnFooterPanel> detachedHandler = (_, panel) => OnTurnFooterDetached(panel);
            _chatMessages.TurnFooterAttached += attachedHandler;
            _chatMessages.TurnFooterDetached += detachedHandler;
            _windowHooks.Add(Disposable.Create(() =>
            {
                _chatMessages.TurnFooterAttached -= attachedHandler;
                _chatMessages.TurnFooterDetached -= detachedHandler;
            }));
        }
    }

    private void AttachExistingTurnFooters()
    {
        if (_chatMessages is null)
        {
            return;
        }

        foreach (var footer in _chatMessages.RealizedTurnFooters)
        {
            OnTurnFooterAttached(footer);
        }
    }

    private void ReconcileAll()
    {
        ReconcileTitleBarExtensions();
        ReconcileLinearZone(ChatSlotIds.LeftSidebarHeader, _leftSidebarHeaderActionsPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.LeftSidebarFooter, _leftSidebarFooterPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.TitleBarActions, _titleBarActionsPanel, isTitleBarButton: true);
        ReconcileLinearZone(ChatSlotIds.RightSidebarActions, _rightSidebarActionsPanel, isTitleBarButton: true);
        ReconcileLinearZone(ChatSlotIds.RightSidebarFooter, _rightSidebarFooterPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.ComposerAbove, _composerAbovePanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.ComposerLeading, _composerLeadingPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.ComposerTrailing, _composerTrailingPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.StageOverlay, _stageOverlayPanel, isTitleBarButton: false);
        ReconcileLinearZone(ChatSlotIds.EmptyStateFooter, _emptyStateFooterPanel, isTitleBarButton: false);
        ReconcileAttachmentsMenu();
        if (_isContextUsageFlyoutOpen)
        {
            ReconcileContextUsageFlyout();
        }

        ReconcileTurnFooters();
        ReconcileLeftSidebar();
        ReconcileRightSidebar();
        ReconcileAllProjections();
    }

    private void ReconcileZone(string zoneId)
    {
        switch (zoneId)
        {
            case ChatSlotIds.TitleBarExtensions:
                ReconcileTitleBarExtensions();
                break;
            case ChatSlotIds.LeftSidebarHeader:
                ReconcileLinearZone(zoneId, _leftSidebarHeaderActionsPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.LeftSidebarFooter:
                ReconcileLinearZone(zoneId, _leftSidebarFooterPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.TitleBarActions:
                ReconcileLinearZone(zoneId, _titleBarActionsPanel, isTitleBarButton: true);
                break;
            case ChatSlotIds.RightSidebarActions:
                ReconcileLinearZone(zoneId, _rightSidebarActionsPanel, isTitleBarButton: true);
                break;
            case ChatSlotIds.RightSidebarFooter:
                ReconcileLinearZone(zoneId, _rightSidebarFooterPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.ComposerAbove:
                ReconcileLinearZone(zoneId, _composerAbovePanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.ComposerLeading:
                ReconcileLinearZone(zoneId, _composerLeadingPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.ComposerTrailing:
                ReconcileLinearZone(zoneId, _composerTrailingPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.StageOverlay:
                ReconcileLinearZone(zoneId, _stageOverlayPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.EmptyStateFooter:
                ReconcileLinearZone(zoneId, _emptyStateFooterPanel, isTitleBarButton: false);
                break;
            case ChatSlotIds.TranscriptMessageFooter:
                ReconcileTurnFooters();
                break;
        }
    }

    private void ReconcileForTargetSlot(string targetSlotId)
    {
        if (_builtInAnchors.TryGetValue(targetSlotId, out var builtIn))
        {
            if (builtIn.ZoneId == ChatSlotIds.ComposerAttachmentsMenu)
            {
                ReconcileAttachmentsMenu();
            }
            else if (builtIn.ZoneId == ChatSlotIds.ComposerContextUsageFlyout)
            {
                if (_isContextUsageFlyoutOpen)
                {
                    ReconcileContextUsageFlyout();
                }
            }
            else
            {
                ReconcileZone(builtIn.ZoneId);
            }

            return;
        }

        if (targetSlotId is ChatSlotIds.BuiltInTranscriptStatistics
            or ChatSlotIds.BuiltInTranscriptBranchNav
            or ChatSlotIds.BuiltInTranscriptRetry
            or ChatSlotIds.BuiltInTranscriptCopy)
        {
            ReconcileTurnFooters();
            return;
        }

        foreach (var entry in _zoneContributions)
        {
            if (string.Equals(entry.Contribution.Id, targetSlotId, StringComparison.Ordinal))
            {
                ReconcileZone(entry.ZoneId);
                ReconcileProjectionsForZone(entry.ZoneId);
                return;
            }
        }

        foreach (var menu in _menuItems)
        {
            if (string.Equals(menu.Item.Id, targetSlotId, StringComparison.Ordinal))
            {
                ReconcileAttachmentsMenu();
                return;
            }
        }

        foreach (var section in _flyoutSections)
        {
            if (string.Equals(section.Section.Id, targetSlotId, StringComparison.Ordinal))
            {
                if (_isContextUsageFlyoutOpen)
                {
                    ReconcileContextUsageFlyout();
                }

                return;
            }
        }
    }

    private void ReconcileTitleBarExtensions()
    {
        if (_titleBarExtensionsHost is null || _titleBarPinnedPanel is null)
        {
            return;
        }

        TearDownTitleBarPinnedNodes();

        var extensions = GetOrderedContributions(ChatSlotIds.TitleBarExtensions, builtInIds: []);
        var pinned = new List<ZoneContributionEntry>();
        foreach (var entry in extensions)
        {
            if (IsExtensionPinned(entry.Contribution))
            {
                pinned.Add(entry);
            }
        }

        // Order pinned entries according to persisted PinnedExtensionOrder, then registration/placement order.
        pinned.Sort((a, b) =>
        {
            var idxA = _settings.PinnedExtensionOrder.IndexOf(a.Contribution.Id);
            var idxB = _settings.PinnedExtensionOrder.IndexOf(b.Contribution.Id);
            var rankA = idxA >= 0 ? idxA : int.MaxValue;
            var rankB = idxB >= 0 ? idxB : int.MaxValue;
            return rankA.CompareTo(rankB);
        });

        var surface = CreatePrimarySurfaceContext("chat.titlebar.extensions");
        foreach (var entry in pinned)
        {
            var effectiveContribution = ResolveActiveOverride(entry.Contribution.Id)?.Override.Replacement ?? entry.Contribution;
            if (!effectiveContribution.SupportsSurface(ChatSurfaceKind.PrimaryWindow))
            {
                continue;
            }

            var lease = ContributionControlRealizer.RealizeZoneContribution(
                effectiveContribution,
                surface,
                ChatSlotIds.TitleBarExtensions,
                isTitleBarButton: effectiveContribution is ChatActionContribution);
            var wrapper = new Border
            {
                Child = lease.RootControl,
                VerticalAlignment = VerticalAlignment.Center
            };
            WindowDecorationProperties.SetElementRole(wrapper, WindowDecorationsElementRole.User);
            ApplyDecoratorsToControl(entry.Contribution.Id, surface, lease.SlotTargetControl);

            _titleBarPinnedPanel.Children.Add(wrapper);
            _titleBarPinnedNodes.Add((entry.Contribution.Id, wrapper, lease));
            _pinnedExtensionWrappers[entry.Contribution.Id] = Disposable.Create(() => wrapper.Child = null);
        }

        RecalculateTitleBarOverflow();
        RefreshExtensionsDrawerIfOpen();
    }

    private void RecalculateTitleBarOverflow()
    {
        _overflowedExtensionIds.Clear();
        _overflowedBuiltInIds.Clear();
        if (_titleBarPinnedPanel is null || _window is null)
        {
            return;
        }

        var extensions = GetOrderedContributions(ChatSlotIds.TitleBarExtensions, builtInIds: []);
        var builtInSpecs = GetPinnableBuiltInSpecs();
        var anyUnpinnedBuiltIn = false;
        foreach (var spec in builtInSpecs)
        {
            if (!IsBuiltInControlPinned(spec.SlotId))
            {
                anyUnpinnedBuiltIn = true;
                break;
            }
        }

        var isRightInlineOpened = _rightSidebarDrawer is { DisplayMode: DrawerDisplayMode.Inline, IsOpened: true };
        var dockWidth = _titleBarDockPanel?.Bounds.Width ?? 0d;
        if (!double.IsFinite(dockWidth) || dockWidth <= 0d)
        {
            var windowWidth = double.IsFinite(_window.ClientSize.Width) && _window.ClientSize.Width > 0
                ? _window.ClientSize.Width
                : double.IsFinite(_window.Width) && _window.Width > 0
                    ? _window.Width
                    : _window.MinWidth;
            windowWidth = Math.Max(_window.MinWidth, windowWidth);
            var leftSidebarSpan = _leftSidebarDrawer is { DisplayMode: DrawerDisplayMode.Inline, IsOpened: true } leftDrawer
                ? Math.Clamp(leftDrawer.DrawerWidth, leftDrawer.DrawerMinWidth, leftDrawer.DrawerMaxWidth)
                : 0d;
            var rightSidebarSpan = isRightInlineOpened && _rightSidebarDrawer is { } rightDrawer
                ? Math.Clamp(rightDrawer.DrawerWidth, rightDrawer.DrawerMinWidth, rightDrawer.DrawerMaxWidth)
                : 0d;
            dockWidth = Math.Max(0d, windowWidth - leftSidebarSpan - rightSidebarSpan - 16d);
        }

        var leftWidth = 0d;
        if (_macTrafficLightsSpacer is { IsVisible: true })
        {
            leftWidth += Math.Max(0d, _macTrafficLightsSpacer.Width);
        }

        if (_titleBarLeftButtonSpacer is { IsVisible: true })
        {
            leftWidth += Math.Max(0d, _titleBarLeftButtonSpacer.Width);
        }

        var pinnableElements = new HashSet<Control>();
        foreach (var spec in builtInSpecs)
        {
            if (_builtInAnchors.TryGetValue(spec.SlotId, out var builtInAnchor))
            {
                pinnableElements.Add(builtInAnchor.VisualElement);
            }
        }

        var permanentRightWidth = MeasurePermanentPanelWidth(_titleBarActionsPanel, pinnableElements);
        if (!isRightInlineOpened)
        {
            permanentRightWidth += MeasurePermanentPanelWidth(_topRightChromeContainer, pinnableElements);
        }

        var pinnedBuiltIns = new List<PinnableBuiltInSpec>(builtInSpecs.Length);
        var pinnedBuiltInsWidth = 0d;
        foreach (var spec in builtInSpecs)
        {
            if (!IsBuiltInControlPinned(spec.SlotId) || !_builtInAnchors.TryGetValue(spec.SlotId, out var anchor))
            {
                continue;
            }

            if (IsBuiltInControlAvailableOnSurface(spec.SlotId, anchor))
            {
                pinnedBuiltIns.Add(spec);
                if (spec.SlotId != ChatSlotIds.BuiltInTitleBarPin || !isRightInlineOpened)
                {
                    pinnedBuiltInsWidth += 30d;
                }
            }
        }

        const double drawerButtonWidth = 28d;
        const double safetyPadding = 16d;
        var protectedCenterWidth = _titleBarTitleTextBlock is { IsVisible: true } ? MinProtectedTitleWidth : 64d;
        var baseFreeWidth = Math.Max(0d, dockWidth - leftWidth - permanentRightWidth - protectedCenterWidth - safetyPadding);
        var hasDrawerVisible = extensions.Count > 0 || anyUnpinnedBuiltIn || pinnedBuiltInsWidth > baseFreeWidth;
        var extensionBudget = Math.Max(
            0d,
            baseFreeWidth - (hasDrawerVisible ? drawerButtonWidth : 0d) - pinnedBuiltInsWidth);

        var usedWidth = 0d;
        for (var i = 0; i < _titleBarPinnedNodes.Count; i++)
        {
            var (id, wrapper, _) = _titleBarPinnedNodes[i];
            wrapper.IsVisible = true;
            wrapper.Measure(new Size(double.PositiveInfinity, 28d));
            var itemWidth = Math.Max(28d, wrapper.DesiredSize.Width);
            var spacing = i > 0 ? 2d : 0d;

            if (usedWidth + spacing + itemWidth <= extensionBudget)
            {
                usedWidth += spacing + itemWidth;
            }
            else
            {
                wrapper.IsVisible = false;
                _overflowedExtensionIds.Add(id);
            }
        }

        // If ultra-narrow, overflow pinned secondary built-in controls in reverse priority order:
        // TemporaryChat -> PinWindow -> MaximizeWindow.
        var overflowBuiltInBudget = Math.Max(0d, baseFreeWidth - drawerButtonWidth);
        if (hasDrawerVisible && pinnedBuiltInsWidth > overflowBuiltInBudget)
        {
            var usedBuiltInWidth = 0d;
            for (var i = pinnedBuiltIns.Count - 1; i >= 0; i--)
            {
                var spec = pinnedBuiltIns[i];
                if (usedBuiltInWidth + 30d <= overflowBuiltInBudget)
                {
                    usedBuiltInWidth += 30d;
                }
                else
                {
                    _overflowedBuiltInIds.Add(spec.SlotId);
                }
            }
        }

        SyncBuiltInPinVisibility(builtInSpecs);

        if (_titleBarExtensionsHost is not null)
        {
            _titleBarExtensionsHost.IsVisible = extensions.Count > 0 || anyUnpinnedBuiltIn || _overflowedBuiltInIds.Count > 0;
        }
    }

    private static double MeasurePermanentPanelWidth(StackPanel? panel, HashSet<Control> pinnableElements)
    {
        if (panel is null || !panel.IsVisible)
        {
            return 0d;
        }

        var totalWidth = 0d;
        foreach (var child in panel.Children)
        {
            if (!child.IsVisible || pinnableElements.Contains(child))
            {
                continue;
            }

            totalWidth += (child.Bounds.Width > 0 ? child.Bounds.Width : 28d) + 2d;
        }

        return totalWidth;
    }

    private bool IsBuiltInControlAvailableOnSurface(string slotId, BuiltInAnchorSpec anchor)
    {
        if (slotId == ChatSlotIds.BuiltInTitleBarPin &&
            _window?.WindowState is WindowState.Maximized or WindowState.FullScreen)
        {
            return false;
        }

        return anchor.VisualElement.IsVisible || _builtInPinSuppressedSubscriptions.ContainsKey(slotId);
    }

    private void SyncBuiltInPinVisibility(PinnableBuiltInSpec[] builtInSpecs)
    {
        var shouldHideSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in builtInSpecs)
        {
            if (!IsBuiltInControlPinned(spec.SlotId) || _overflowedBuiltInIds.Contains(spec.SlotId))
            {
                shouldHideSet.Add(spec.SlotId);
            }
        }

        foreach (var key in _builtInPinSuppressedSubscriptions.Keys.ToArray())
        {
            if (!shouldHideSet.Contains(key) && _builtInPinSuppressedSubscriptions.Remove(key, out var sub))
            {
                sub.Dispose();
            }
        }

        foreach (var slotId in shouldHideSet)
        {
            if (!_builtInPinSuppressedSubscriptions.ContainsKey(slotId) &&
                _builtInAnchors.TryGetValue(slotId, out var anchor))
            {
                _builtInPinSuppressedSubscriptions[slotId] = anchor.VisualElement.Bind(
                    Visual.IsVisibleProperty,
                    ContributionControlRealizer.FalseObservable,
                    BindingPriority.Animation);
            }
        }
    }

    private void RefreshExtensionsDrawerIfOpen()
    {
        if (_extensionsDrawerFlyout?.IsOpen == true)
        {
            PopulateExtensionsDrawer();
        }
    }

    private void PopulateExtensionsDrawer()
    {
        if (_extensionsDrawerListPanel is null)
        {
            return;
        }

        DisposeExtensionsDrawerRows();
        var rowLeases = new ApiCompositeDisposable();
        _extensionsDrawerRowLeases = rowLeases;

        var extensions = GetOrderedContributions(ChatSlotIds.TitleBarExtensions, builtInIds: []);
        if (extensions.Count == 0)
        {
            var empty = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap
            };
            empty.Classes.Add("Muted");
            empty.Classes.Add("Caption");
            rowLeases.Add(empty.Bind(TextBlock.TextProperty, new DynamicLocaleKey(LocaleKey.Api_ExtensionsDrawer_Empty)));
            _extensionsDrawerListPanel.Children.Add(empty);
        }

        var overflowSurface = CreateSurfaceContext("chat.titlebar.extensions.drawer", ChatSurfaceKind.OverflowMenu);
        foreach (var entry in extensions)
        {
            var effective = ResolveActiveOverride(entry.Contribution.Id)?.Override.Replacement ?? entry.Contribution;
            var isPinned = IsExtensionPinned(entry.Contribution);
            var isOverflowed = _overflowedExtensionIds.Contains(entry.Contribution.Id);

            var row = new DockPanel
            {
                LastChildFill = true
            };

            var pinToggle = new ToggleButton
            {
                Classes = { "Ghost", "Compact", "ApiExtensionPinToggle" },
                Focusable = false,
                IsChecked = isPinned,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TablerIcon
                {
                    Kind = isPinned ? TablerIconKind.Pin : TablerIconKind.PinnedOff,
                    Size = 14
                }
            };
            DockPanel.SetDock(pinToggle, Dock.Right);
            rowLeases.Add(pinToggle.Bind(
                ToolTip.TipProperty,
                new DynamicLocaleKey(isPinned ? LocaleKey.Api_ExtensionsDrawer_Unpin_ToolTip : LocaleKey.Api_ExtensionsDrawer_Pin_ToolTip)));

            var targetId = entry.Contribution.Id;
            EventHandler<RoutedEventArgs> pinClickHandler = (_, _) => SetExtensionPinned(targetId, pinToggle.IsChecked is true);
            pinToggle.Click += pinClickHandler;
            rowLeases.Add(Disposable.Create(() => pinToggle.Click -= pinClickHandler));
            row.Children.Add(pinToggle);

            if (effective is ChatActionContribution action)
            {
                var actionButton = new Button
                {
                    Focusable = false,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    IsEnabled = action.IsEnabled,
                    IsVisible = action.IsVisible,
                    Command = action.Command,
                    CommandParameter = action.CommandParameter
                };
                actionButton.Classes.Add("Ghost");
                actionButton.Classes.Add("Compact");

                var rowContent = new DockPanel
                {
                    LastChildFill = true
                };
                if (action.IconFactory is not null)
                {
                    var icon = action.IconFactory(overflowSurface);
                    if (icon is not null)
                    {
                        DockPanel.SetDock(icon, Dock.Left);
                        icon.Margin = new Thickness(0, 0, 8, 0);
                        rowContent.Children.Add(icon);
                    }
                }
                else if (action.IconKind is { } iconKind)
                {
                    var icon = new TablerIcon
                    {
                        Kind = iconKind,
                        Size = 16,
                        Margin = new Thickness(0, 0, 8, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    DockPanel.SetDock(icon, Dock.Left);
                    rowContent.Children.Add(icon);
                }

                if (isOverflowed)
                {
                    var overflowLabel = new TextBlock
                    {
                        FontSize = 11,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    overflowLabel.Classes.Add("Muted");
                    overflowLabel.Classes.Add("Caption");
                    DockPanel.SetDock(overflowLabel, Dock.Right);
                    rowLeases.Add(overflowLabel.Bind(
                        TextBlock.TextProperty,
                        new DynamicLocaleKey(LocaleKey.Api_ExtensionsDrawer_OverflowedBadge)));
                    rowContent.Children.Add(overflowLabel);
                }

                var titleText = new TextBlock
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                rowLeases.Add(titleText.Bind(TextBlock.TextProperty, effective.TitleKey));
                rowContent.Children.Add(titleText);

                actionButton.Content = rowContent;

                if (action.IsToggle)
                {
                    EventHandler<RoutedEventArgs> toggleActionClick = (_, _) => action.IsChecked = !action.IsChecked;
                    actionButton.Click += toggleActionClick;
                    rowLeases.Add(Disposable.Create(() => actionButton.Click -= toggleActionClick));
                }

                if (action.FlyoutContentFactory is { } flyoutFactory)
                {
                    var innerFlyout = new Flyout
                    {
                        Placement = PlacementMode.LeftEdgeAlignedTop
                    };
                    EventHandler innerOpened = (_, _) => innerFlyout.Content = flyoutFactory(overflowSurface);
                    EventHandler innerClosed = (_, _) => innerFlyout.Content = null;
                    innerFlyout.Opened += innerOpened;
                    innerFlyout.Closed += innerClosed;
                    FlyoutBase.SetAttachedFlyout(actionButton, innerFlyout);
                    EventHandler<RoutedEventArgs> openFlyoutClick = (_, _) => FlyoutBase.ShowAttachedFlyout(actionButton);
                    actionButton.Click += openFlyoutClick;
                    rowLeases.Add(Disposable.Create(() =>
                    {
                        actionButton.Click -= openFlyoutClick;
                        innerFlyout.Opened -= innerOpened;
                        innerFlyout.Closed -= innerClosed;
                        innerFlyout.Hide();
                        innerFlyout.Content = null;
                        FlyoutBase.SetAttachedFlyout(actionButton, null);
                    }));
                }

                row.Children.Add(actionButton);
            }
            else if (effective is ChatViewContribution viewContribution)
            {
                var lease = viewContribution.ViewFactory(overflowSurface);
                if (lease.Lease is { } customLease)
                {
                    rowLeases.Add(customLease);
                }

                row.Children.Add(lease.View);
            }

            _extensionsDrawerListPanel.Children.Add(row);
        }

        AppendBuiltInControlsDrawerSection(rowLeases);
    }

    private void AppendBuiltInControlsDrawerSection(ApiCompositeDisposable rowLeases)
    {
        if (_extensionsDrawerListPanel is null || _window is null)
        {
            return;
        }

        var specs = GetPinnableBuiltInSpecs();
        if (specs.Length == 0)
        {
            return;
        }

        _extensionsDrawerListPanel.Children.Add(new Separator
        {
            Margin = new Thickness(0, 4)
        });

        var builtInHeader = new TextBlock
        {
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Margin = new Thickness(0, 0, 0, 2)
        };
        builtInHeader.Classes.Add("Muted");
        rowLeases.Add(builtInHeader.Bind(TextBlock.TextProperty, new DynamicLocaleKey(LocaleKey.Api_ExtensionsDrawer_BuiltInHeader)));
        _extensionsDrawerListPanel.Children.Add(builtInHeader);

        foreach (var spec in specs)
        {
            if (!_builtInAnchors.TryGetValue(spec.SlotId, out var anchor))
            {
                continue;
            }

            if (spec.SlotId == ChatSlotIds.BuiltInTitleBarPin &&
                _window.WindowState is WindowState.Maximized or WindowState.FullScreen)
            {
                continue;
            }

            var isPinned = IsBuiltInControlPinned(spec.SlotId);
            var isOverflowed = _overflowedBuiltInIds.Contains(spec.SlotId);
            var row = new DockPanel
            {
                LastChildFill = true
            };

            var pinToggle = new ToggleButton
            {
                Classes = { "Ghost", "Compact", "ApiBuiltInPinToggle" },
                Focusable = false,
                IsChecked = isPinned,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TablerIcon
                {
                    Kind = isPinned ? TablerIconKind.Pin : TablerIconKind.PinnedOff,
                    Size = 14
                }
            };
            DockPanel.SetDock(pinToggle, Dock.Right);
            rowLeases.Add(pinToggle.Bind(
                ToolTip.TipProperty,
                new DynamicLocaleKey(isPinned ? LocaleKey.Api_ExtensionsDrawer_Unpin_ToolTip : LocaleKey.Api_ExtensionsDrawer_Pin_ToolTip)));

            var slotId = spec.SlotId;
            EventHandler<RoutedEventArgs> pinClickHandler = (_, _) => SetExtensionPinned(slotId, pinToggle.IsChecked is true);
            pinToggle.Click += pinClickHandler;
            rowLeases.Add(Disposable.Create(() => pinToggle.Click -= pinClickHandler));
            row.Children.Add(pinToggle);

            var actionButton = new Button
            {
                Focusable = false,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left
            };
            actionButton.Classes.Add("Ghost");
            actionButton.Classes.Add("Compact");

            var rowContent = new DockPanel
            {
                LastChildFill = true
            };
            var icon = new TablerIcon
            {
                Kind = spec.IconKind,
                Size = 16,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(icon, Dock.Left);
            rowContent.Children.Add(icon);

            if (isOverflowed)
            {
                var overflowLabel = new TextBlock
                {
                    FontSize = 11,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                overflowLabel.Classes.Add("Muted");
                overflowLabel.Classes.Add("Caption");
                DockPanel.SetDock(overflowLabel, Dock.Right);
                rowLeases.Add(overflowLabel.Bind(
                    TextBlock.TextProperty,
                    new DynamicLocaleKey(LocaleKey.Api_ExtensionsDrawer_OverflowedBadge)));
                rowContent.Children.Add(overflowLabel);
            }

            var titleText = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            rowLeases.Add(titleText.Bind(TextBlock.TextProperty, new DynamicLocaleKey(spec.TitleKey)));
            rowContent.Children.Add(titleText);

            actionButton.Content = rowContent;
            EventHandler<RoutedEventArgs> actionClickHandler = (_, _) => InvokeBuiltInControl(slotId, anchor);
            actionButton.Click += actionClickHandler;
            rowLeases.Add(Disposable.Create(() => actionButton.Click -= actionClickHandler));
            row.Children.Add(actionButton);

            _extensionsDrawerListPanel.Children.Add(row);
        }
    }

    private void InvokeBuiltInControl(string slotId, BuiltInAnchorSpec anchor)
    {
        if (_window is null)
        {
            return;
        }

        switch (slotId)
        {
            case ChatSlotIds.BuiltInTitleBarPin:
                if (_window.WindowState is not (WindowState.Maximized or WindowState.FullScreen))
                {
                    _window.IsWindowPinned = !_window.IsWindowPinned;
                }

                break;
            default:
                if (anchor.TargetControl is Button button)
                {
                    if (button.Command is { } command && command.CanExecute(button.CommandParameter))
                    {
                        command.Execute(button.CommandParameter);
                    }
                    else
                    {
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                }

                break;
        }
    }

    private void DisposeExtensionsDrawerRows()
    {
        if (_extensionsDrawerListPanel is not null)
        {
            _extensionsDrawerListPanel.Children.Clear();
        }

        DisposeHelper.DisposeToDefault(ref _extensionsDrawerRowLeases);
    }

    private void ReconcileLinearZone(string zoneId, Panel? panel, bool isTitleBarButton)
    {
        if (panel is null)
        {
            return;
        }

        // First clean up existing realized mod / override controls in this zone.
        var builtInIds = GetBuiltInIdsForZone(zoneId);
        foreach (var builtInId in builtInIds)
        {
            RemoveSlotBinding(_builtInSlots, builtInId, detachVisual: true);
            if (_builtInAnchors.TryGetValue(builtInId, out var builtInAnchor))
            {
                RemoveDecorationsForControl(builtInAnchor.TargetControl);
            }
        }

        var keysToRemove = new List<string>();
        foreach (var pair in _primaryWindowSlots)
        {
            if (string.Equals(pair.Value.ZoneId, zoneId, StringComparison.Ordinal))
            {
                keysToRemove.Add(pair.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            RemoveSlotBinding(_primaryWindowSlots, key, detachVisual: true);
        }

        // Apply overrides and decorators to built-in slots in this zone, and collect ordered contributed nodes.
        var surface = CreatePrimarySurfaceContext($"chat.{zoneId}");
        var orderedNodes = GetOrderedZoneNodes(zoneId, builtInIds);

        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var node = orderedNodes[i];
            if (node.BuiltIn is { } anchor)
            {
                var overrideEntry = ResolveActiveOverride(anchor.SlotId);
                if (overrideEntry is not null)
                {
                    var hideSub = anchor.VisualElement.Bind(
                        Visual.IsVisibleProperty,
                        ContributionControlRealizer.FalseObservable,
                        BindingPriority.Animation);
                    var realized = ContributionControlRealizer.RealizeZoneContribution(
                        overrideEntry.Override.Replacement,
                        surface,
                        zoneId,
                        isTitleBarButton && overrideEntry.Override.Replacement is ChatActionContribution);

                    var hostPanel = anchor.OwnerPanel ?? panel;
                    var anchorIdx = hostPanel.Children.IndexOf(anchor.VisualElement);
                    if (anchorIdx >= 0)
                    {
                        hostPanel.Children.Insert(anchorIdx + 1, realized.RootControl);
                    }
                    else
                    {
                        hostPanel.Children.Add(realized.RootControl);
                    }

                    ApplyDecoratorsToControl(anchor.SlotId, surface, realized.SlotTargetControl);
                    _builtInSlots[anchor.SlotId] = new RealizedSlotBinding(zoneId, hostPanel, realized, hideSub);
                }
                else
                {
                    ApplyDecoratorsToControl(anchor.SlotId, surface, anchor.TargetControl);
                }
            }
            else if (node.Contribution is { } entry)
            {
                var effective = ResolveActiveOverride(entry.Contribution.Id)?.Override.Replacement ?? entry.Contribution;
                if (!effective.SupportsSurface(ChatSurfaceKind.PrimaryWindow))
                {
                    continue;
                }

                var realized = ContributionControlRealizer.RealizeZoneContribution(
                    effective,
                    surface,
                    zoneId,
                    isTitleBarButton && effective is ChatActionContribution);

                var insertIndex = ComputeInsertIndex(panel, orderedNodes, i);
                panel.Children.Insert(insertIndex, realized.RootControl);
                ApplyDecoratorsToControl(entry.Contribution.Id, surface, realized.SlotTargetControl);
                _primaryWindowSlots[entry.Contribution.Id] = new RealizedSlotBinding(zoneId, panel, realized, null);
            }
        }
    }

    private void ReconcileAttachmentsMenu()
    {
        if (_addAttachmentMenuItemsControl is null)
        {
            return;
        }

        // Revert all previously managed menu bindings.
        var builtInIds = GetBuiltInIdsForZone(ChatSlotIds.ComposerAttachmentsMenu);
        foreach (var builtInId in builtInIds)
        {
            if (_menuSlots.Remove(builtInId, out var binding))
            {
                DisposeMenuSlotBinding(binding);
            }

            if (_builtInAnchors.TryGetValue(builtInId, out var builtInAnchor))
            {
                RemoveDecorationsForControl(builtInAnchor.TargetControl);
            }
        }

        var dynamicKeys = new List<string>();
        foreach (var pair in _menuSlots)
        {
            if (string.Equals(pair.Value.MenuSlotId, ChatSlotIds.ComposerAttachmentsMenu, StringComparison.Ordinal))
            {
                dynamicKeys.Add(pair.Key);
            }
        }

        foreach (var key in dynamicKeys)
        {
            if (_menuSlots.Remove(key, out var binding))
            {
                DisposeMenuSlotBinding(binding);
            }
        }

        var surface = CreatePrimarySurfaceContext($"chat.{ChatSlotIds.ComposerAttachmentsMenu}");
        var orderedNodes = GetOrderedMenuNodes(builtInIds);

        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var node = orderedNodes[i];
            if (node.BuiltIn is { } anchor)
            {
                var overrideEntry = ResolveActiveOverride(anchor.SlotId);
                if (overrideEntry is not null)
                {
                    var hideSub = anchor.VisualElement.Bind(
                        Visual.IsVisibleProperty,
                        ContributionControlRealizer.FalseObservable,
                        BindingPriority.Animation);
                    var replacementMenu = RealizeMenuReplacement(overrideEntry.Override.Replacement, surface);
                    var idx = _addAttachmentMenuItemsControl.Items.IndexOf(anchor.VisualElement);
                    if (idx >= 0)
                    {
                        _addAttachmentMenuItemsControl.Items.Insert(idx + 1, replacementMenu.MenuItem);
                    }
                    else
                    {
                        _addAttachmentMenuItemsControl.Items.Add(replacementMenu.MenuItem);
                    }

                    ApplyDecoratorsToControl(anchor.SlotId, surface, replacementMenu.MenuItem);
                    _menuSlots[anchor.SlotId] = new RealizedMenuSlotBinding(
                        ChatSlotIds.ComposerAttachmentsMenu,
                        _addAttachmentMenuItemsControl,
                        replacementMenu,
                        hideSub);
                }
                else
                {
                    ApplyDecoratorsToControl(anchor.SlotId, surface, anchor.TargetControl);
                }
            }
            else if (node.MenuItem is { } entry)
            {
                var effectiveOverride = ResolveActiveOverride(entry.Item.Id);
                var realized = effectiveOverride is not null
                    ? RealizeMenuReplacement(effectiveOverride.Override.Replacement, surface)
                    : ContributionControlRealizer.RealizeMenuItem(
                        entry.Item,
                        surface,
                        () => _addAttachmentButton?.Flyout?.Hide());

                var insertIndex = ComputeMenuInsertIndex(_addAttachmentMenuItemsControl, orderedNodes, i);
                _addAttachmentMenuItemsControl.Items.Insert(insertIndex, realized.MenuItem);
                ApplyDecoratorsToControl(entry.Item.Id, surface, realized.MenuItem);
                _menuSlots[entry.Item.Id] = new RealizedMenuSlotBinding(
                    ChatSlotIds.ComposerAttachmentsMenu,
                    _addAttachmentMenuItemsControl,
                    realized,
                    null);
            }
        }
    }

    private void ReconcileContextUsageFlyout()
    {
        if (_contextUsageFlyoutPanel is null)
        {
            return;
        }

        TearDownContextUsageFlyoutDynamicNodes();

        var builtInIds = GetBuiltInIdsForZone(ChatSlotIds.ComposerContextUsageFlyout);
        var surface = CreatePrimarySurfaceContext($"chat.{ChatSlotIds.ComposerContextUsageFlyout}");
        var orderedNodes = GetOrderedFlyoutNodes(builtInIds);

        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var node = orderedNodes[i];
            if (node.BuiltIn is { } anchor)
            {
                var overrideEntry = ResolveActiveOverride(anchor.SlotId);
                if (overrideEntry is not null)
                {
                    var hideSub = anchor.VisualElement.Bind(
                        Visual.IsVisibleProperty,
                        ContributionControlRealizer.FalseObservable,
                        BindingPriority.Animation);
                    var realized = ContributionControlRealizer.RealizeZoneContribution(
                        overrideEntry.Override.Replacement,
                        surface,
                        ChatSlotIds.ComposerContextUsageFlyout,
                        isTitleBarButton: false);
                    var idx = _contextUsageFlyoutPanel.Children.IndexOf(anchor.VisualElement);
                    if (idx >= 0)
                    {
                        _contextUsageFlyoutPanel.Children.Insert(idx + 1, realized.RootControl);
                    }
                    else
                    {
                        _contextUsageFlyoutPanel.Children.Add(realized.RootControl);
                    }

                    ApplyDecoratorsToControl(anchor.SlotId, surface, realized.SlotTargetControl);
                    _flyoutSectionBindings[anchor.SlotId] = new RealizedFlyoutSectionBinding(
                        _contextUsageFlyoutPanel,
                        realized,
                        hideSub);
                }
                else
                {
                    ApplyDecoratorsToControl(anchor.SlotId, surface, anchor.TargetControl);
                }
            }
            else if (node.Section is { } entry)
            {
                var viewLease = entry.Section.SectionFactory(surface);
                var container = new Border
                {
                    Child = viewLease.View,
                    IsVisible = entry.Section.IsVisible
                };
                var disposables = new ApiCompositeDisposable();
                if (viewLease.Lease is { } lease)
                {
                    disposables.Add(lease);
                }

                PropertyChangedEventHandler handler = (_, args) =>
                {
                    if (args.PropertyName == nameof(ChatFlyoutSectionContribution.IsVisible))
                    {
                        container.IsVisible = entry.Section.IsVisible;
                    }
                };
                entry.Section.PropertyChanged += handler;
                disposables.Add(Disposable.Create(() =>
                {
                    entry.Section.PropertyChanged -= handler;
                    container.Child = null;
                }));

                var realized = new RealizedNodeLease(container, viewLease.View, disposables);
                var insertIndex = ComputeFlyoutInsertIndex(_contextUsageFlyoutPanel, orderedNodes, i);
                _contextUsageFlyoutPanel.Children.Insert(insertIndex, container);
                ApplyDecoratorsToControl(entry.Section.Id, surface, viewLease.View);
                _flyoutSectionBindings[entry.Section.Id] = new RealizedFlyoutSectionBinding(
                    _contextUsageFlyoutPanel,
                    realized,
                    null);
            }
        }
    }

    private void TearDownContextUsageFlyoutDynamicNodes()
    {
        foreach (var pair in _flyoutSectionBindings)
        {
            RemoveDecorationsForControl(pair.Value.Lease.SlotTargetControl);
            pair.Value.HideSubscription?.Dispose();
            pair.Value.OwnerPanel.Children.Remove(pair.Value.Lease.RootControl);
            pair.Value.Lease.Dispose();
        }

        _flyoutSectionBindings.Clear();

        foreach (var slotId in GetBuiltInIdsForZone(ChatSlotIds.ComposerContextUsageFlyout))
        {
            if (_builtInAnchors.TryGetValue(slotId, out var anchor))
            {
                RemoveDecorationsForControl(anchor.TargetControl);
            }
        }
    }

    private void OnTurnFooterAttached(ChatTurnFooterPanel footerPanel)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_turnFooterStates.ContainsKey(footerPanel))
        {
            ReconcileTurnFooter(footerPanel);
            return;
        }

        EventHandler layoutHandler = (_, _) =>
        {
            if (_turnFooterStates.TryGetValue(footerPanel, out var state))
            {
                var opPanel = FindLogicalByName<Panel>(footerPanel, "PART_TurnOperationPanel");
                if (!ReferenceEquals(state.LastOperationsPanel, opPanel))
                {
                    ReconcileTurnFooter(footerPanel);
                }
            }
        };
        footerPanel.LayoutUpdated += layoutHandler;
        _turnFooterStates[footerPanel] = new TurnFooterSurfaceState(footerPanel, layoutHandler);
        ReconcileTurnFooter(footerPanel);
    }

    private void OnTurnFooterDetached(ChatTurnFooterPanel footerPanel)
    {
        if (_turnFooterStates.Remove(footerPanel, out var state))
        {
            DisposeTurnFooterState(state);
        }
    }

    private void ReconcileTurnFooters()
    {
        foreach (var footer in _turnFooterStates.Keys.ToArray())
        {
            ReconcileTurnFooter(footer);
        }
    }

    private void ReconcileTurnFooter(ChatTurnFooterPanel footerPanel)
    {
        if (!_turnFooterStates.TryGetValue(footerPanel, out var state))
        {
            return;
        }

        ClearTurnFooterMounts(state);

        var statisticsHost = footerPanel.FindSlotControl("PART_TurnStatisticsHost");
        var opPanel = FindLogicalByName<Panel>(footerPanel, "PART_TurnOperationPanel");
        var branchSelector = FindLogicalByName<Control>(opPanel, "PART_TurnBranchSelector");
        var retryButton = FindLogicalByName<Control>(opPanel, "PART_TurnRetryButton");
        var copyButton = FindLogicalByName<Control>(opPanel, "PART_TurnCopyButton");
        state.LastOperationsPanel = opPanel;

        var surface = CreatePrimarySurfaceContext("chat.transcript.message.footer", footerPanel.DataContext);

        // Statistics host override / decoration
        if (statisticsHost is not null)
        {
            state.ObservedControls.Add(statisticsHost);
            var statsOverride = ResolveActiveOverride(ChatSlotIds.BuiltInTranscriptStatistics);
            if (statsOverride is not null)
            {
                var hideSub = statisticsHost.Bind(
                    Visual.IsVisibleProperty,
                    ContributionControlRealizer.FalseObservable,
                    BindingPriority.Animation);
                var realized = ContributionControlRealizer.RealizeZoneContribution(
                    statsOverride.Override.Replacement,
                    surface,
                    ChatSlotIds.TranscriptMessageFooter,
                    isTitleBarButton: false);
                var statsIndex = footerPanel.Children.IndexOf(statisticsHost);
                footerPanel.Children.Insert(statsIndex >= 0 ? statsIndex + 1 : 0, realized.RootControl);
                ApplyDecoratorsToControl(ChatSlotIds.BuiltInTranscriptStatistics, surface, realized.SlotTargetControl);
                state.ActiveBindings.Add(new RealizedSlotBinding(ChatSlotIds.TranscriptMessageFooter, footerPanel, realized, hideSub));
            }
            else
            {
                ApplyDecoratorsToControl(ChatSlotIds.BuiltInTranscriptStatistics, surface, statisticsHost);
            }
        }

        if (opPanel is null)
        {
            return;
        }

        var localAnchors = new List<(string SlotId, Control? Control)>
        {
            (ChatSlotIds.BuiltInTranscriptBranchNav, branchSelector),
            (ChatSlotIds.BuiltInTranscriptRetry, retryButton),
            (ChatSlotIds.BuiltInTranscriptCopy, copyButton)
        };

        var orderedNodes = GetOrderedTurnFooterNodes(localAnchors);
        for (var i = 0; i < orderedNodes.Count; i++)
        {
            var node = orderedNodes[i];
            if (node is { BuiltInControl: { } builtIn, BuiltInSlotId: { } builtInId })
            {
                state.ObservedControls.Add(builtIn);
                var ov = ResolveActiveOverride(builtInId);
                if (ov is not null)
                {
                    var hideSub = builtIn.Bind(
                        Visual.IsVisibleProperty,
                        ContributionControlRealizer.FalseObservable,
                        BindingPriority.Animation);
                    var realized = ContributionControlRealizer.RealizeZoneContribution(
                        ov.Override.Replacement,
                        surface,
                        ChatSlotIds.TranscriptMessageFooter,
                        isTitleBarButton: false);
                    var idx = opPanel.Children.IndexOf(builtIn);
                    if (idx >= 0)
                    {
                        opPanel.Children.Insert(idx + 1, realized.RootControl);
                    }
                    else
                    {
                        opPanel.Children.Add(realized.RootControl);
                    }

                    ApplyDecoratorsToControl(builtInId, surface, realized.SlotTargetControl);
                    state.ActiveBindings.Add(new RealizedSlotBinding(ChatSlotIds.TranscriptMessageFooter, opPanel, realized, hideSub));
                }
                else
                {
                    ApplyDecoratorsToControl(builtInId, surface, builtIn);
                }
            }
            else if (node.Contribution is { } entry)
            {
                var effective = ResolveActiveOverride(entry.Contribution.Id)?.Override.Replacement ?? entry.Contribution;
                if (!effective.SupportsSurface(ChatSurfaceKind.PrimaryWindow))
                {
                    continue;
                }

                var realized = ContributionControlRealizer.RealizeZoneContribution(
                    effective,
                    surface,
                    ChatSlotIds.TranscriptMessageFooter,
                    isTitleBarButton: false);
                var insertIndex = ComputeFooterInsertIndex(opPanel, orderedNodes, i);
                opPanel.Children.Insert(insertIndex, realized.RootControl);
                ApplyDecoratorsToControl(entry.Contribution.Id, surface, realized.SlotTargetControl);
                state.ActiveBindings.Add(new RealizedSlotBinding(ChatSlotIds.TranscriptMessageFooter, opPanel, realized, null));
            }
        }
    }

    private void ClearTurnFooterMounts(TurnFooterSurfaceState state)
    {
        foreach (var ctrl in state.ObservedControls)
        {
            RemoveDecorationsForControl(ctrl);
        }

        state.ObservedControls.Clear();

        foreach (var binding in state.ActiveBindings)
        {
            RemoveDecorationsForControl(binding.Lease.SlotTargetControl);
            binding.HideSubscription?.Dispose();
            binding.OwnerPanel?.Children.Remove(binding.Lease.RootControl);
            binding.Lease.Dispose();
        }

        state.ActiveBindings.Clear();
    }

    private void DisposeTurnFooterState(TurnFooterSurfaceState state)
    {
        state.FooterPanel.LayoutUpdated -= state.LayoutHandler;
        ClearTurnFooterMounts(state);
    }

    private void ReconcileLeftSidebar()
    {
        if (_leftSidebarHeaderHost is null || _builtInHistoryPanel is null || _leftSidebarCustomContentHost is null)
        {
            return;
        }

        var leftPanels = GetOrderedLeftSidebarPanels();
        if (leftPanels.Count == 0)
        {
            DisposeHelper.DisposeToDefault(ref _leftSidebarTabLeases);
            ReleaseActiveLeftViewLease();
            _activeLeftPanelId = null;
            _leftSidebarHeaderHost.Child = null;
            _leftSidebarHeaderHost.IsVisible = false;
            _leftSidebarCustomContentHost.Child = null;
            _leftSidebarCustomContentHost.IsVisible = false;
            _builtInHistoryPanel.IsVisible = true;
            return;
        }

        if (_activeLeftPanelId is not null &&
            !string.Equals(_activeLeftPanelId, ChatSlotIds.BuiltInLeftSidebarHistory, StringComparison.Ordinal) &&
            !leftPanels.Any(p => string.Equals(p.Descriptor.Id, _activeLeftPanelId, StringComparison.Ordinal)))
        {
            _activeLeftPanelId = ChatSlotIds.BuiltInLeftSidebarHistory;
        }

        _activeLeftPanelId ??= ChatSlotIds.BuiltInLeftSidebarHistory;

        DisposeHelper.DisposeToDefault(ref _leftSidebarTabLeases);
        var leftTabLeases = new ApiCompositeDisposable();
        _leftSidebarTabLeases = leftTabLeases;

        var surface = CreatePrimarySurfaceContext($"chat.{ChatSlotIds.LeftSidebarContent}");
        var tabBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            Margin = new Thickness(8, 8, 8, 0)
        };

        var historyTab = CreateSidePanelTabButton(
            new DynamicLocaleKey(LocaleKey.Api_SidebarHistoryTab_Title),
            TablerIconKind.History,
            badgeText: null,
            isSelected: string.Equals(_activeLeftPanelId, ChatSlotIds.BuiltInLeftSidebarHistory, StringComparison.Ordinal),
            () =>
            {
                _activeLeftPanelId = ChatSlotIds.BuiltInLeftSidebarHistory;
                ReconcileLeftSidebar();
            },
            leftTabLeases);
        tabBar.Children.Add(historyTab);

        foreach (var entry in leftPanels)
        {
            var panelId = entry.Descriptor.Id;
            var badge = entry.Descriptor.BadgeSelector?.Invoke(surface);
            var tab = CreateSidePanelTabButton(
                entry.Descriptor.TitleKey,
                entry.Descriptor.IconKind,
                badge,
                isSelected: string.Equals(_activeLeftPanelId, panelId, StringComparison.Ordinal),
                () =>
                {
                    _activeLeftPanelId = panelId;
                    ReconcileLeftSidebar();
                },
                leftTabLeases);
            tabBar.Children.Add(tab);
        }

        _leftSidebarHeaderHost.Child = tabBar;
        _leftSidebarHeaderHost.IsVisible = true;

        if (string.Equals(_activeLeftPanelId, ChatSlotIds.BuiltInLeftSidebarHistory, StringComparison.Ordinal))
        {
            ReleaseActiveLeftViewLease();
            _leftSidebarCustomContentHost.Child = null;
            _leftSidebarCustomContentHost.IsVisible = false;
            _builtInHistoryPanel.IsVisible = true;
            return;
        }

        _builtInHistoryPanel.IsVisible = false;
        _leftSidebarCustomContentHost.IsVisible = true;

        if (_leftSidebarDrawer?.IsOpened != true)
        {
            ReleaseActiveLeftViewLease();
            _leftSidebarCustomContentHost.Child = null;
            return;
        }

        var activeEntry = leftPanels.FirstOrDefault(p => string.Equals(p.Descriptor.Id, _activeLeftPanelId, StringComparison.Ordinal));
        if (activeEntry is null)
        {
            ReleaseActiveLeftViewLease();
            _leftSidebarCustomContentHost.Child = null;
            return;
        }

        if (_activeLeftViewLease is null)
        {
            var lease = activeEntry.Descriptor.ViewFactory(surface);
            _activeLeftViewLease = lease;
            _leftSidebarCustomContentHost.Child = lease.View;
        }
    }

    private IDisposable OpenTabCore(ChatRightSidebarTabDescriptor tab, int? templateToken, bool shouldActivate)
    {
        ThrowIfDisposed();

        var normalizedId = tab.Id.Trim();
        if (HasRightTab(normalizedId))
        {
            if (shouldActivate)
            {
                SetActiveRightTabAndOpen(normalizedId);
            }

            return Disposable.Empty;
        }

        var token = _nextToken++;
        _rightTabs.Add(new RightSidebarTabEntry(token, _nextSequence++, templateToken, tab));
        if (shouldActivate || _activeRightTabId is null)
        {
            SetActiveRightTab(normalizedId);
        }

        if (shouldActivate && _rightSidebarDrawer is not null)
        {
            _isUpdatingRightSidebarOpen = true;
            try
            {
                _rightSidebarDrawer.IsOpened = true;
            }
            finally
            {
                _isUpdatingRightSidebarOpen = false;
            }
        }

        ReconcileRightSidebar();
        return new ApiRegistrationHandle(this, token);
    }

    private void SetActiveRightTabAndOpen(string tabId)
    {
        SetActiveRightTab(tabId);
        if (_rightSidebarDrawer is not null && !_rightSidebarDrawer.IsOpened)
        {
            _isUpdatingRightSidebarOpen = true;
            try
            {
                _rightSidebarDrawer.IsOpened = true;
            }
            finally
            {
                _isUpdatingRightSidebarOpen = false;
            }
        }

        ReconcileRightSidebar();
    }

    private bool HasRightTab(string normalizedId) => FindRightTabIndex(normalizedId) >= 0;

    private int FindRightTabIndex(string normalizedId)
    {
        for (var i = 0; i < _rightTabs.Count; i++)
        {
            if (string.Equals(_rightTabs[i].Descriptor.Id, normalizedId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private void SetActiveRightTab(string? nextTabId)
    {
        if (string.Equals(_activeRightTabId, nextTabId, StringComparison.Ordinal))
        {
            return;
        }

        _activeRightTabId = nextTabId;
        ActiveTabChanged?.Invoke(this, _activeRightTabId);
    }

    private void RemoveRightTabAt(int index, bool raiseTabClosed, bool skipReconcile = false)
    {
        var removed = _rightTabs[index];
        var removedId = removed.Descriptor.Id;
        _rightTabs.RemoveAt(index);
        DisposeRightTabViewLease(removedId);

        if (string.Equals(_activeRightTabId, removedId, StringComparison.Ordinal))
        {
            var orderedRemaining = GetOrderedRightTabs();
            SetActiveRightTab(orderedRemaining.Count > 0 ? orderedRemaining[0].Descriptor.Id : null);
        }

        if (raiseTabClosed)
        {
            TabClosed?.Invoke(this, removedId);
        }

        if (!skipReconcile)
        {
            ReconcileRightSidebar();
        }
    }

    private void ReconcileRightSidebar()
    {
        if (_rightSidebarDrawer is null || _rightSidebarContentHost is null || _rightSidebarTabsPanel is null)
        {
            return;
        }

        var orderedTabs = GetOrderedRightTabs();
        var orderedTemplates = GetOrderedRightTabTemplates();
        var hasRightSidebarCapability = orderedTabs.Count > 0 || orderedTemplates.Count > 0;

        if (!hasRightSidebarCapability)
        {
            DisposeHelper.DisposeToDefault(ref _rightSidebarTabLeases);
            _rightSidebarTabsPanel.Children.Clear();
            DisposeAllRightTabViewLeases();
            _rightSidebarContentHost.Child = null;
            if (_rightSidebarNewTabButton is not null)
            {
                _rightSidebarNewTabButton.IsVisible = false;
            }

            if (_rightSidebarToggleButton is not null)
            {
                _rightSidebarToggleButton.IsVisible = false;
                _rightSidebarToggleButton.IsChecked = false;
            }

            SetActiveRightTab(null);

            if (_rightSidebarDrawer.IsOpened)
            {
                _isUpdatingRightSidebarOpen = true;
                try
                {
                    _rightSidebarDrawer.IsOpened = false;
                }
                finally
                {
                    _isUpdatingRightSidebarOpen = false;
                }
            }

            return;
        }

        _rightSidebarToggleButton?.IsVisible = true;
        if (_rightSidebarNewTabButton is not null)
        {
            _rightSidebarNewTabButton.IsVisible = orderedTemplates.Count > 0;
        }

        if (orderedTabs.Count == 0)
        {
            SetActiveRightTab(null);
        }
        else if (_activeRightTabId is null || !orderedTabs.Any(t => string.Equals(t.Descriptor.Id, _activeRightTabId, StringComparison.Ordinal)))
        {
            SetActiveRightTab(orderedTabs[0].Descriptor.Id);
        }

        if (Morphology == ChatWindowMorphology.Expanded &&
            _settings.ShouldAutoOpenRightSidebarInExpanded &&
            !_hasUserClosedRightSidebarInSession &&
            !_rightSidebarDrawer.IsOpened &&
            orderedTabs.Any(static t => t.Descriptor.ShouldAutoOpenInExpanded))
        {
            _isUpdatingRightSidebarOpen = true;
            try
            {
                _rightSidebarDrawer.IsOpened = true;
            }
            finally
            {
                _isUpdatingRightSidebarOpen = false;
            }
        }

        _rightSidebarToggleButton?.IsChecked = _rightSidebarDrawer.IsOpened;

        DisposeHelper.DisposeToDefault(ref _rightSidebarTabLeases);
        _rightSidebarTabsPanel.Children.Clear();

        var tabLeases = new ApiCompositeDisposable();
        _rightSidebarTabLeases = tabLeases;
        var surface = CreatePrimarySurfaceContext($"chat.{ChatSlotIds.RightSidebarTabs}");

        foreach (var entry in orderedTabs)
        {
            var tabButton = CreateRightSidebarTabButton(
                entry.Descriptor,
                surface,
                isSelected: string.Equals(entry.Descriptor.Id, _activeRightTabId, StringComparison.Ordinal),
                tabLeases);
            _rightSidebarTabsPanel.Children.Add(tabButton);
        }

        var activeEntry = orderedTabs.FirstOrDefault(t => string.Equals(t.Descriptor.Id, _activeRightTabId, StringComparison.Ordinal));
        DisposeInactiveRightTabLeases(activeEntry?.Descriptor.Id, _rightSidebarDrawer.IsOpened);

        if (!_rightSidebarDrawer.IsOpened || activeEntry is null)
        {
            _rightSidebarContentHost.Child = null;
            return;
        }

        var activeId = activeEntry.Descriptor.Id;
        if (!_rightTabViewLeases.TryGetValue(activeId, out var activeLease))
        {
            activeLease = activeEntry.Descriptor.ViewFactory(surface);
            _rightTabViewLeases[activeId] = activeLease;
        }

        if (activeLease.View.Parent is Decorator previousDecorator && !ReferenceEquals(previousDecorator, _rightSidebarContentHost))
        {
            previousDecorator.Child = null;
        }
        else if (activeLease.View.Parent is Panel previousPanel)
        {
            previousPanel.Children.Remove(activeLease.View);
        }

        _rightSidebarContentHost.Child = activeLease.View;
    }

    private void PopulateAndShowRightSidebarNewTabMenu()
    {
        if (_rightSidebarNewTabButton is null || _rightSidebarNewTabFlyout is null)
        {
            return;
        }

        var orderedTemplates = GetOrderedRightTabTemplates();
        if (orderedTemplates.Count == 0)
        {
            return;
        }

        _rightSidebarNewTabFlyout.Items.Clear();
        var surface = CreatePrimarySurfaceContext($"chat.{ChatSlotIds.RightSidebarTabs}");
        foreach (var entry in orderedTemplates)
        {
            var template = entry.Template;
            var templateToken = entry.Token;
            var menuItem = new MenuItem();
            menuItem.Bind(HeaderedSelectingItemsControl.HeaderProperty, template.TitleKey);
            if (template.IconFactory is not null)
            {
                menuItem.Icon = template.IconFactory(surface);
            }
            else if (template.IconKind is { } iconKind)
            {
                menuItem.Icon = new TablerIcon
                {
                    Kind = iconKind,
                    Size = 14
                };
            }

            menuItem.Click += (_, _) =>
            {
                var tabDescriptor = template.CreateTab();
                OpenTabCore(tabDescriptor, templateToken, shouldActivate: true);
            };
            _rightSidebarNewTabFlyout.Items.Add(menuItem);
        }

        FlyoutBase.SetAttachedFlyout(_rightSidebarNewTabButton, _rightSidebarNewTabFlyout);
        FlyoutBase.ShowAttachedFlyout(_rightSidebarNewTabButton);
    }

    private Button CreateRightSidebarTabButton(
        ChatRightSidebarTabDescriptor tab,
        ChatSurfaceContext surface,
        bool isSelected,
        ApiCompositeDisposable tabLeases)
    {
        var contentDock = new DockPanel
        {
            LastChildFill = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        Control? iconControl = tab.IconFactory is not null
            ? tab.IconFactory(surface)
            : tab.IconKind is { } iconKind
                ? new TablerIcon
                {
                    Kind = iconKind,
                    Size = 14,
                    VerticalAlignment = VerticalAlignment.Center
                }
                : null;
        if (iconControl is not null)
        {
            DockPanel.SetDock(iconControl, Dock.Left);
            iconControl.Margin = new Thickness(0, 0, 5, 0);
            contentDock.Children.Add(iconControl);
        }

        if (tab.IsClosable)
        {
            var closeButton = new Button
            {
                Focusable = false,
                Width = 18,
                Height = 18,
                MinWidth = 18,
                MinHeight = 18,
                Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TablerIcon
                {
                    Kind = TablerIconKind.X,
                    Size = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            closeButton.Classes.Add("Ghost");
            closeButton.Classes.Add("Compact");
            DockPanel.SetDock(closeButton, Dock.Right);
            WindowDecorationProperties.SetElementRole(closeButton, WindowDecorationsElementRole.User);
            tabLeases.Add(closeButton.Bind(ToolTip.TipProperty, new DynamicLocaleKey(LocaleKey.Api_RightSidebar_CloseTab_ToolTip)));

            var closeTabId = tab.Id;
            EventHandler<RoutedEventArgs> closeHandler = (_, args) =>
            {
                args.Handled = true;
                CloseTab(closeTabId);
            };
            closeButton.Click += closeHandler;
            tabLeases.Add(Disposable.Create(() => closeButton.Click -= closeHandler));
            contentDock.Children.Add(closeButton);
        }

        var label = new TextBlock
        {
            MaxWidth = 128,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        tabLeases.Add(label.Bind(TextBlock.TextProperty, tab.TitleKey));
        contentDock.Children.Add(label);

        var button = new Button
        {
            Name = $"PART_RightTab_{tab.Id}",
            Focusable = false,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 0),
            Content = contentDock
        };
        button.Classes.Add(isSelected ? "Secondary" : "Ghost");
        button.Classes.Add("Compact");
        WindowDecorationProperties.SetElementRole(button, WindowDecorationsElementRole.User);

        var tabId = tab.Id;
        EventHandler<RoutedEventArgs> clickHandler = (_, _) => ActivateTab(tabId);
        button.Click += clickHandler;
        tabLeases.Add(Disposable.Create(() => button.Click -= clickHandler));

        if (tab.IsClosable)
        {
            EventHandler<PointerPressedEventArgs> pointerPressedHandler = (_, args) =>
            {
                if (args.GetCurrentPoint(button).Properties.IsMiddleButtonPressed)
                {
                    args.Handled = true;
                    CloseTab(tabId);
                }
            };
            button.PointerPressed += pointerPressedHandler;
            tabLeases.Add(Disposable.Create(() => button.PointerPressed -= pointerPressedHandler));
        }

        return button;
    }

    private List<ChatRightSidebarTabInfo> BuildRightSidebarTabSnapshots()
    {
        var ordered = GetOrderedRightTabs();
        var list = new List<ChatRightSidebarTabInfo>(ordered.Count);
        foreach (var entry in ordered)
        {
            list.Add(new ChatRightSidebarTabInfo(
                entry.Descriptor.Id,
                entry.Descriptor.TitleKey,
                entry.Descriptor.IsClosable,
                string.Equals(entry.Descriptor.Id, _activeRightTabId, StringComparison.Ordinal)));
        }

        return list;
    }

    private void RefreshAfterMorphologyChange(ChatWindowMorphology morphology)
    {
        if (morphology == ChatWindowMorphology.Expanded)
        {
            ReconcileRightSidebar();
        }

        RecalculateTitleBarOverflow();
    }

    private Button CreateSidePanelTabButton(
        IDynamicLocaleKey titleKey,
        TablerIconKind iconKind,
        string? badgeText,
        bool isSelected,
        Action onClick,
        ApiCompositeDisposable tabLeases)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        stack.Children.Add(new TablerIcon
        {
            Kind = iconKind,
            Size = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        var label = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center
        };
        tabLeases.Add(label.Bind(TextBlock.TextProperty, titleKey));
        stack.Children.Add(label);
        if (!string.IsNullOrWhiteSpace(badgeText))
        {
            var badge = new TextBlock
            {
                Text = badgeText,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Classes.Add("Muted");
            badge.Classes.Add("Caption");
            stack.Children.Add(badge);
        }

        var button = new Button
        {
            Focusable = false,
            Padding = new Thickness(8, 4),
            Content = stack
        };
        button.Classes.Add(isSelected ? "Secondary" : "Ghost");
        button.Classes.Add("Compact");
        EventHandler<RoutedEventArgs> clickHandler = (_, _) => onClick();
        button.Click += clickHandler;
        tabLeases.Add(Disposable.Create(() => button.Click -= clickHandler));
        return button;
    }

    private void ReleaseActiveLeftViewLease()
    {
        if (_activeLeftViewLease is { } lease)
        {
            _activeLeftViewLease = null;
            if (_leftSidebarCustomContentHost is not null)
            {
                _leftSidebarCustomContentHost.Child = null;
            }

            lease.Lease?.Dispose();
        }
    }

    private void DisposeRightTabViewLease(string tabId)
    {
        if (!_rightTabViewLeases.Remove(tabId, out var lease))
        {
            return;
        }

        if (_rightSidebarContentHost is not null && ReferenceEquals(_rightSidebarContentHost.Child, lease.View))
        {
            _rightSidebarContentHost.Child = null;
        }

        lease.Lease?.Dispose();
    }

    private void DisposeInactiveRightTabLeases(string? activeTabId, bool isDrawerOpened)
    {
        foreach (var tabId in _rightTabViewLeases.Keys.ToArray())
        {
            var index = FindRightTabIndex(tabId);
            if (index < 0)
            {
                DisposeRightTabViewLease(tabId);
                continue;
            }

            var isKeepAlive = _rightTabs[index].Descriptor.KeepAliveWhenInactive;
            var isCurrentActiveVisible = isDrawerOpened && string.Equals(tabId, activeTabId, StringComparison.Ordinal);
            if (!isCurrentActiveVisible && !isKeepAlive)
            {
                DisposeRightTabViewLease(tabId);
            }
        }
    }

    private void DisposeAllRightTabViewLeases()
    {
        foreach (var lease in _rightTabViewLeases.Values)
        {
            if (_rightSidebarContentHost is not null && ReferenceEquals(_rightSidebarContentHost.Child, lease.View))
            {
                _rightSidebarContentHost.Child = null;
            }

            lease.Lease?.Dispose();
        }

        _rightTabViewLeases.Clear();
    }

    private void ReconcileAllProjections()
    {
        foreach (var projection in _projections)
        {
            ReconcileProjection(projection);
        }
    }

    private void ReconcileProjectionsForZone(string zoneId)
    {
        foreach (var projection in _projections)
        {
            if (string.Equals(projection.ZoneId, zoneId, StringComparison.Ordinal))
            {
                ReconcileProjection(projection);
            }
        }
    }

    private void ReconcileProjection(ProjectionSurfaceState projection)
    {
        DisposeProjection(projection);

        var contributions = GetOrderedContributions(projection.ZoneId, builtInIds: []);
        var maxItems = projection.Options?.MaxItems ?? int.MaxValue;
        var count = 0;

        foreach (var entry in contributions)
        {
            if (count >= maxItems)
            {
                break;
            }

            var effective = ResolveActiveOverride(entry.Contribution.Id)?.Override.Replacement ?? entry.Contribution;
            if (!effective.SupportsSurface(projection.SurfaceContext.Kind))
            {
                continue;
            }

            var realized = ContributionControlRealizer.RealizeZoneContribution(
                effective,
                projection.SurfaceContext,
                projection.ZoneId,
                isTitleBarButton: false);
            projection.Options?.ConfigureControl?.Invoke(realized.RootControl, effective);
            projection.TargetContainer.Children.Add(realized.RootControl);
            ApplyDecoratorsToControl(entry.Contribution.Id, projection.SurfaceContext, realized.SlotTargetControl);
            projection.RealizedNodes.Add(realized);
            count++;
        }
    }

    private void DisposeProjection(ProjectionSurfaceState projection)
    {
        foreach (var node in projection.RealizedNodes)
        {
            RemoveDecorationsForControl(node.SlotTargetControl);
            projection.TargetContainer.Children.Remove(node.RootControl);
            node.Dispose();
        }

        projection.RealizedNodes.Clear();
    }

    private void TearDownTitleBarPinnedNodes()
    {
        foreach (var (_, wrapper, lease) in _titleBarPinnedNodes)
        {
            RemoveDecorationsForControl(lease.SlotTargetControl);
            _titleBarPinnedPanel?.Children.Remove(wrapper);
            wrapper.Child = null;
            lease.Dispose();
        }

        _titleBarPinnedNodes.Clear();
        foreach (var d in _pinnedExtensionWrappers.Values)
        {
            d.Dispose();
        }

        _pinnedExtensionWrappers.Clear();
        _overflowedExtensionIds.Clear();
    }

    private void TearDownAllUIMounts()
    {
        TearDownTitleBarPinnedNodes();
        DisposeExtensionsDrawerRows();

        foreach (var sub in _builtInPinSuppressedSubscriptions.Values)
        {
            sub.Dispose();
        }

        _builtInPinSuppressedSubscriptions.Clear();
        _overflowedBuiltInIds.Clear();

        foreach (var key in _builtInSlots.Keys.ToArray())
        {
            RemoveSlotBinding(_builtInSlots, key, detachVisual: true);
        }

        foreach (var key in _primaryWindowSlots.Keys.ToArray())
        {
            RemoveSlotBinding(_primaryWindowSlots, key, detachVisual: true);
        }

        foreach (var key in _menuSlots.Keys.ToArray())
        {
            if (_menuSlots.Remove(key, out var binding))
            {
                DisposeMenuSlotBinding(binding);
            }
        }

        TearDownContextUsageFlyoutDynamicNodes();

        foreach (var state in _turnFooterStates.Values.ToArray())
        {
            DisposeTurnFooterState(state);
        }

        _turnFooterStates.Clear();

        foreach (var lease in _activeDecorations.Values.ToArray())
        {
            lease.Dispose();
        }

        _activeDecorations.Clear();

        foreach (var projection in _projections.ToArray())
        {
            DisposeProjection(projection);
        }

        _projections.Clear();

        DisposeHelper.DisposeToDefault(ref _leftSidebarTabLeases);
        ReleaseActiveLeftViewLease();
        if (_leftSidebarHeaderHost is not null)
        {
            _leftSidebarHeaderHost.Child = null;
            _leftSidebarHeaderHost.IsVisible = false;
        }

        if (_leftSidebarCustomContentHost is not null)
        {
            _leftSidebarCustomContentHost.Child = null;
            _leftSidebarCustomContentHost.IsVisible = false;
        }

        if (_builtInHistoryPanel is not null)
        {
            _builtInHistoryPanel.IsVisible = true;
        }

        DisposeHelper.DisposeToDefault(ref _rightSidebarTabLeases);
        DisposeAllRightTabViewLeases();
        if (_rightSidebarTabsPanel is not null)
        {
            _rightSidebarTabsPanel.Children.Clear();
        }

        if (_rightSidebarNewTabButton is not null)
        {
            _rightSidebarNewTabButton.IsVisible = false;
        }

        if (_rightSidebarContentHost is not null)
        {
            _rightSidebarContentHost.Child = null;
        }

        if (_rightSidebarDrawer is not null)
        {
            _rightSidebarDrawer.IsOpened = false;
        }

        _zoneContributions.Clear();
        _menuItems.Clear();
        _flyoutSections.Clear();
        _slotOverrides.Clear();
        _slotDecorators.Clear();
        _leftSidebarPanels.Clear();
        _rightTabs.Clear();
        _rightTabTemplates.Clear();
        _builtInAnchors.Clear();
        _activeRightTabId = null;
    }

    private void RemoveSlotBinding(Dictionary<string, RealizedSlotBinding> map, string key, bool detachVisual)
    {
        if (!map.Remove(key, out var binding))
        {
            return;
        }

        RemoveDecorationsForControl(binding.Lease.SlotTargetControl);
        binding.HideSubscription?.Dispose();
        if (detachVisual)
        {
            binding.OwnerPanel?.Children.Remove(binding.Lease.RootControl);
        }

        binding.Lease.Dispose();
    }

    private void DisposeMenuSlotBinding(RealizedMenuSlotBinding binding)
    {
        RemoveDecorationsForControl(binding.Lease.MenuItem);
        binding.HideSubscription?.Dispose();
        binding.OwnerItemsControl.Items.Remove(binding.Lease.MenuItem);
        binding.Lease.Dispose();
    }

    private void ApplyDecoratorsToControl(string slotId, ChatSurfaceContext surface, Control control)
    {
        var matching = new List<SlotDecoratorEntry>();
        foreach (var dec in _slotDecorators)
        {
            if (string.Equals(dec.TargetSlotId, slotId, StringComparison.Ordinal))
            {
                matching.Add(dec);
            }
        }

        if (matching.Count == 0)
        {
            return;
        }

        matching.Sort(static (a, b) =>
        {
            var cmp = a.Decorator.Priority.CompareTo(b.Decorator.Priority);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        var context = new ChatSlotDecorationContext(slotId, surface, control);
        foreach (var dec in matching)
        {
            var key = (control, dec.Token);
            if (_activeDecorations.ContainsKey(key))
            {
                continue;
            }

            var lease = dec.Decorator.Attach(context);
            _activeDecorations[key] = lease;
        }
    }

    private void RemoveDecorationsForControl(Control control)
    {
        List<(Control Control, int DecoratorToken)>? keys = null;
        foreach (var key in _activeDecorations.Keys)
        {
            if (ReferenceEquals(key.Control, control))
            {
                keys ??= [];
                keys.Add(key);
            }
        }

        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (_activeDecorations.Remove(key, out var lease))
            {
                lease.Dispose();
            }
        }
    }

    private void RemoveDecorationsByDecoratorToken(int token)
    {
        List<(Control Control, int DecoratorToken)>? keys = null;
        foreach (var key in _activeDecorations.Keys)
        {
            if (key.DecoratorToken == token)
            {
                keys ??= [];
                keys.Add(key);
            }
        }

        if (keys is null)
        {
            return;
        }

        foreach (var key in keys)
        {
            if (_activeDecorations.Remove(key, out var lease))
            {
                lease.Dispose();
            }
        }
    }

    private SlotOverrideEntry? ResolveActiveOverride(string slotId)
    {
        SlotOverrideEntry? best = null;
        foreach (var ov in _slotOverrides)
        {
            if (!string.Equals(ov.TargetSlotId, slotId, StringComparison.Ordinal))
            {
                continue;
            }

            if (best is null ||
                ov.Override.Priority > best.Override.Priority ||
                (ov.Override.Priority == best.Override.Priority && ov.Sequence > best.Sequence))
            {
                best = ov;
            }
        }

        return best;
    }

    private bool IsBuiltInControlPinned(string slotId) =>
        !_settings.ExtensionPinOverrides.TryGetValue(slotId, out var explicitPin) || explicitPin;

    private static PinnableBuiltInSpec[] GetPinnableBuiltInSpecs() =>
    [
        new(ChatSlotIds.BuiltInTitleBarTemporary, LocaleKey.Api_BuiltInControl_TemporaryChat, TablerIconKind.Ghost),
        new(ChatSlotIds.BuiltInTitleBarPin, LocaleKey.Api_BuiltInControl_PinWindow, TablerIconKind.Pin)
    ];

    private bool IsExtensionPinned(ChatContribution contribution)
    {
        if (_settings.ExtensionPinOverrides.TryGetValue(contribution.Id, out var explicitPin))
        {
            return explicitPin;
        }

        return contribution switch
        {
            ChatActionContribution action => action.DefaultPinHint == ChatExtensionPinHint.Pinned,
            ChatViewContribution view => view.DefaultPinHint == ChatExtensionPinHint.Pinned,
            _ => false
        };
    }

    private ChatSurfaceContext CreatePrimarySurfaceContext(string surfaceId, object? dataItem = null) =>
        new(surfaceId, ChatSurfaceKind.PrimaryWindow, _window, Morphology, dataItem);

    private ChatSurfaceContext CreateSurfaceContext(string surfaceId, ChatSurfaceKind kind, object? dataItem = null) =>
        new(surfaceId, kind, _window, Morphology, dataItem);

    private List<ZoneContributionEntry> GetOrderedContributions(string zoneId, IReadOnlyList<string> builtInIds)
    {
        var nodes = GetOrderedZoneNodes(zoneId, builtInIds);
        var result = new List<ZoneContributionEntry>(nodes.Count);
        foreach (var node in nodes)
        {
            if (node.Contribution is not null)
            {
                result.Add(node.Contribution);
            }
        }

        return result;
    }

    private List<OrderedZoneNode> GetOrderedZoneNodes(string zoneId, IReadOnlyList<string> builtInIds)
    {
        var nodes = new List<OrderedZoneNode>();
        foreach (var id in builtInIds)
        {
            if (_builtInAnchors.TryGetValue(id, out var anchor))
            {
                nodes.Add(new OrderedZoneNode(id, anchor, null));
            }
        }

        var items = new List<ZoneContributionEntry>();
        foreach (var entry in _zoneContributions)
        {
            if (string.Equals(entry.ZoneId, zoneId, StringComparison.Ordinal))
            {
                items.Add(entry);
            }
        }

        PlaceOrderedItems(
            nodes,
            items,
            static x => x.Placement,
            static x => x.Sequence,
            static x => new OrderedZoneNode(x.Contribution.Id, null, x));
        return nodes;
    }

    private List<OrderedMenuNode> GetOrderedMenuNodes(IReadOnlyList<string> builtInIds)
    {
        var nodes = new List<OrderedMenuNode>();
        foreach (var id in builtInIds)
        {
            if (_builtInAnchors.TryGetValue(id, out var anchor))
            {
                nodes.Add(new OrderedMenuNode(id, anchor, null));
            }
        }

        var items = new List<MenuItemEntry>(_menuItems);
        PlaceOrderedItems(
            nodes,
            items,
            static x => x.Placement,
            static x => x.Sequence,
            static x => new OrderedMenuNode(x.Item.Id, null, x));
        return nodes;
    }

    private List<OrderedFlyoutNode> GetOrderedFlyoutNodes(IReadOnlyList<string> builtInIds)
    {
        var nodes = new List<OrderedFlyoutNode>();
        foreach (var id in builtInIds)
        {
            if (_builtInAnchors.TryGetValue(id, out var anchor))
            {
                nodes.Add(new OrderedFlyoutNode(id, anchor, null));
            }
        }

        var items = new List<FlyoutSectionEntry>(_flyoutSections);
        PlaceOrderedItems(
            nodes,
            items,
            static x => x.Placement,
            static x => x.Sequence,
            static x => new OrderedFlyoutNode(x.Section.Id, null, x));
        return nodes;
    }

    private List<OrderedFooterNode> GetOrderedTurnFooterNodes(List<(string SlotId, Control? Control)> builtIns)
    {
        var nodes = new List<OrderedFooterNode>();
        foreach (var (slotId, control) in builtIns)
        {
            if (control is not null)
            {
                nodes.Add(new OrderedFooterNode(slotId, control, null));
            }
        }

        var items = new List<ZoneContributionEntry>();
        foreach (var entry in _zoneContributions)
        {
            if (string.Equals(entry.ZoneId, ChatSlotIds.TranscriptMessageFooter, StringComparison.Ordinal))
            {
                items.Add(entry);
            }
        }

        PlaceOrderedItems(
            nodes,
            items,
            static x => x.Placement,
            static x => x.Sequence,
            static x => new OrderedFooterNode(x.Contribution.Id, null, x));
        return nodes;
    }

    private List<LeftSidebarPanelEntry> GetOrderedLeftSidebarPanels()
    {
        var list = new List<LeftSidebarPanelEntry>(_leftSidebarPanels);
        list.Sort(static (a, b) =>
        {
            var cmp = a.Descriptor.Order.CompareTo(b.Descriptor.Order);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });
        return list;
    }

    private List<RightSidebarTabEntry> GetOrderedRightTabs()
    {
        var list = new List<RightSidebarTabEntry>(_rightTabs);
        list.Sort(static (a, b) =>
        {
            var cmp = a.Descriptor.Order.CompareTo(b.Descriptor.Order);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });
        return list;
    }

    private List<RightSidebarTabTemplateEntry> GetOrderedRightTabTemplates()
    {
        var list = new List<RightSidebarTabTemplateEntry>(_rightTabTemplates);
        list.Sort(static (a, b) =>
        {
            var cmp = a.Template.Order.CompareTo(b.Template.Order);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });
        return list;
    }

    private static void PlaceOrderedItems<TNode, TEntry>(
        List<TNode> nodes,
        List<TEntry> entries,
        Func<TEntry, ChatSlotPlacement> placementSelector,
        Func<TEntry, long> sequenceSelector,
        Func<TEntry, TNode> nodeFactory) where TNode : ISlotOrderedNode
    {
        entries.Sort((a, b) =>
        {
            var cmp = placementSelector(a).Order.CompareTo(placementSelector(b).Order);
            return cmp != 0 ? cmp : sequenceSelector(a).CompareTo(sequenceSelector(b));
        });

        var preBuiltIn = new List<TEntry>();
        var postBuiltIn = new List<TEntry>();
        var anchored = new List<TEntry>();

        foreach (var entry in entries)
        {
            var p = placementSelector(entry);
            if (p.Position is ChatSlotRelativePosition.Before or ChatSlotRelativePosition.After &&
                !string.IsNullOrWhiteSpace(p.TargetSlotId))
            {
                anchored.Add(entry);
            }
            else if (p.Order < 0)
            {
                preBuiltIn.Add(entry);
            }
            else
            {
                postBuiltIn.Add(entry);
            }
        }

        for (var i = preBuiltIn.Count - 1; i >= 0; i--)
        {
            nodes.Insert(0, nodeFactory(preBuiltIn[i]));
        }

        foreach (var entry in postBuiltIn)
        {
            nodes.Add(nodeFactory(entry));
        }

        var afterTailCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var madeProgress = true;
        while (anchored.Count > 0 && madeProgress)
        {
            madeProgress = false;
            for (var i = 0; i < anchored.Count; i++)
            {
                var entry = anchored[i];
                var placement = placementSelector(entry);
                var targetId = placement.TargetSlotId!;
                var targetIndex = FindNodeIndex(nodes, targetId);
                if (targetIndex < 0)
                {
                    continue;
                }

                if (placement.Position == ChatSlotRelativePosition.Before)
                {
                    nodes.Insert(targetIndex, nodeFactory(entry));
                }
                else
                {
                    afterTailCounts.TryGetValue(targetId, out var tail);
                    nodes.Insert(Math.Min(nodes.Count, targetIndex + 1 + tail), nodeFactory(entry));
                    afterTailCounts[targetId] = tail + 1;
                }

                anchored.RemoveAt(i);
                i--;
                madeProgress = true;
            }
        }

        foreach (var unanchoredFallback in anchored)
        {
            nodes.Add(nodeFactory(unanchoredFallback));
        }
    }

    private static int FindNodeIndex<TNode>(List<TNode> nodes, string slotId) where TNode : ISlotOrderedNode
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            if (string.Equals(nodes[i].SlotId, slotId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static int ComputeInsertIndex(Panel targetPanel, List<OrderedZoneNode> orderedNodes, int currentIndex)
    {
        for (var i = currentIndex + 1; i < orderedNodes.Count; i++)
        {
            if (orderedNodes[i].BuiltIn is not { } anchor)
            {
                continue;
            }

            if (ReferenceEquals(anchor.OwnerPanel, targetPanel))
            {
                var idx = targetPanel.Children.IndexOf(anchor.VisualElement);
                if (idx >= 0)
                {
                    return idx;
                }
            }
            else if (anchor.OwnerPanel is { } childPanel && ReferenceEquals(childPanel.Parent, targetPanel))
            {
                var idx = targetPanel.Children.IndexOf(childPanel);
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return targetPanel.Children.Count;
    }

    private static int ComputeMenuInsertIndex(ItemsControl itemsControl, List<OrderedMenuNode> orderedNodes, int currentIndex)
    {
        for (var i = currentIndex + 1; i < orderedNodes.Count; i++)
        {
            if (orderedNodes[i].BuiltIn is { } anchor)
            {
                var idx = itemsControl.Items.IndexOf(anchor.VisualElement);
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return itemsControl.Items.Count;
    }

    private static int ComputeFlyoutInsertIndex(Panel flyoutPanel, List<OrderedFlyoutNode> orderedNodes, int currentIndex)
    {
        for (var i = currentIndex + 1; i < orderedNodes.Count; i++)
        {
            if (orderedNodes[i].BuiltIn is { } anchor)
            {
                var idx = flyoutPanel.Children.IndexOf(anchor.VisualElement);
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return flyoutPanel.Children.Count;
    }

    private static int ComputeFooterInsertIndex(Panel opPanel, List<OrderedFooterNode> orderedNodes, int currentIndex)
    {
        for (var i = currentIndex + 1; i < orderedNodes.Count; i++)
        {
            if (orderedNodes[i].BuiltInControl is { } ctrl)
            {
                var idx = opPanel.Children.IndexOf(ctrl);
                if (idx >= 0)
                {
                    return idx;
                }
            }
        }

        return opPanel.Children.Count;
    }

    private static RealizedMenuItemLease RealizeMenuReplacement(ChatContribution replacement, ChatSurfaceContext surface)
    {
        if (replacement is ChatMenuItemContribution menuContribution)
        {
            return ContributionControlRealizer.RealizeMenuItem(menuContribution, surface);
        }

        var nodeLease = ContributionControlRealizer.RealizeZoneContribution(
            replacement,
            surface,
            ChatSlotIds.ComposerAttachmentsMenu,
            isTitleBarButton: false);
        var wrapper = new MenuItem
        {
            Header = nodeLease.RootControl
        };
        return new RealizedMenuItemLease(wrapper, Disposable.Create(() =>
        {
            wrapper.Header = null;
            nodeLease.Dispose();
        }));
    }

    private static string[] GetBuiltInIdsForZone(string zoneId) => zoneId switch
    {
        ChatSlotIds.LeftSidebarHeader =>
        [
            ChatSlotIds.BuiltInLeftSidebarNewChat
        ],
        ChatSlotIds.LeftSidebarFooter =>
        [
            ChatSlotIds.BuiltInLeftSidebarSettings
        ],
        ChatSlotIds.TitleBarActions =>
        [
            ChatSlotIds.BuiltInTitleBarTitle,
            ChatSlotIds.BuiltInTitleBarUpdate,
            ChatSlotIds.BuiltInTitleBarTemporary,
            ChatSlotIds.BuiltInTitleBarPin,
            ChatSlotIds.BuiltInLeftSidebarToggle
        ],
        ChatSlotIds.RightSidebarActions =>
        [
            ChatSlotIds.BuiltInRightSidebarToggle
        ],
        ChatSlotIds.ComposerLeading =>
        [
            ChatSlotIds.BuiltInComposerAttachments,
            ChatSlotIds.BuiltInComposerAssistant,
            ChatSlotIds.BuiltInComposerApproval
        ],
        ChatSlotIds.ComposerAttachmentsMenu =>
        [
            ChatSlotIds.BuiltInAttachmentsVisualElement,
            ChatSlotIds.BuiltInAttachmentsScreenshot,
            ChatSlotIds.BuiltInAttachmentsClipboard,
            ChatSlotIds.BuiltInAttachmentsFile
        ],
        ChatSlotIds.ComposerTrailing =>
        [
            ChatSlotIds.BuiltInComposerContextUsage,
            ChatSlotIds.BuiltInComposerSubmit,
            ChatSlotIds.BuiltInComposerStop
        ],
        ChatSlotIds.ComposerContextUsageFlyout =>
        [
            ChatSlotIds.BuiltInContextUsageSummary,
            ChatSlotIds.BuiltInContextUsageCompact
        ],
        ChatSlotIds.EmptyStateFooter =>
        [
            ChatSlotIds.BuiltInEmptyState,
            ChatSlotIds.BuiltInEmptyStateAvatar,
            ChatSlotIds.BuiltInEmptyStateStrategies
        ],
        _ => []
    };

    private static StackPanel? FindSubmitStopPanel(StackPanel? composerTrailingPanel)
    {
        if (composerTrailingPanel is null)
        {
            return null;
        }

        foreach (var child in composerTrailingPanel.Children)
        {
            if (child is StackPanel panel && FindLogicalByName<Control>(panel, "PART_PrimaryComposerSlot") is not null)
            {
                return panel;
            }
        }

        return null;
    }

    private static MenuItem? FindMenuItem(ItemsControl itemsControl, string name)
    {
        foreach (var item in itemsControl.Items)
        {
            if (item is MenuItem menuItem && string.Equals(menuItem.Name, name, StringComparison.Ordinal))
            {
                return menuItem;
            }
        }

        return null;
    }

    private static T? FindLogicalByName<T>(object? root, string name) where T : Control
    {
        if (root is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
        {
            return match;
        }

        if (root is ILogical logical)
        {
            foreach (var child in logical.LogicalChildren)
            {
                if (FindLogicalByName<T>(child, name) is { } found)
                {
                    return found;
                }
            }
        }

        if (root is Visual visual)
        {
            foreach (var child in visual.GetVisualDescendants().OfType<T>())
            {
                if (string.Equals(child.Name, name, StringComparison.Ordinal))
                {
                    return child;
                }
            }
        }

        return null;
    }

    private T RunOnUIThread<T>(Func<T> action) =>
        Dispatcher.UIThread.CheckAccess()
            ? action()
            : Dispatcher.UIThread.InvokeAsync(action).GetTask().GetAwaiter().GetResult();

    private void RunOnUIThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.InvokeAsync(action).GetTask().GetAwaiter().GetResult();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
    }

    private interface ISlotOrderedNode
    {
        string SlotId { get; }
    }

    private sealed record ZoneContributionEntry(
        int Token,
        long Sequence,
        string ZoneId,
        ChatContribution Contribution,
        ChatSlotPlacement Placement);

    private sealed record MenuItemEntry(
        int Token,
        long Sequence,
        string MenuSlotId,
        ChatMenuItemContribution Item,
        ChatSlotPlacement Placement);

    private sealed record FlyoutSectionEntry(
        int Token,
        long Sequence,
        string FlyoutSlotId,
        ChatFlyoutSectionContribution Section,
        ChatSlotPlacement Placement);

    private sealed record SlotOverrideEntry(
        int Token,
        long Sequence,
        string TargetSlotId,
        ChatSlotOverride Override);

    private sealed record SlotDecoratorEntry(
        int Token,
        long Sequence,
        string TargetSlotId,
        ChatSlotDecorator Decorator);

    private sealed record LeftSidebarPanelEntry(
        int Token,
        long Sequence,
        ChatLeftSidebarPanelDescriptor Descriptor);

    private sealed record RightSidebarTabEntry(
        int Token,
        long Sequence,
        int? TemplateToken,
        ChatRightSidebarTabDescriptor Descriptor);

    private sealed record RightSidebarTabTemplateEntry(
        int Token,
        long Sequence,
        ChatRightSidebarTabTemplate Template);

    private sealed record BuiltInAnchorSpec(
        string ZoneId,
        string SlotId,
        Control VisualElement,
        Control TargetControl,
        Panel? OwnerPanel);

    private sealed record PinnableBuiltInSpec(
        string SlotId,
        string TitleKey,
        TablerIconKind IconKind);

    private sealed record RealizedSlotBinding(
        string ZoneId,
        Panel? OwnerPanel,
        RealizedNodeLease Lease,
        IDisposable? HideSubscription);

    private sealed record RealizedMenuSlotBinding(
        string MenuSlotId,
        ItemsControl OwnerItemsControl,
        RealizedMenuItemLease Lease,
        IDisposable? HideSubscription);

    private sealed record RealizedFlyoutSectionBinding(
        Panel OwnerPanel,
        RealizedNodeLease Lease,
        IDisposable? HideSubscription);

    private sealed record OrderedZoneNode(string SlotId, BuiltInAnchorSpec? BuiltIn, ZoneContributionEntry? Contribution) : ISlotOrderedNode;

    private sealed record OrderedMenuNode(string SlotId, BuiltInAnchorSpec? BuiltIn, MenuItemEntry? MenuItem) : ISlotOrderedNode;

    private sealed record OrderedFlyoutNode(string SlotId, BuiltInAnchorSpec? BuiltIn, FlyoutSectionEntry? Section) : ISlotOrderedNode;

    private sealed record OrderedFooterNode(string SlotId, Control? BuiltInControl, ZoneContributionEntry? Contribution) : ISlotOrderedNode
    {
        public string? BuiltInSlotId => BuiltInControl is not null ? SlotId : null;
    }

    private sealed class TurnFooterSurfaceState(ChatTurnFooterPanel footerPanel, EventHandler layoutHandler)
    {
        public ChatTurnFooterPanel FooterPanel { get; } = footerPanel;

        public EventHandler LayoutHandler { get; } = layoutHandler;

        public Panel? LastOperationsPanel { get; set; }

        public List<Control> ObservedControls { get; } = [];

        public List<RealizedSlotBinding> ActiveBindings { get; } = [];
    }

    private sealed class ProjectionSurfaceState(
        int token,
        string zoneId,
        ChatSurfaceContext surfaceContext,
        Panel targetContainer,
        ChatSurfaceProjectionOptions? options)
    {
        public int Token { get; } = token;

        public string ZoneId { get; } = zoneId;

        public ChatSurfaceContext SurfaceContext { get; } = surfaceContext;

        public Panel TargetContainer { get; } = targetContainer;

        public ChatSurfaceProjectionOptions? Options { get; } = options;

        public List<RealizedNodeLease> RealizedNodes { get; } = [];
    }
}
