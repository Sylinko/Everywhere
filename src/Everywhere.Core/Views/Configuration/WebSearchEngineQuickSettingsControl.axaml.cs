using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Data;
using Everywhere.Configuration;

namespace Everywhere.Views;

public partial class WebSearchEngineQuickSettingsControl : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    private readonly WebSearchEngineSettings _settings;

    private INotifyDataErrorInfo? _observedProviderErrors;
    private INotifyPropertyChanged? _observedProviderPropertyChanged;
    private bool _isSubscribed;
    private bool _isRefreshingValidation;

    public WebSearchEngineQuickSettingsControl(WebSearchEngineSettings settings)
    {
        _settings = settings;
        InitializeComponent();

        ItemsSource = settings.Providers.Values;
        this[!SelectedItemProperty] = CompiledBinding.Create(
            (WebSearchEngineSettings x) => x.SelectedProvider,
            source: settings,
            mode: BindingMode.TwoWay);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isSubscribed) return;

        _isSubscribed = true;
        _settings.PropertyChanged += HandleSettingsPropertyChanged;
        AttachProvider(_settings.SelectedProvider);
        RefreshValidation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (!_isSubscribed) return;

        _isSubscribed = false;
        _settings.PropertyChanged -= HandleSettingsPropertyChanged;
        DetachProvider();
    }

    private void HandleSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(WebSearchEngineSettings.SelectedProvider) and not nameof(WebSearchEngineSettings.SelectedProviderId))
        {
            return;
        }

        AttachProvider(_settings.SelectedProvider);
        RefreshValidation();
    }

    private void HandleProviderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(INotifyDataErrorInfo.HasErrors)) return;

        RefreshValidation();
    }

    private void HandleProviderErrorsChanged(object? sender, DataErrorsChangedEventArgs e)
    {
        RefreshValidation();
    }

    private void AttachProvider(IWebSearchEngineProvider? provider)
    {
        DetachProvider();

        if (provider is INotifyPropertyChanged propertyChanged)
        {
            _observedProviderPropertyChanged = propertyChanged;
            _observedProviderPropertyChanged.PropertyChanged += HandleProviderPropertyChanged;
        }

        if (provider is INotifyDataErrorInfo errorInfo)
        {
            _observedProviderErrors = errorInfo;
            _observedProviderErrors.ErrorsChanged += HandleProviderErrorsChanged;
        }
    }

    private void DetachProvider()
    {
        if (_observedProviderPropertyChanged is not null)
        {
            _observedProviderPropertyChanged.PropertyChanged -= HandleProviderPropertyChanged;
            _observedProviderPropertyChanged = null;
        }

        if (_observedProviderErrors is not null)
        {
            _observedProviderErrors.ErrorsChanged -= HandleProviderErrorsChanged;
            _observedProviderErrors = null;
        }
    }

    private void RefreshValidation()
    {
        // Guard against synchronous ValidateAllProperties -> ErrorsChanged/HasErrors re-entrancy.
        if (_isRefreshingValidation) return;

        _isRefreshingValidation = true;
        try
        {
            var provider = _settings.SelectedProvider;
            if (provider is null)
            {
                DataValidationErrors.SetErrors(this, [LocaleKey.BuiltInChatPlugin_Web_NoWebSearchEngineProviderSelected_ErrorMessage.I18N()]);
                return;
            }

            if (provider.Validate())
            {
                DataValidationErrors.ClearErrors(this);
                return;
            }

            DataValidationErrors.SetErrors(this, [LocaleKey.WebSearchEngineProvider_ConfigurationIncomplete_ValidationError.I18N()]);
        }
        finally
        {
            _isRefreshingValidation = false;
        }
    }
}

