using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using CommunityToolkit.Mvvm.Input;
using Everywhere.AI;
using Everywhere.Common;
using Everywhere.Configuration;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Selects and edits a polymorphic <see cref="HybridAssistant"/> slot
/// (<see cref="AutoHybridAssistant"/>, <see cref="CustomHybridAssistant"/>, or <see cref="ManualHybridAssistant"/>)
/// using a unified flyout, dedicated configuration dialog, inline validation, and an in-memory manual draft cache.
/// </summary>
public partial class HybridAssistantSelector : TemplatedControl
{
    public static readonly StyledProperty<HybridAssistant?> HybridAssistantProperty =
        AvaloniaProperty.Register<HybridAssistantSelector, HybridAssistant?>(
            nameof(HybridAssistant),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<ObservableCollection<CustomAssistant>?> CustomAssistantsProperty =
        AvaloniaProperty.Register<HybridAssistantSelector, ObservableCollection<CustomAssistant>?>(nameof(CustomAssistants));

    public static readonly DirectProperty<HybridAssistantSelector, CustomAssistant?> SelectedCustomAssistantProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, CustomAssistant?>(
            nameof(SelectedCustomAssistant),
            control => control.SelectedCustomAssistant);

    public static readonly DirectProperty<HybridAssistantSelector, bool> IsAutoModeProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, bool>(
            nameof(IsAutoMode),
            control => control.IsAutoMode);

    public static readonly DirectProperty<HybridAssistantSelector, bool> IsCustomAssistantSelectedProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, bool>(
            nameof(IsCustomAssistantSelected),
            control => control.IsCustomAssistantSelected);

    public static readonly DirectProperty<HybridAssistantSelector, bool> IsManualModeProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, bool>(
            nameof(IsManualMode),
            control => control.IsManualMode);

    public static readonly DirectProperty<HybridAssistantSelector, bool> IsMissingCustomAssistantProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, bool>(
            nameof(IsMissingCustomAssistant),
            control => control.IsMissingCustomAssistant);

    public static readonly DirectProperty<HybridAssistantSelector, bool> HasCustomAssistantsProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, bool>(
            nameof(HasCustomAssistants),
            control => control.HasCustomAssistants);

    public static readonly DirectProperty<HybridAssistantSelector, IDynamicLocaleKey?> AutoPreviewKeyProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, IDynamicLocaleKey?>(
            nameof(AutoPreviewKey),
            control => control.AutoPreviewKey);

    public static readonly DirectProperty<HybridAssistantSelector, IDynamicLocaleKey> ManualPreviewKeyProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, IDynamicLocaleKey>(
            nameof(ManualPreviewKey),
            control => control.ManualPreviewKey);

    public static readonly DirectProperty<HybridAssistantSelector, IDynamicLocaleKey> TriggerPrimaryKeyProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, IDynamicLocaleKey>(
            nameof(TriggerPrimaryKey),
            control => control.TriggerPrimaryKey);

    public static readonly DirectProperty<HybridAssistantSelector, IDynamicLocaleKey?> TriggerSecondaryKeyProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, IDynamicLocaleKey?>(
            nameof(TriggerSecondaryKey),
            control => control.TriggerSecondaryKey);

    public static readonly DirectProperty<HybridAssistantSelector, IDynamicLocaleKey?> TriggerToolTipKeyProperty =
        AvaloniaProperty.RegisterDirect<HybridAssistantSelector, IDynamicLocaleKey?>(
            nameof(TriggerToolTipKey),
            control => control.TriggerToolTipKey);

    public HybridAssistant? HybridAssistant
    {
        get => GetValue(HybridAssistantProperty);
        set => SetValue(HybridAssistantProperty, value);
    }

    public ObservableCollection<CustomAssistant>? CustomAssistants
    {
        get => GetValue(CustomAssistantsProperty);
        set => SetValue(CustomAssistantsProperty, value);
    }

    public TablerIconKind AutoModeIcon { get; init; } = TablerIconKind.Link;

    public IDynamicLocaleKey AutoModeLabelKey { get; init; } =
        new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant);

    public CustomAssistant? SelectedCustomAssistant
    {
        get;
        private set => SetAndRaise(SelectedCustomAssistantProperty, ref field, value);
    }

    public bool IsAutoMode
    {
        get;
        private set => SetAndRaise(IsAutoModeProperty, ref field, value);
    }

    public bool IsCustomAssistantSelected
    {
        get;
        private set => SetAndRaise(IsCustomAssistantSelectedProperty, ref field, value);
    }

    public bool IsManualMode
    {
        get;
        private set => SetAndRaise(IsManualModeProperty, ref field, value);
    }

    public bool IsMissingCustomAssistant
    {
        get;
        private set => SetAndRaise(IsMissingCustomAssistantProperty, ref field, value);
    }

    public bool HasCustomAssistants
    {
        get;
        private set => SetAndRaise(HasCustomAssistantsProperty, ref field, value);
    }

    public IDynamicLocaleKey? AutoPreviewKey
    {
        get;
        private set => SetAndRaise(AutoPreviewKeyProperty, ref field, value);
    }

    public IDynamicLocaleKey ManualPreviewKey
    {
        get;
        private set => SetAndRaise(ManualPreviewKeyProperty, ref field, value);
    } = new DynamicLocaleKey(LocaleKey.HybridAssistant_Manual_NotConfigured);

    public IDynamicLocaleKey TriggerPrimaryKey
    {
        get;
        private set => SetAndRaise(TriggerPrimaryKeyProperty, ref field, value);
    } = new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CurrentAssistant);

    public IDynamicLocaleKey? TriggerSecondaryKey
    {
        get;
        private set => SetAndRaise(TriggerSecondaryKeyProperty, ref field, value);
    }

    public IDynamicLocaleKey? TriggerToolTipKey
    {
        get;
        private set => SetAndRaise(TriggerToolTipKeyProperty, ref field, value);
    }

    protected Settings? Settings { get; private set; }

    private Button? _triggerButton;
    private AssistantCatalog? _catalog;
    private bool _hasAttemptedServiceResolution;

    private ManualHybridAssistant? _manualDraft;
    private ManualHybridAssistant? _subscribedManual;
    private Assistant? _subscribedManualAssistant;
    private AssistantConfiguration? _subscribedManualConfiguration;
    private CustomHybridAssistant? _subscribedCustom;
    private ObservableCollection<CustomAssistant>? _subscribedAssistants;
    private ModelSettings? _subscribedModelSettings;
    private CustomAssistant? _subscribedActiveCustomAssistant;
    private AssistantConfiguration? _subscribedActiveCustomConfiguration;
    private CustomAssistant? _subscribedSelectedCustomAssistant;
    private AssistantConfiguration? _subscribedSelectedCustomConfiguration;

    private IDynamicLocaleKey? _internalValidationError;
    private Exception? _externalValidationError;
    private Exception? _lastExternalValidationError;
    private bool _hasValidationErrors;

    private bool _isAttached;
    private bool _isDialogOpen;

    protected override void UpdateDataValidation(AvaloniaProperty property, BindingValueType state, Exception? error)
    {
        if (property != HybridAssistantProperty) return;

        _externalValidationError = error;
        UpdateValidationErrors(_internalValidationError);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _triggerButton = e.NameScope.Find<Button>("PART_TriggerButton");
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        EnsureServices();
        if (CustomAssistants is null && Settings is not null)
        {
            SetCurrentValue(CustomAssistantsProperty, Settings.Model.CustomAssistants);
        }

        UpdateSubscriptions();
        SyncFromModel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        HideFlyout();
        ClearSubscriptions();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property != HybridAssistantProperty &&
            change.Property != CustomAssistantsProperty)
        {
            return;
        }

        if (_isAttached)
        {
            UpdateSubscriptions();
        }

        SyncFromModel();
    }

    [RelayCommand]
    private void SelectAuto()
    {
        HideFlyout();
        if (HybridAssistant is AutoHybridAssistant) return;

        SetCurrentValue(HybridAssistantProperty, new AutoHybridAssistant());
        SyncFromModel();
    }

    [RelayCommand]
    private void SelectCustomAssistant(CustomAssistant? assistant)
    {
        HideFlyout();
        if (assistant is null) return;

        if (HybridAssistant is CustomHybridAssistant existing)
        {
            existing.AssistantId = assistant.Id;
        }
        else
        {
            SetCurrentValue(HybridAssistantProperty, new CustomHybridAssistant { AssistantId = assistant.Id });
        }

        SyncFromModel();
    }

    [RelayCommand]
    private void SelectManualAndConfigure()
    {
        HideFlyout();

        var manual = HybridAssistant as ManualHybridAssistant ?? _manualDraft ?? new ManualHybridAssistant();
        _manualDraft = manual;
        if (!ReferenceEquals(HybridAssistant, manual))
        {
            SetCurrentValue(HybridAssistantProperty, manual);
        }

        SyncFromModel();

        if (ResolveConfigurationDisplayKey(manual.Assistant.Configuration) is null)
        {
            OpenManualConfigurationDialogAsync().Detach();
        }
    }

    [RelayCommand]
    private void ConfigureManual()
    {
        HideFlyout();
        OpenManualConfigurationDialogAsync().Detach();
    }

    private async Task OpenManualConfigurationDialogAsync()
    {
        if (_isDialogOpen || HybridAssistant is not ManualHybridAssistant manual) return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel) return;

        _isDialogOpen = true;
        try
        {
            var title = DataContext is SettingsItem { HeaderKey: { } headerKey }
                ? string.Format(LocaleKey.HybridAssistant_ManualDialog_TitleFormat.I18N(), headerKey)
                : LocaleKey.HybridAssistant_SelectionMode_Manual.I18N();

            var content = new ScrollViewer
            {
                Width = 620,
                MaxHeight = 560,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new SettingsItemsControl
                {
                    Margin = new Thickness(0, 0, 12, 0),
                    ItemsSource = manual.Assistant.SettingsItems
                }
            };

            await DialogManager.CreateDialog(content, title, topLevel)
                .WithPrimaryButton(LocaleKey.Common_OK.I18N())
                .ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
            SyncFromModel();
        }
    }

    private void HideFlyout()
    {
        _triggerButton?.Flyout?.Hide();
    }

    private void EnsureServices()
    {
        if (_hasAttemptedServiceResolution || Design.IsDesignMode) return;
        _hasAttemptedServiceResolution = true;

        try
        {
            Settings = ServiceLocator.Resolve<Settings>();
            _catalog = ServiceLocator.Resolve<AssistantCatalog>();
            OnResolveServices();
        }
        catch (InvalidOperationException)
        {
            // ServiceLocator may not be initialized in isolated headless control tests.
        }
    }

    protected virtual void OnResolveServices() { }

    private void UpdateSubscriptions()
    {
        var manual = HybridAssistant as ManualHybridAssistant;
        if (!ReferenceEquals(_subscribedManual, manual))
        {
            _subscribedManual?.PropertyChanged -= HandleManualSlotPropertyChanged;
            _subscribedManual = manual;
            _subscribedManual?.PropertyChanged += HandleManualSlotPropertyChanged;
        }

        UpdateManualAssistantSubscription(manual?.Assistant);

        var custom = HybridAssistant as CustomHybridAssistant;
        if (!ReferenceEquals(_subscribedCustom, custom))
        {
            _subscribedCustom?.PropertyChanged -= HandleCustomSlotPropertyChanged;
            _subscribedCustom = custom;
            _subscribedCustom?.PropertyChanged += HandleCustomSlotPropertyChanged;
        }

        var assistants = CustomAssistants;
        if (!ReferenceEquals(_subscribedAssistants, assistants))
        {
            _subscribedAssistants?.CollectionChanged -= HandleCustomAssistantsCollectionChanged;
            _subscribedAssistants = assistants;
            _subscribedAssistants?.CollectionChanged += HandleCustomAssistantsCollectionChanged;
        }

        var modelSettings = Settings?.Model;
        if (!ReferenceEquals(_subscribedModelSettings, modelSettings))
        {
            _subscribedModelSettings?.PropertyChanged -= HandleModelSettingsPropertyChanged;
            _subscribedModelSettings = modelSettings;
            _subscribedModelSettings?.PropertyChanged += HandleModelSettingsPropertyChanged;
        }

        UpdateActiveCustomAssistantSubscription(modelSettings?.SelectedCustomAssistant);
    }

    private void UpdateManualAssistantSubscription(Assistant? assistant)
    {
        if (!ReferenceEquals(_subscribedManualAssistant, assistant))
        {
            _subscribedManualAssistant?.PropertyChanged -= HandleManualAssistantPropertyChanged;
            _subscribedManualAssistant = assistant;
            _subscribedManualAssistant?.PropertyChanged += HandleManualAssistantPropertyChanged;
        }

        var configuration = assistant?.Configuration;
        if (ReferenceEquals(_subscribedManualConfiguration, configuration)) return;

        _subscribedManualConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedManualConfiguration = configuration;
        _subscribedManualConfiguration?.PropertyChanged += HandlePreviewSourceChanged;
    }

    private void UpdateActiveCustomAssistantSubscription(CustomAssistant? assistant)
    {
        if (!ReferenceEquals(_subscribedActiveCustomAssistant, assistant))
        {
            _subscribedActiveCustomAssistant?.PropertyChanged -= HandleActiveCustomAssistantPropertyChanged;
            _subscribedActiveCustomAssistant = assistant;
            _subscribedActiveCustomAssistant?.PropertyChanged += HandleActiveCustomAssistantPropertyChanged;
        }

        var configuration = assistant?.Configuration;
        if (ReferenceEquals(_subscribedActiveCustomConfiguration, configuration)) return;

        _subscribedActiveCustomConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedActiveCustomConfiguration = configuration;
        _subscribedActiveCustomConfiguration?.PropertyChanged += HandlePreviewSourceChanged;
    }

    private void UpdateSelectedCustomAssistantSubscription(CustomAssistant? assistant)
    {
        var target = ReferenceEquals(assistant, _subscribedActiveCustomAssistant) ? null : assistant;
        if (!ReferenceEquals(_subscribedSelectedCustomAssistant, target))
        {
            _subscribedSelectedCustomAssistant?.PropertyChanged -= HandleSelectedCustomAssistantPropertyChanged;
            _subscribedSelectedCustomAssistant = target;
            _subscribedSelectedCustomAssistant?.PropertyChanged += HandleSelectedCustomAssistantPropertyChanged;
        }

        var configuration = target?.Configuration;
        if (ReferenceEquals(_subscribedSelectedCustomConfiguration, configuration)) return;

        _subscribedSelectedCustomConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedSelectedCustomConfiguration = configuration;
        _subscribedSelectedCustomConfiguration?.PropertyChanged += HandlePreviewSourceChanged;
    }

    private void ClearSubscriptions()
    {
        _subscribedManual?.PropertyChanged -= HandleManualSlotPropertyChanged;
        _subscribedManual = null;

        _subscribedManualAssistant?.PropertyChanged -= HandleManualAssistantPropertyChanged;
        _subscribedManualAssistant = null;

        _subscribedManualConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedManualConfiguration = null;

        _subscribedCustom?.PropertyChanged -= HandleCustomSlotPropertyChanged;
        _subscribedCustom = null;

        _subscribedAssistants?.CollectionChanged -= HandleCustomAssistantsCollectionChanged;
        _subscribedAssistants = null;

        _subscribedModelSettings?.PropertyChanged -= HandleModelSettingsPropertyChanged;
        _subscribedModelSettings = null;

        _subscribedActiveCustomAssistant?.PropertyChanged -= HandleActiveCustomAssistantPropertyChanged;
        _subscribedActiveCustomAssistant = null;

        _subscribedActiveCustomConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedActiveCustomConfiguration = null;

        _subscribedSelectedCustomAssistant?.PropertyChanged -= HandleSelectedCustomAssistantPropertyChanged;
        _subscribedSelectedCustomAssistant = null;

        _subscribedSelectedCustomConfiguration?.PropertyChanged -= HandlePreviewSourceChanged;
        _subscribedSelectedCustomConfiguration = null;
    }

    private void HandleManualSlotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ManualHybridAssistant.Assistant)) return;

        if (_isAttached)
        {
            UpdateManualAssistantSubscription((HybridAssistant as ManualHybridAssistant)?.Assistant);
        }

        SyncFromModel();
    }

    private void HandleManualAssistantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Assistant.Configuration)) return;

        if (_isAttached)
        {
            UpdateManualAssistantSubscription(_subscribedManualAssistant);
        }

        SyncFromModel();
    }

    private void HandleCustomSlotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CustomHybridAssistant.AssistantId))
        {
            SyncFromModel();
        }
    }

    private void HandleModelSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModelSettings.SelectedCustomAssistant)) return;

        if (_isAttached)
        {
            UpdateActiveCustomAssistantSubscription(Settings?.Model.SelectedCustomAssistant);
        }

        SyncFromModel();
    }

    private void HandleActiveCustomAssistantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Assistant.Configuration):
                if (_isAttached)
                {
                    UpdateActiveCustomAssistantSubscription(_subscribedActiveCustomAssistant);
                }

                SyncFromModel();
                break;
            case nameof(CustomAssistant.Name) or nameof(CustomAssistant.Icon):
                SyncFromModel();
                break;
        }
    }

    private void HandleSelectedCustomAssistantPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Assistant.Configuration):
                if (_isAttached)
                {
                    UpdateSelectedCustomAssistantSubscription(_subscribedSelectedCustomAssistant);
                }

                SyncFromModel();
                break;
            case nameof(CustomAssistant.Name) or nameof(CustomAssistant.Icon):
                SyncFromModel();
                break;
        }
    }

    private void HandlePreviewSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(AssistantConfiguration.ModelId) or
            nameof(AssistantConfiguration.Name) or
            nameof(AssistantConfiguration.Endpoint) or
            nameof(AssistantConfiguration.SupportsToolCall) or
            nameof(AssistantConfiguration.InputModalities) or
            nameof(PresetAssistantConfiguration.ProviderId))
        {
            SyncFromModel();
        }
    }

    private void HandleCustomAssistantsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        SyncFromModel();
    }

    private void SyncFromModel()
    {
        HasCustomAssistants = CustomAssistants is { Count: > 0 };

        if (HybridAssistant is ManualHybridAssistant activeManual)
        {
            _manualDraft = activeManual;
        }

        AutoPreviewKey = ResolveAutoPreviewKey();
        ManualPreviewKey = ResolveManualPreviewKey(HybridAssistant as ManualHybridAssistant ?? _manualDraft);

        switch (HybridAssistant)
        {
            case CustomHybridAssistant custom:
            {
                var matchedCustom = custom.AssistantId != Guid.Empty
                    ? CustomAssistants?.FirstOrDefault(assistant => assistant.Id == custom.AssistantId)
                    : null;

                IsAutoMode = false;
                IsManualMode = false;
                IsCustomAssistantSelected = matchedCustom is not null;
                IsMissingCustomAssistant = matchedCustom is null;
                SelectedCustomAssistant = matchedCustom;
                if (_isAttached)
                {
                    UpdateSelectedCustomAssistantSubscription(SelectedCustomAssistant);
                }

                if (matchedCustom is null)
                {
                    TriggerPrimaryKey = new DynamicLocaleKey(LocaleKey.HybridAssistant_MissingCustomAssistant_Label);
                    TriggerSecondaryKey = null;
                    TriggerToolTipKey = new DynamicLocaleKey(LocaleKey.HybridAssistant_MissingCustomAssistant_ToolTip);
                }
                else
                {
                    var displayName = string.IsNullOrWhiteSpace(matchedCustom.Name)
                        ? matchedCustom.Id.ToString()
                        : matchedCustom.Name;
                    TriggerPrimaryKey = new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_CustomAssistant);
                    TriggerSecondaryKey = new DirectLocaleKey(displayName);
                    TriggerToolTipKey = null;
                }

                UpdateValidationErrors(ResolveValidationErrorKey(HybridAssistant, matchedCustom));
                break;
            }
            case ManualHybridAssistant manual:
            {
                UpdateSelectedCustomAssistantSubscription(null);
                IsAutoMode = false;
                IsManualMode = true;
                IsCustomAssistantSelected = false;
                IsMissingCustomAssistant = false;
                SelectedCustomAssistant = null;
                TriggerPrimaryKey = new DynamicLocaleKey(LocaleKey.HybridAssistant_SelectionMode_Manual);
                TriggerSecondaryKey = ManualPreviewKey;
                TriggerToolTipKey = null;
                UpdateValidationErrors(ResolveValidationErrorKey(manual, matchedCustom: null));
                break;
            }
            default:
            {
                UpdateSelectedCustomAssistantSubscription(null);
                IsAutoMode = true;
                IsManualMode = false;
                IsCustomAssistantSelected = false;
                IsMissingCustomAssistant = false;
                SelectedCustomAssistant = null;
                TriggerPrimaryKey = AutoModeLabelKey;
                TriggerSecondaryKey = AutoPreviewKey;
                TriggerToolTipKey = null;
                UpdateValidationErrors(HybridAssistant is not null ? ResolveValidationErrorKey(HybridAssistant, matchedCustom: null) : null);
                break;
            }
        }
    }

    private static DynamicLocaleKey? ResolveManualValidationErrorKey(AssistantConfiguration config)
    {
        if (string.IsNullOrWhiteSpace(config.ModelId))
        {
            return new DynamicLocaleKey(LocaleKey.HybridAssistant_ValidationError_NotConfigured);
        }

        var isInvalid = config switch
        {
            AdvancedAssistantConfiguration =>
                string.IsNullOrWhiteSpace(config.Endpoint) ||
                !Uri.TryCreate(config.Endpoint, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps,
            PresetAssistantConfiguration preset => string.IsNullOrWhiteSpace(preset.ProviderId),
            _ => false
        };

        return isInvalid ? new DynamicLocaleKey(LocaleKey.HybridAssistant_ValidationError_InvalidConfiguration) : null;
    }

    protected virtual DynamicLocaleKey? ResolveValidationErrorKey(HybridAssistant hybridAssistant, CustomAssistant? matchedCustom) =>
        hybridAssistant switch
        {
            CustomHybridAssistant when matchedCustom is null =>
                new DynamicLocaleKey(LocaleKey.HybridAssistant_ValidationError_MissingCustomAssistant),
            ManualHybridAssistant manual =>
                ResolveManualValidationErrorKey(manual.Assistant.Configuration),
            _ => null
        };

    private void UpdateValidationErrors(IDynamicLocaleKey? internalError)
    {
        if (internalError is null && _externalValidationError is null)
        {
            _internalValidationError = null;
            _lastExternalValidationError = null;
            if (!_hasValidationErrors) return;

            DataValidationErrors.ClearErrors(this);
            _hasValidationErrors = false;
            return;
        }

        if (_hasValidationErrors &&
            Equals(_internalValidationError, internalError) &&
            ReferenceEquals(_externalValidationError, _lastExternalValidationError))
        {
            return;
        }

        _internalValidationError = internalError;
        _lastExternalValidationError = _externalValidationError;

        var errors = new List<object>(2);
        if (internalError is not null) errors.Add(internalError);
        if (_externalValidationError is not null) errors.Add(_externalValidationError);
        DataValidationErrors.SetErrors(this, errors);
        _hasValidationErrors = true;
    }

    protected virtual DirectLocaleKey? ResolveAutoPreviewKey() =>
        Settings?.Model.SelectedCustomAssistant is { } currentAssistant
            ? ResolveAssistantDisplayKey(currentAssistant)
            : null;

    protected DirectLocaleKey? ResolveAssistantDisplayKey(Assistant assistant)
    {
        if (assistant is CustomAssistant customAssistant && !string.IsNullOrWhiteSpace(customAssistant.Name))
        {
            return new DirectLocaleKey(customAssistant.Name);
        }

        return ResolveConfigurationDisplayKey(assistant.Configuration);
    }

    private IDynamicLocaleKey ResolveManualPreviewKey(ManualHybridAssistant? manual) =>
        manual is not null
            ? ResolveConfigurationDisplayKey(manual.Assistant.Configuration) ??
              new DynamicLocaleKey(LocaleKey.HybridAssistant_Manual_NotConfigured)
            : new DynamicLocaleKey(LocaleKey.HybridAssistant_Manual_NotConfigured);

    private DirectLocaleKey? ResolveConfigurationDisplayKey(AssistantConfiguration configuration)
    {
        var catalogModel = _catalog?.ResolveModel(configuration);
        var displayName = catalogModel?.Model?.Name;
        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = configuration.Name;
        }

        if (string.IsNullOrWhiteSpace(displayName))
        {
            displayName = configuration.ModelId;
        }

        return string.IsNullOrWhiteSpace(displayName) ? null : new DirectLocaleKey(displayName);
    }
}