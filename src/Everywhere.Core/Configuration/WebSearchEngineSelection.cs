using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Common;

namespace Everywhere.Configuration;

/// <summary>
/// Projects persisted web search engine settings and runtime registry state into settings UI selection bindings.
/// </summary>
[GeneratedSettingsItems]
public sealed partial class WebSearchEngineSelection : ObservableObject, IDisposable
{
    /// <summary>
    /// Gets the active list of built-in and mod-contributed providers.
    /// </summary>
    [SettingsItemIgnore]
    public IReadOnlyList<IWebSearchEngineProvider> AvailableProviders => _registry.Providers;

    /// <summary>
    /// Gets or sets the currently selected web search engine provider.
    /// </summary>
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineSettings_SelectedProvider_Header,
        LocaleKey.WebSearchEngineSettings_SelectedProvider_Description)]
    [SettingsSelectionItem(
        nameof(AvailableProviders),
        DataTemplateKey = typeof(IWebSearchEngineProvider),
        Group = LocaleKey.BuiltInChatPlugin_Web_WebSearch_Header,
        DocumentUrlBindingPath = $"{nameof(SelectedProvider)}.{nameof(IWebSearchEngineProvider.DocumentsUrl)}",
        DocumentTextKey = LocaleKey.Common_OfficialWebsite)]
    [SettingsItems(IsExpanded = true)]
    public IWebSearchEngineProvider? SelectedProvider
    {
        get => _registry.TryGetProvider(_settings.SelectedProviderId);
        set
        {
            // Ignore null so transient ComboBox/ItemsSource updates (such as mod hot-unload)
            // preserve the persisted SelectedProviderId until the provider loads again.
            if (value is null || string.Equals(_settings.SelectedProviderId, value.Id, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _settings.SelectedProviderId = value.Id;
        }
    }

    private readonly WebSearchEngineSettings _settings;
    private readonly IWebSearchEngineRegistry _registry;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebSearchEngineSelection"/> class.
    /// </summary>
    /// <param name="settings">Persisted web search engine settings.</param>
    /// <param name="registry">Runtime registry providing built-in and dynamic providers.</param>
    public WebSearchEngineSelection(WebSearchEngineSettings settings, IWebSearchEngineRegistry registry)
    {
        _settings = settings;
        _registry = registry;
        _registry.ProvidersChanged += HandleRegistryProvidersChanged;
        _settings.PropertyChanged += HandleSettingsPropertyChanged;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;

        _isDisposed = true;
        _registry.ProvidersChanged -= HandleRegistryProvidersChanged;
        _settings.PropertyChanged -= HandleSettingsPropertyChanged;
    }

    private void HandleRegistryProvidersChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.PostOnDemand(() =>
        {
            if (_isDisposed) return;

            OnPropertyChanged(nameof(AvailableProviders));
            OnPropertyChanged(nameof(SelectedProvider));
        });
    }

    private void HandleSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WebSearchEngineSettings.SelectedProviderId) or null or "")
        {
            OnPropertyChanged(nameof(SelectedProvider));
        }
    }
}
