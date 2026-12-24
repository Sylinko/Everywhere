using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.AI;

namespace Everywhere.Views;

/// <summary>
/// Searchable, accordion-grouped provider selector matching ShadUI <see cref="ComboBox"/> visuals
/// and supporting both Settings (<see cref="PresetAssistantConfiguration"/>) and OOBE TwoWay
/// <see cref="SelectedProvider"/> binding. Applying defaults happens only on explicit user selection.
/// </summary>
[TemplatePart(Name = TriggerPartName, Type = typeof(Control))]
[TemplatePart(Name = PopupPartName, Type = typeof(Popup))]
[TemplatePart(Name = SearchTextBoxPartName, Type = typeof(TextBox))]
[TemplatePart(Name = GroupsItemsControlPartName, Type = typeof(ItemsControl))]
[PseudoClasses(":dropdownopen")]
public sealed partial class PresetModelProviderSelector : TemplatedControl
{
    public static readonly StyledProperty<IPresetModelProvider?> PresetModelProviderProperty =
        AvaloniaProperty.Register<PresetModelProviderSelector, IPresetModelProvider?>(nameof(PresetModelProvider));

    public IPresetModelProvider? PresetModelProvider
    {
        get => GetValue(PresetModelProviderProperty);
        set => SetValue(PresetModelProviderProperty, value);
    }

    public static readonly StyledProperty<ModelProviderTemplate?> SelectedProviderProperty =
        AvaloniaProperty.Register<PresetModelProviderSelector, ModelProviderTemplate?>(
            nameof(SelectedProvider),
            defaultBindingMode: BindingMode.TwoWay);

    public ModelProviderTemplate? SelectedProvider
    {
        get => GetValue(SelectedProviderProperty);
        set => SetValue(SelectedProviderProperty, value);
    }

    public static readonly StyledProperty<string?> PlaceholderTextProperty =
        AvaloniaProperty.Register<PresetModelProviderSelector, string?>(nameof(PlaceholderText));

    public string? PlaceholderText
    {
        get => GetValue(PlaceholderTextProperty);
        set => SetValue(PlaceholderTextProperty, value);
    }

    public static readonly StyledProperty<string?> SearchQueryProperty =
        AvaloniaProperty.Register<PresetModelProviderSelector, string?>(nameof(SearchQuery));

    public string? SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public static readonly StyledProperty<bool> IsDropDownOpenProperty =
        AvaloniaProperty.Register<PresetModelProviderSelector, bool>(
            nameof(IsDropDownOpen),
            defaultBindingMode: BindingMode.TwoWay);

    public bool IsDropDownOpen
    {
        get => GetValue(IsDropDownOpenProperty);
        set => SetValue(IsDropDownOpenProperty, value);
    }

    public static readonly DirectProperty<PresetModelProviderSelector, IReadOnlyList<PresetModelProviderGroupItem>> FilteredGroupsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelProviderSelector, IReadOnlyList<PresetModelProviderGroupItem>>(
            nameof(FilteredGroups),
            x => x.FilteredGroups);

    public IReadOnlyList<PresetModelProviderGroupItem> FilteredGroups
    {
        get;
        private set => SetAndRaise(FilteredGroupsProperty, ref field, value);
    } = [];

    public static readonly DirectProperty<PresetModelProviderSelector, bool> HasFilteredGroupsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelProviderSelector, bool>(
            nameof(HasFilteredGroups),
            x => x.HasFilteredGroups);

    public bool HasFilteredGroups
    {
        get;
        private set => SetAndRaise(HasFilteredGroupsProperty, ref field, value);
    } = true;

    protected override Type StyleKeyOverride => typeof(PresetModelProviderSelector);

    private const string TriggerPartName = "PART_Trigger";
    private const string PopupPartName = "PART_Popup";
    private const string SearchTextBoxPartName = "PART_SearchTextBox";
    private const string GroupsItemsControlPartName = "PART_GroupsItemsControl";

    private readonly PresetAssistantConfiguration? _configuration;
    private readonly AssistantCatalog? _catalog;
    private readonly List<PresetModelProviderGroupItem> _allGroupItems = [];

    private IPresetModelProvider? _subscribedPresetModels;
    private Control? _trigger;
    private Popup? _popup;
    private TextBox? _searchTextBox;
    private ItemsControl? _groupsItemsControl;
    private long _lastClosedTimestampMs;
    private bool _isAttached;
    private bool _isSynchronizing;
    private bool _isClosingExplicitly;

    /// <summary>
    /// Initializes a new instance of the <see cref="PresetModelProviderSelector"/> class for XAML binding (e.g., OOBE).
    /// </summary>
    public PresetModelProviderSelector()
    {
        ReconcileProviders();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PresetModelProviderSelector"/> class bound to a preset configuration.
    /// </summary>
    public PresetModelProviderSelector(
        PresetAssistantConfiguration configuration,
        AssistantCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(catalog);

        _configuration = configuration;
        _catalog = catalog;
        PresetModelProvider = catalog.PresetModels;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        DetachTemplateHandlers();
        base.OnApplyTemplate(e);

        _trigger = e.NameScope.Find<Control>(TriggerPartName);
        _popup = e.NameScope.Find<Popup>(PopupPartName);
        _searchTextBox = e.NameScope.Find<TextBox>(SearchTextBoxPartName);
        _groupsItemsControl = e.NameScope.Find<ItemsControl>(GroupsItemsControlPartName);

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
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        AttachPresetModels(PresetModelProvider);
        ReconcileProviders();

        if (_configuration is not null)
        {
            _configuration.PropertyChanged += HandleConfigurationChanged;
            SynchronizeFromConfiguration();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        DetachPresetModels();

        if (_configuration is not null)
        {
            _configuration.PropertyChanged -= HandleConfigurationChanged;
        }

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
            UpdateFilteredGroups();
        }
        else if (change.Property == PresetModelProviderProperty)
        {
            if (_isAttached)
            {
                AttachPresetModels(change.GetNewValue<IPresetModelProvider?>());
            }

            ReconcileProviders();
            SynchronizeFromConfiguration();
        }
        else if (change.Property == IsDropDownOpenProperty)
        {
            var isOpen = change.GetNewValue<bool>();
            PseudoClasses.Set(":dropdownopen", isOpen);
            if (isOpen)
            {
                PrepareOpenState();
            }

            if (ControlAutomationPeer.FromElement(this) is PresetModelProviderSelectorAutomationPeer peer)
            {
                peer.RaisePropertyChangedEvent(
                    ExpandCollapsePatternIdentifiers.ExpandCollapseStateProperty,
                    change.GetOldValue<bool>() ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed,
                    isOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed);
            }
        }
        else if (change.Property == SelectedProviderProperty)
        {
            UpdateSelectionState();
            if (!_isSynchronizing &&
                _configuration is not null &&
                _catalog is not null &&
                change.NewValue is ModelProviderTemplate selected &&
                !string.Equals(selected.Id, _configuration.ProviderId, StringComparison.Ordinal))
            {
                _catalog.ApplyPresetProvider(_configuration, selected);
            }

            if (ControlAutomationPeer.FromElement(this) is PresetModelProviderSelectorAutomationPeer peer)
            {
                peer.RaisePropertyChangedEvent(
                    ValuePatternIdentifiers.ValueProperty,
                    FormatAutomationValue(change.GetOldValue<ModelProviderTemplate?>()),
                    FormatAutomationValue(change.GetNewValue<ModelProviderTemplate?>()));
            }
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new PresetModelProviderSelectorAutomationPeer(this);

    private static string? FormatAutomationValue(ModelProviderTemplate? template) => template?.DisplayNameKey.ToString();

    [RelayCommand]
    private void SelectGroup(object? parameter)
    {
        var item = parameter switch
        {
            PresetModelProviderGroupItem groupItem => groupItem,
            PresetModelProviderGroup group => _allGroupItems.FirstOrDefault(x => ReferenceEquals(x.Group, group)),
            _ => null
        };
        if (item is null) return;

        if (item.HasMultipleVariants)
        {
            item.IsExpanded = !item.IsExpanded;
            return;
        }

        CommitSelection(item.Group.Variants[0]);
    }

    [RelayCommand]
    private void SelectVariant(object? parameter)
    {
        var variant = parameter switch
        {
            PresetModelProviderVariantItem item => item.Template,
            ModelProviderTemplate template => template,
            _ => null
        };
        if (variant is null) return;
        CommitSelection(variant);
    }

    [RelayCommand]
    private void ClearSearch()
    {
        SearchQuery = null;
        _searchTextBox?.Focus();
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

        UpdateSelectionState();
        foreach (var item in _allGroupItems)
        {
            item.IsExpanded = item is { HasMultipleVariants: true, IsSelectedGroup: true };
        }

        UpdateFilteredGroups();
    }

    private void CommitSelection(ModelProviderTemplate selected)
    {
        if (!Equals(SelectedProvider, selected))
        {
            SetCurrentValue(SelectedProviderProperty, selected);
        }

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
            () => _searchTextBox?.Focus(),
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
        else if (e.Key == Key.Enter && FilteredGroups.Count > 0)
        {
            var first = FilteredGroups[0];
            if (!first.HasMultipleVariants)
            {
                CommitSelection(first.Group.Variants[0]);
            }
            else if (TryMatchSingleVariant(first.Group, SearchQuery, out var matchedVariant))
            {
                CommitSelection(matchedVariant);
            }
            else
            {
                first.IsExpanded = !first.IsExpanded;
            }

            e.Handled = true;
        }
        else if (e.Key == Key.Down && _groupsItemsControl is not null)
        {
            var firstButton = _groupsItemsControl.GetVisualDescendants().OfType<Button>().FirstOrDefault(static b => b.Focusable);
            if (firstButton is not null)
            {
                firstButton.Focus();
                e.Handled = true;
            }
        }
    }

    private static bool TryMatchSingleVariant(
        PresetModelProviderGroup group,
        string? query,
        [NotNullWhen(true)] out ModelProviderTemplate? matched)
    {
        matched = null;
        if (string.IsNullOrWhiteSpace(query)) return false;

        var trimmed = query.Trim();
        var single = (ModelProviderTemplate?)null;
        foreach (var variant in group.Variants)
        {
            if (PresetModelProviderGroup.MatchesVariant(variant, trimmed))
            {
                if (single is not null) return false;
                single = variant;
            }
        }

        if (single is null) return false;
        matched = single;
        return true;
    }

    private void AttachPresetModels(IPresetModelProvider? presetModels)
    {
        if (ReferenceEquals(_subscribedPresetModels, presetModels)) return;
        DetachPresetModels();
        if (presetModels is null) return;

        _subscribedPresetModels = presetModels;
        _subscribedPresetModels.CatalogChanged += HandleCatalogChanged;
    }

    private void DetachPresetModels()
    {
        if (_subscribedPresetModels is null) return;
        _subscribedPresetModels.CatalogChanged -= HandleCatalogChanged;
        _subscribedPresetModels = null;
    }

    private void HandleCatalogChanged(object? sender, EventArgs e)
    {
        if (!_isAttached) return;

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            if (!_isAttached) return;

            ReconcileProviders();
            SynchronizeFromConfiguration();
        });
    }

    private void ReconcileProviders()
    {
        var providers = PresetModelProvider?.Catalog.Providers;
        var desiredGroups = providers is { Count: > 0 }
            ? PresetModelTemplates.BuildProviderGroups(providers)
            : PresetModelTemplates.ProviderGroups;

        var existingById = new Dictionary<string, PresetModelProviderGroupItem>(_allGroupItems.Count, StringComparer.Ordinal);
        foreach (var item in _allGroupItems)
        {
            existingById[item.Group.GroupId] = item;
        }

        var previousIds = _allGroupItems.Select(static item => item.Group.GroupId).ToArray();
        _allGroupItems.Clear();
        var orderChanged = previousIds.Length != desiredGroups.Count;
        for (var index = 0; index < desiredGroups.Count; index++)
        {
            var group = desiredGroups[index];
            if (!orderChanged && !string.Equals(previousIds[index], group.GroupId, StringComparison.Ordinal))
            {
                orderChanged = true;
            }

            if (existingById.TryGetValue(group.GroupId, out var existing))
            {
                existing.UpdateGroup(group);
                _allGroupItems.Add(existing);
            }
            else
            {
                _allGroupItems.Add(new PresetModelProviderGroupItem(group));
            }
        }

        UpdateSelectionState();
        UpdateFilteredGroups(forceReplace: orderChanged);
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PresetAssistantConfiguration.ProviderId) or nameof(PresetAssistantConfiguration.ModelProviderTemplate) &&
            _isAttached)
        {
            Dispatcher.UIThread.PostOnDemand(SynchronizeFromConfiguration);
        }
    }

    private void SynchronizeFromConfiguration()
    {
        if (_configuration is null) return;

        _isSynchronizing = true;
        try
        {
            var resolved = PresetModelProvider?.Catalog.GetProviderTemplate(_configuration.ProviderId)
                ?? _configuration.ModelProviderTemplate;
            SetCurrentValue(SelectedProviderProperty, resolved);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void UpdateSelectionState()
    {
        var selected = SelectedProvider;
        var selectedGroupId = selected?.EffectiveGroupId;

        foreach (var item in _allGroupItems)
        {
            var isSelectedGroup = selectedGroupId is not null &&
                string.Equals(item.Group.GroupId, selectedGroupId, StringComparison.Ordinal);
            item.IsSelectedGroup = isSelectedGroup;
            item.IsSelectedSingle = isSelectedGroup && !item.HasMultipleVariants;
            item.SelectedVariantDisplayNameKey = isSelectedGroup ? selected?.VariantDisplayNameKey : null;

            foreach (var variantItem in item.Variants)
            {
                variantItem.IsSelected = isSelectedGroup && variantItem.Template.Equals(selected);
            }
        }
    }

    private void UpdateFilteredGroups(bool forceReplace = false)
    {
        var query = SearchQuery;
        var hasQuery = !string.IsNullOrWhiteSpace(query);

        var groups = hasQuery
            ? _allGroupItems.AsValueEnumerable().Where(item => item.Group.MatchesQuery(query)).ToArray()
            : forceReplace || !FilteredGroups.SequenceEqual(_allGroupItems)
                ? [.. _allGroupItems]
                : FilteredGroups;

        foreach (var item in _allGroupItems)
        {
            if (!item.HasMultipleVariants) continue;
            item.IsExpanded = hasQuery
                ? groups.Contains(item)
                : item.IsSelectedGroup;
        }

        FilteredGroups = groups;
        HasFilteredGroups = groups.Count > 0;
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

        _groupsItemsControl = null;
    }

    /// <summary>
    /// Stable UI presentation wrapper for a <see cref="PresetModelProviderGroup"/> holding accordion state.
    /// </summary>
    public sealed partial class PresetModelProviderGroupItem : ObservableObject
    {
        public PresetModelProviderGroup Group { get; private set; }

        public IReadOnlyList<PresetModelProviderVariantItem> Variants { get; private set; }

        public bool HasMultipleVariants => Group.HasMultipleVariants;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowCollapsedVariantHint))]
        public partial bool IsExpanded { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowCollapsedVariantHint))]
        public partial bool IsSelectedGroup { get; set; }

        [ObservableProperty]
        public partial bool IsSelectedSingle { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowCollapsedVariantHint))]
        public partial IDynamicLocaleKey? SelectedVariantDisplayNameKey { get; set; }

        public bool ShowCollapsedVariantHint =>
            IsSelectedGroup && HasMultipleVariants && !IsExpanded && SelectedVariantDisplayNameKey is not null;

        internal PresetModelProviderGroupItem(PresetModelProviderGroup group)
        {
            Group = group;
            Variants = [.. group.Variants.Select(static template => new PresetModelProviderVariantItem(template))];
        }

        internal void UpdateGroup(PresetModelProviderGroup group)
        {
            var previousVariants = Variants.ToDictionary(static item => item.Template.Id, StringComparer.Ordinal);
            Group = group;
            var updatedVariants = new PresetModelProviderVariantItem[group.Variants.Count];
            for (var index = 0; index < group.Variants.Count; index++)
            {
                var template = group.Variants[index];
                if (previousVariants.TryGetValue(template.Id, out var existing))
                {
                    existing.Template = template;
                    updatedVariants[index] = existing;
                }
                else
                {
                    updatedVariants[index] = new PresetModelProviderVariantItem(template);
                }
            }

            Variants = updatedVariants;
            OnPropertyChanged(nameof(Group));
            OnPropertyChanged(nameof(Variants));
            OnPropertyChanged(nameof(HasMultipleVariants));
            OnPropertyChanged(nameof(ShowCollapsedVariantHint));
        }
    }

    /// <summary>
    /// Stable UI presentation wrapper for a single <see cref="ModelProviderTemplate"/> variant inside a brand group.
    /// </summary>
    public sealed partial class PresetModelProviderVariantItem : ObservableObject
    {
        public ModelProviderTemplate Template
        {
            get;
            internal set => SetProperty(ref field, value);
        }

        [ObservableProperty]
        public partial bool IsSelected { get; set; }

        internal PresetModelProviderVariantItem(ModelProviderTemplate template)
        {
            Template = template;
        }
    }

    private sealed class PresetModelProviderSelectorAutomationPeer(PresetModelProviderSelector owner) :
        ControlAutomationPeer(owner),
        IExpandCollapseProvider,
        IValueProvider
    {
        public ExpandCollapseState ExpandCollapseState =>
            owner.IsDropDownOpen ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

        public bool ShowsMenu => true;

        public bool IsReadOnly => true;

        public string? Value => FormatAutomationValue(owner.SelectedProvider);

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

        protected override string GetClassNameCore() => nameof(PresetModelProviderSelector);

        protected override string? GetNameCore() => base.GetNameCore() ?? owner.PlaceholderText;
    }
}
