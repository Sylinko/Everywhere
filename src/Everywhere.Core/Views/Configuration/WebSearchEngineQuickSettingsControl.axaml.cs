using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Data;
using Everywhere.Configuration;

namespace Everywhere.Views;

public partial class WebSearchEngineQuickSettingsControl : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    private readonly WebSearchEngineSelection _selection;

    private INotifyDataErrorInfo? _observedProviderErrors;
    private INotifyPropertyChanged? _observedProviderPropertyChanged;
    private bool _isSubscribed;
    private bool _isRefreshingValidation;

    public WebSearchEngineQuickSettingsControl(WebSearchEngineSelection selection)
    {
        _selection = selection;
        InitializeComponent();

        this[!ItemsSourceProperty] = CompiledBinding.Create(
            static (WebSearchEngineSelection x) => x.AvailableProviders,
            source: selection,
            mode: BindingMode.OneWay);
        this[!SelectedItemProperty] = CompiledBinding.Create(
            static (WebSearchEngineSelection x) => x.SelectedProvider,
            source: selection,
            mode: BindingMode.TwoWay);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isSubscribed) return;

        _isSubscribed = true;
        _selection.PropertyChanged += HandleSelectionPropertyChanged;
        AttachProvider(_selection.SelectedProvider);
        RefreshValidation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (!_isSubscribed) return;

        _isSubscribed = false;
        _selection.PropertyChanged -= HandleSelectionPropertyChanged;
        DetachProvider();
    }

    private void HandleSelectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(WebSearchEngineSelection.SelectedProvider)
            and not nameof(WebSearchEngineSelection.AvailableProviders))
        {
            return;
        }

        AttachProvider(_selection.SelectedProvider);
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
            var provider = _selection.SelectedProvider;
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

