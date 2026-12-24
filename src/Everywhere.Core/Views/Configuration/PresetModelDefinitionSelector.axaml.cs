using System.ComponentModel;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Common;
using Serilog;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Searchable model selector matching <see cref="PresetModelProviderSelector"/> visuals,
/// with a virtualized model list and an inline refresh button inside the dropdown popup.
/// </summary>
[TemplatePart(Name = TriggerPartName, Type = typeof(Control))]
[TemplatePart(Name = PopupPartName, Type = typeof(Popup))]
[TemplatePart(Name = SearchTextBoxPartName, Type = typeof(TextBox))]
[TemplatePart(Name = ModelsListBoxPartName, Type = typeof(ListBox))]
[PseudoClasses(":dropdownopen")]
public sealed partial class PresetModelDefinitionSelector(
    IPresetModelProvider provider,
    AssistantCatalog catalog,
    PresetAssistantConfiguration configuration,
    IAuthenticationProviderRegistry authProviderRegistry
) : TemplatedControl, IExceptionHandler
{
    public static IMultiValueConverter IsSelectedItemConverter { get; } =
        new FuncMultiValueConverter<object?, bool>(static values =>
        {
            var list = values as IList<object?> ?? [.. values];
            return list.Count == 2 && list[0] is not null && Equals(list[0], list[1]);
        });

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<PresetModelDefinitionSelector, string?>(nameof(PlaceholderText));

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public static readonly StyledProperty<string?> SearchQueryProperty =
        AvaloniaProperty.Register<PresetModelDefinitionSelector, string?>(nameof(SearchQuery));

    public string? SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<PresetModelDefinitionSelector, bool>(
            nameof(IsDropDownOpen),
            defaultBindingMode: BindingMode.TwoWay);

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>> ItemsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>>(
            nameof(Items),
            control => control.Items);

    public IReadOnlyList<AssistantCatalogItem> Items
    {
        get;
        private set => SetAndRaise(ItemsProperty, ref field, value);
    } = [];

    public static readonly DirectProperty<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>> FilteredItemsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>>(
            nameof(FilteredItems),
            control => control.FilteredItems);

    public IReadOnlyList<AssistantCatalogItem> FilteredItems
    {
        get;
        private set => SetAndRaise(FilteredItemsProperty, ref field, value);
    } = [];

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> HasFilteredItemsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(
            nameof(HasFilteredItems),
            control => control.HasFilteredItems);

    public bool HasFilteredItems
    {
        get;
        private set => SetAndRaise(HasFilteredItemsProperty, ref field, value);
    } = true;

    public static readonly DirectProperty<PresetModelDefinitionSelector, AssistantCatalogItem?> SelectedItemProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, AssistantCatalogItem?>(
            nameof(SelectedItem),
            control => control.SelectedItem,
            (control, value) => control.SelectedItem = value);

    public AssistantCatalogItem? SelectedItem
    {
        get => _selectedItem;
        set => SetSelectedItem(value, apply: true);
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsUnlistedProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsUnlisted), control => control.IsUnlisted);

    public bool IsUnlisted
    {
        get;
        private set => SetAndRaise(IsUnlistedProperty, ref field, value);
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsRefreshingProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsRefreshing), control => control.IsRefreshing);

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetAndRaise(IsRefreshingProperty, ref _isRefreshing, value))
            {
                UpdateIsBusy();
            }
        }
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsBusyProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsBusy), control => control.IsBusy);

    public bool IsBusy
    {
        get;
        private set => SetAndRaise(IsBusyProperty, ref field, value);
    }

    public IPresetModelProvider Provider { get; } = provider;

    protected override Type StyleKeyOverride => typeof(PresetModelDefinitionSelector);

    private const string TriggerPartName = "PART_Trigger";
    private const string PopupPartName = "PART_Popup";
    private const string SearchTextBoxPartName = "PART_SearchTextBox";
    private const string ModelsListBoxPartName = "PART_ModelsListBox";

    private readonly HashSet<(string ProviderId, string? AccountId)> _autoRefreshedKeys = [];

    private AssistantCatalogItem? _selectedItem;
    private IAccountModelCatalogProvider? _subscribedAccountCatalog;
    private ExternalAuthentication? _subscribedExternalAuth;
    private Control? _trigger;
    private Popup? _popup;
    private TextBox? _searchTextBox;
    private ListBox? _modelsListBox;
    private long _lastClosedTimestampMs;
    private bool _isAttached;
    private bool _isApplyingSelection;
    private bool _isSynchronizing;
    private bool _isClosingExplicitly;
    private bool _isRefreshing;
    private bool _isCommandRefreshing;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        DetachTemplateHandlers();
        base.OnApplyTemplate(e);

        _trigger = e.NameScope.Find<Control>(TriggerPartName);
        _popup = e.NameScope.Find<Popup>(PopupPartName);
        _searchTextBox = e.NameScope.Find<TextBox>(SearchTextBoxPartName);
        _modelsListBox = e.NameScope.Find<ListBox>(ModelsListBoxPartName);

        if (_trigger is not null)
        {
            _trigger.PointerPressed += HandleTriggerPointerPressed;
        }

        if (_popup is not null)
        {
            _popup.Opened += HandlePopupOpened;
            _popup.Closed += HandlePopupClosed;
        }

        if (_searchTextBox is not null)
        {
            _searchTextBox.KeyDown += HandleSearchKeyDown;
        }

        if (_modelsListBox is not null)
        {
            _modelsListBox.AddHandler(PointerReleasedEvent, HandleModelsListPointerReleased, RoutingStrategies.Bubble);
            _modelsListBox.KeyDown += HandleModelsListKeyDown;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        Provider.CatalogChanged += HandleCatalogChanged;
        if (Provider is INotifyPropertyChanged notifyProvider)
        {
            notifyProvider.PropertyChanged += HandleProviderPropertyChanged;
        }

        configuration.PropertyChanged += HandleConfigurationChanged;
        authProviderRegistry.Changed += HandleCatalogChanged;

        Reconcile();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;

        Provider.CatalogChanged -= HandleCatalogChanged;
        if (Provider is INotifyPropertyChanged notifyProvider)
        {
            notifyProvider.PropertyChanged -= HandleProviderPropertyChanged;
        }

        configuration.PropertyChanged -= HandleConfigurationChanged;
        authProviderRegistry.Changed -= HandleCatalogChanged;

        DetachAccountCatalog();
        DetachExternalAuth();

        if (IsDropDownOpen)
        {
            SetCurrentValue(IsDropDownOpenProperty, false);
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        switch (e.Key)
        {
            case Key.Enter or Key.Space or Key.Down when !IsDropDownOpen:
                OpenDropDown();
                e.Handled = true;
                break;
            case Key.Escape when IsDropDownOpen:
                CloseDropDown();
                e.Handled = true;
                break;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SearchQueryProperty)
        {
            UpdateFilteredItems();
        }
        else if (change.Property == IsDropDownOpenProperty)
        {
            var isOpen = change.GetNewValue<bool>();
            PseudoClasses.Set(":dropdownopen", isOpen);
            if (isOpen)
            {
                PrepareOpenState();
            }

            if (ControlAutomationPeer.FromElement(this) is PresetModelDefinitionSelectorAutomationPeer peer)
            {
                peer.RaisePropertyChangedEvent(
                    ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                    change.GetOldValue<bool>() ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed,
                    isOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
            }
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new PresetModelDefinitionSelectorAutomationPeer(this);

    private static string? FormatAutomationValue(AssistantCatalogItem? item) => item?.Model.Name ?? item?.ModelId;

    private static bool MatchesQuery(AssistantCatalogItem item, string[] tokens)
    {
        var name = item.Model.Name;
        var modelId = item.ModelId;
        foreach (var token in tokens)
        {
            var isMatch = (name is not null && name.Contains(token, StringComparison.OrdinalIgnoreCase)) ||
                modelId.Contains(token, StringComparison.OrdinalIgnoreCase);
            if (!isMatch)
            {
                return false;
            }
        }

        return true;
    }

    [RelayCommand]
    private void SelectItem(AssistantCatalogItem? item)
    {
        if (item is null) return;
        CommitSelection(item);
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchQuery = null;
        _searchTextBox?.Focus();
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        _isCommandRefreshing = true;
        UpdateIsBusy();
        try
        {
            var externalAuth = configuration.Authentication as ExternalAuthentication;
            if (ResolveActiveAccountCatalog(externalAuth) is { } accountCatalog)
            {
                try
                {
                    await accountCatalog.RefreshCatalogAsync(externalAuth?.AccountId, cancellationToken).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ((IExceptionHandler)this).HandleException(ex);
                }

                return;
            }

            await Provider.RefreshAsync(this, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _isCommandRefreshing = false;
            UpdateIsBusy();
        }
    }

    private void OpenDropDown()
    {
        if (!IsEnabled || IsDropDownOpen) return;
        PrepareOpenState();
        SetCurrentValue(IsDropDownOpenProperty, true);
    }

    private void CloseDropDown()
    {
        if (!IsDropDownOpen) return;

        _isClosingExplicitly = true;
        try
        {
            SetCurrentValue(IsDropDownOpenProperty, false);
            SearchQuery = null;
        }
        finally
        {
            _isClosingExplicitly = false;
        }
    }

    private void PrepareOpenState()
    {
        if (!string.IsNullOrEmpty(SearchQuery))
        {
            SearchQuery = null;
        }

        UpdateFilteredItems();
    }

    private void CommitSelection(AssistantCatalogItem selected)
    {
        SelectedItem = selected;
        CloseDropDown();
    }

    private void HandleTriggerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsEnabled || !e.GetCurrentPoint(_trigger).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        if (IsDropDownOpen)
        {
            CloseDropDown();
            return;
        }

        // Light-dismiss can close the popup on the same pointer press; avoid bouncing it right back open.
        if (Environment.TickCount64 - _lastClosedTimestampMs < 150)
        {
            return;
        }

        OpenDropDown();
    }

    private void HandlePopupOpened(object? sender, EventArgs e)
    {
        if (!IsDropDownOpen)
        {
            SetCurrentValue(IsDropDownOpenProperty, true);
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_modelsListBox is not null && SelectedItem is { } selected && FilteredItems.Contains(selected))
                {
                    _modelsListBox.ScrollIntoView(selected);
                }

                _searchTextBox?.Focus();
            },
            DispatcherPriority.Input);
    }

    private void HandlePopupClosed(object? sender, EventArgs e)
    {
        if (!_isClosingExplicitly)
        {
            _lastClosedTimestampMs = Environment.TickCount64;
        }

        if (IsDropDownOpen)
        {
            SetCurrentValue(IsDropDownOpenProperty, false);
        }

        SearchQuery = null;
    }

    private void HandleSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseDropDown();
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && FilteredItems.Count > 0)
        {
            CommitSelection(FilteredItems[0]);
            e.Handled = true;
        }
        else if (e.Key == Key.Down && _modelsListBox is not null && FilteredItems.Count > 0)
        {
            _modelsListBox.SelectedIndex = 0;
            var container = _modelsListBox.ContainerFromIndex(0);
            if (container is not null)
            {
                container.Focus();
            }
            else
            {
                _modelsListBox.Focus();
            }

            e.Handled = true;
        }
    }

    private void HandleModelsListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left) return;

        var listBoxItem = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (listBoxItem?.DataContext is not AssistantCatalogItem item) return;

        e.Handled = true;
        CommitSelection(item);
    }

    private void HandleModelsListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseDropDown();
            Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _modelsListBox?.SelectedItem is AssistantCatalogItem item)
        {
            CommitSelection(item);
            e.Handled = true;
        }
    }

    private void Reconcile()
    {
        if (!_isAttached || _isSynchronizing || _isApplyingSelection) return;

        var externalAuth = configuration.Authentication as ExternalAuthentication;
        var accountCatalog = ResolveActiveAccountCatalog(externalAuth);
        AttachAccountCatalog(accountCatalog);
        AttachExternalAuth(externalAuth);

        var accountId = externalAuth?.AccountId;
        if (accountCatalog is not null && externalAuth is not null)
        {
            var accountState = accountCatalog.GetCatalog(accountId);
            if (accountState is { IsSignInRequired: false, IsAuthoritative: false, IsRefreshing: false, Models.Count: 0 } &&
                _autoRefreshedKeys.Add((externalAuth.ProviderId, accountId)))
            {
                accountCatalog
                    .RefreshCatalogAsync(accountId, CancellationToken.None)
                    .Detach(Log.ForContext<PresetModelDefinitionSelector>().ToExceptionHandler());
            }

            IsRefreshing = accountState.IsRefreshing;
        }
        else
        {
            IsRefreshing = Provider.IsRefreshing;
        }

        var selection = catalog.Resolve(configuration).PreserveItems(Items);
        _isSynchronizing = true;
        try
        {
            var hasItemsChanged = !ReferenceEquals(Items, selection.Items);
            Items = selection.Items;
            IsUnlisted = selection.SelectedItem?.IsFallback == true;
            SetSelectedItem(selection.SelectedItem, apply: false);
            UpdateFilteredItems(forceReplace: hasItemsChanged);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void UpdateFilteredItems(bool forceReplace = false)
    {
        var query = SearchQuery;
        IReadOnlyList<AssistantCatalogItem> filtered;
        if (string.IsNullOrWhiteSpace(query))
        {
            filtered = forceReplace || !ReferenceEquals(FilteredItems, Items) ? Items : FilteredItems;
        }
        else
        {
            var tokens = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var matches = new List<AssistantCatalogItem>();
            foreach (var item in Items)
            {
                if (MatchesQuery(item, tokens))
                {
                    matches.Add(item);
                }
            }

            filtered = matches;
        }

        FilteredItems = filtered;
        HasFilteredItems = filtered.Count > 0;
    }

    private void SetSelectedItem(AssistantCatalogItem? value, bool apply)
    {
        if (_isSynchronizing && apply || value is null && apply) return;
        if (ReferenceEquals(_selectedItem, value)) return;

        var oldValue = _selectedItem;
        _selectedItem = value;
        RaisePropertyChanged(SelectedItemProperty, oldValue, value);

        if (ControlAutomationPeer.FromElement(this) is PresetModelDefinitionSelectorAutomationPeer peer)
        {
            peer.RaisePropertyChangedEvent(
                ValuePatternIdentifiers.ValueProperty,
                FormatAutomationValue(oldValue),
                FormatAutomationValue(value));
        }

        if (!apply || value is null) return;

        _isApplyingSelection = true;
        try
        {
            lock (configuration)
            {
                configuration.Apply(value);
            }
        }
        finally
        {
            _isApplyingSelection = false;
        }

        Reconcile();
    }

    private void HandleCatalogChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(Reconcile);

    private void HandleProviderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IPresetModelProvider.IsRefreshing))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isApplyingSelection &&
            e.PropertyName is
                nameof(PresetAssistantConfiguration.ProviderId) or
                nameof(PresetAssistantConfiguration.ModelId) or
                nameof(UserAssistantConfiguration.Authentication))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void HandleExternalAuthPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ExternalAuthentication.AccountId) or nameof(ExternalAuthentication.ProviderId))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void UpdateIsBusy() => IsBusy = _isRefreshing || _isCommandRefreshing;

    private IAccountModelCatalogProvider? ResolveActiveAccountCatalog(ExternalAuthentication? externalAuth)
    {
        if (externalAuth is null || string.IsNullOrWhiteSpace(externalAuth.ProviderId))
        {
            return null;
        }

        return authProviderRegistry.TryGetProvider(externalAuth.ProviderId, out var authProvider)
            ? authProvider as IAccountModelCatalogProvider
            : null;
    }

    private void AttachAccountCatalog(IAccountModelCatalogProvider? accountCatalog)
    {
        if (ReferenceEquals(_subscribedAccountCatalog, accountCatalog)) return;
        DetachAccountCatalog();
        if (accountCatalog is null) return;

        _subscribedAccountCatalog = accountCatalog;
        _subscribedAccountCatalog.CatalogChanged += HandleCatalogChanged;
    }

    private void DetachAccountCatalog()
    {
        if (_subscribedAccountCatalog is null) return;
        _subscribedAccountCatalog.CatalogChanged -= HandleCatalogChanged;
        _subscribedAccountCatalog = null;
    }

    private void AttachExternalAuth(ExternalAuthentication? externalAuth)
    {
        if (ReferenceEquals(_subscribedExternalAuth, externalAuth)) return;
        DetachExternalAuth();
        if (externalAuth is null) return;

        _subscribedExternalAuth = externalAuth;
        _subscribedExternalAuth.PropertyChanged += HandleExternalAuthPropertyChanged;
    }

    private void DetachExternalAuth()
    {
        if (_subscribedExternalAuth is null) return;
        _subscribedExternalAuth.PropertyChanged -= HandleExternalAuthPropertyChanged;
        _subscribedExternalAuth = null;
    }

    private void DetachTemplateHandlers()
    {
        if (_trigger is not null)
        {
            _trigger.PointerPressed -= HandleTriggerPointerPressed;
            _trigger = null;
        }

        if (_popup is not null)
        {
            _popup.Opened -= HandlePopupOpened;
            _popup.Closed -= HandlePopupClosed;
            _popup = null;
        }

        if (_searchTextBox is not null)
        {
            _searchTextBox.KeyDown -= HandleSearchKeyDown;
            _searchTextBox = null;
        }

        if (_modelsListBox is not null)
        {
            _modelsListBox.RemoveHandler(PointerReleasedEvent, HandleModelsListPointerReleased);
            _modelsListBox.KeyDown -= HandleModelsListKeyDown;
            _modelsListBox = null;
        }
    }

    void IExceptionHandler.HandleException(Exception exception, string? message, object? source, int lineNumber)
    {
        if (_isAttached) ToastManager.Error(message ?? LocaleKey.Common_Error.I18N(), exception.GetFriendlyMessage());
    }

    private sealed class PresetModelDefinitionSelectorAutomationPeer(PresetModelDefinitionSelector owner) :
        ControlAutomationPeer(owner),
        IExpandCollapseProvider,
        IValueProvider
    {
        public ExpandCollapseState ExpandCollapseState =>
            owner.IsDropDownOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

        public bool ShowsMenu => true;

        public bool IsReadOnly => true;

        public string? Value => FormatAutomationValue(owner.SelectedItem);

        public void Expand()
        {
            if (!owner.IsEnabled) throw new InvalidOperationException("Cannot expand a disabled control.");
            owner.OpenDropDown();
        }

        public void Collapse()
        {
            if (!owner.IsEnabled) throw new InvalidOperationException("Cannot collapse a disabled control.");
            owner.CloseDropDown();
        }

        public void SetValue(string? value) => throw new NotSupportedException();

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ComboBox;

        protected override string GetClassNameCore() => nameof(PresetModelDefinitionSelector);

        protected override string? GetNameCore() => base.GetNameCore() ?? owner.PlaceholderText;
    }
}
