using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Avalonia.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Cloud;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Views;
using Everywhere.Web;

namespace Everywhere.Configuration;

/// <summary>
/// Well-known built-in web search engine provider identifiers.
/// </summary>
public static class WebSearchEngineProviderIds
{
    public const string Official = "Official";
    public const string AnySearch = "AnySearch";
    public const string Bocha = "Bocha";
    public const string Brave = "Brave";
    public const string SearXng = "SearXNG";
    public const string Tavily = "Tavily";
}

/// <summary>
/// Represents a web search provider selectable in Web Search settings.
/// </summary>
public interface IWebSearchEngineProvider
{
    string Id { get; }

    IDynamicLocaleKey HeaderKey { get; }

    string? IconUrl { get; }

    string? DocumentsUrl { get; }

    SettingsItems SettingsItems { get; }

    bool Validate();

    IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory);
}

[GeneratedSettingsItems]
public sealed partial class OfficialWebSearchEngineSettings : ObservableObject
{
    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.OfficialWebSearchEngineProvider_Depth_Header,
        LocaleKey.OfficialWebSearchEngineProvider_Depth_Description)]
    [SettingsItem(Group = "_")]
    public partial OfficialConnector.SearchDepth Depth { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.OfficialWebSearchEngineProvider_Topic_Header,
        LocaleKey.OfficialWebSearchEngineProvider_Topic_Description)]
    [SettingsItem(Group = "_")]
    public partial OfficialConnector.SearchTopic Topic { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.OfficialWebSearchEngineProvider_TimeRange_Header,
        LocaleKey.OfficialWebSearchEngineProvider_TimeRange_Description)]
    [SettingsItem(Group = "_")]
    public partial OfficialConnector.SearchTimeRange TimeRange { get; set; }
}

[GeneratedSettingsItems]
public sealed partial class OfficialWebSearchEngineProvider(IServiceProvider serviceProvider) : ObservableObject, IWebSearchEngineProvider
{
    [JsonIgnore]
    [SettingsItemIgnore]
    public string Id => WebSearchEngineProviderIds.Official;

    [JsonIgnore]
    [SettingsItemIgnore]
    public IDynamicLocaleKey HeaderKey { get; } = new DynamicLocaleKey(LocaleKey.WebSearchEngineProvider_Official);

    [JsonIgnore]
    [SettingsItemIgnore]
    public string IconUrl => "avares://Everywhere.Core/Assets/Icons/everywhere-rounded.png";

    [JsonIgnore]
    [SettingsItemIgnore]
    public string? DocumentsUrl => null;

    [SettingsItemIgnore]
    public OfficialWebSearchEngineSettings Settings { get; } = new();

    [DynamicLocaleKey(LocaleKey.Empty)]
    [SettingsItem(Classes = ["Ghost", "NoHeading"])]
    public SettingsControl<OfficialWebSearchProviderSettingsControl> SettingsControl =>
        new(() => new OfficialWebSearchProviderSettingsControl(serviceProvider, Settings));

    public bool Validate() => true;

    public IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new OfficialConnector(httpClientFactory.CreateClient(nameof(ICloudClient)), Settings);

    public override bool Equals(object? obj) =>
        obj is IWebSearchEngineProvider provider && string.Equals(Id, provider.Id, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}

// Use ObservableObject + explicit INotifyDataErrorInfo instead of ObservableValidator so
// System.ComponentModel.DataAnnotations.ValidationAttributeStore does not permanently pin
// collectible mod provider Type instances across hot reloads.
public abstract class ThirdPartyWebSearchEngineProvider : ObservableObject, INotifyDataErrorInfo, IWebSearchEngineProvider
{
    [JsonIgnore]
    [SettingsItemIgnore]
    public abstract string Id { get; }

    [JsonIgnore]
    [SettingsItemIgnore]
    public abstract IDynamicLocaleKey HeaderKey { get; }

    [JsonIgnore]
    [SettingsItemIgnore]
    public abstract string? IconUrl { get; }

    [JsonIgnore]
    [SettingsItemIgnore]
    public abstract string? DocumentsUrl { get; }

    [JsonIgnore]
    public abstract SettingsItems SettingsItems { get; }

    [JsonIgnore]
    [SettingsItemIgnore]
    public bool HasErrors => _errors.Count > 0;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    private readonly Dictionary<string, string> _errors = new(StringComparer.Ordinal);

    public IEnumerable GetErrors(string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return _errors.Values.ToArray();
        }

        return _errors.TryGetValue(propertyName, out var error) ? (string[])[error] : [];
    }

    public bool Validate()
    {
        ValidateProperties();
        return !HasErrors;
    }

    protected virtual void ValidateProperties() { }

    protected void SetPropertyError(string propertyName, string? errorMessage)
    {
        var hadErrors = _errors.Count > 0;
        var changed = string.IsNullOrEmpty(errorMessage)
            ? _errors.Remove(propertyName)
            : _errors.TryGetValue(propertyName, out var existing)
                ? !string.Equals(existing, errorMessage, StringComparison.Ordinal) && UpdateError()
                : UpdateError();

        if (!changed) return;

        if (_errors.Count > 0 != hadErrors)
        {
            OnPropertyChanged(nameof(HasErrors));
        }

        ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));

        bool UpdateError()
        {
            _errors[propertyName] = errorMessage;
            return true;
        }
    }

    public abstract IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory);

    protected static Uri EnsureUri(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not "http" and not "https")
        {
            throw new HandledException(
                new ArgumentException(
                    $"The configured web-search endpoint '{url}' is not a valid absolute HTTP or HTTPS URL. Ask the user to correct it in Settings > Web Search."),
                LocaleKey.BuiltInChatPlugin_Web_InvalidWebSearchEngineEndpoint_ErrorMessage);
        }

        // Extract only the base URI without query parameters
        return new UriBuilder(uri) { Query = string.Empty }.Uri;
    }

    public override bool Equals(object? obj) =>
        obj is IWebSearchEngineProvider provider && string.Equals(Id, provider.Id, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
}

[GeneratedSettingsItems]
public abstract partial class OptionalApiKeyWebSearchEngineProvider(
    string id,
    IDynamicLocaleKey headerKey,
    string? iconUrl,
    string? docsUrl,
    string defaultEndPoint,
    ObservableCollection<ApiKey> apiKeys,
    string? apiKeyUrl = null
) : ThirdPartyWebSearchEngineProvider
{
    [JsonIgnore]
    [SettingsItemIgnore]
    public override string Id { get; } = id;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override IDynamicLocaleKey HeaderKey { get; } = headerKey;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string? IconUrl { get; } = iconUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string? DocumentsUrl { get; } = docsUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    public string? ApiKeyUrl { get; } = apiKeyUrl ?? docsUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActualEndPoint))]
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineProvider_EndPoint_Header,
        LocaleKey.WebSearchEngineProvider_EndPoint_Description)]
    [SettingsItem(Group = "_", Modifier = nameof(ApplyEndPointDefaultValueItem))]
    public partial string? EndPoint { get; set; }

    [JsonIgnore]
    [SettingsItemIgnore]
    public string ActualEndPoint => string.IsNullOrEmpty(EndPoint) ? defaultEndPoint : EndPoint;

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Guid ApiKey { get; set; }

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineProvider_ApiKey_Header_Optional,
        LocaleKey.WebSearchEngineProvider_ApiKey_Description)]
    [SettingsItem(
        Group = "_",
        DocumentUrlBindingPath = nameof(ApiKeyUrl),
        DocumentTextKey = LocaleKey.Common_ClickToGet)]
    public SettingsControl<ApiKeyComboBox> ApiKeyControl => new(
        () => new ApiKeyComboBox(apiKeys)
        {
            [!ApiKeyComboBox.SelectedIdProperty] = CompiledBinding.Create(
                (OptionalApiKeyWebSearchEngineProvider x) => x.ApiKey,
                source: this,
                mode: BindingMode.TwoWay)
        },
        isCacheEnabled: false);

    /// <summary>
    /// Uses the documentation URL for API key setup. Mods compiled before the separate
    /// API key URL was added require this six-parameter constructor.
    /// </summary>
    protected OptionalApiKeyWebSearchEngineProvider(
        string id,
        IDynamicLocaleKey headerKey,
        string? iconUrl,
        string? docsUrl,
        string defaultEndPoint,
        ObservableCollection<ApiKey> apiKeys
    ) : this(id, headerKey, iconUrl, docsUrl, defaultEndPoint, apiKeys, apiKeyUrl: null)
    {
    }

    private SettingsDefaultValueItem ApplyEndPointDefaultValueItem(SettingsStringItem item)
    {
        item.PlaceholderText = defaultEndPoint;
        return new SettingsDefaultValueItem(item)
        {
            ResetCommand = new RelayCommand(() => EndPoint = null)
        };
    }
}

public sealed class AnySearchWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys
) : OptionalApiKeyWebSearchEngineProvider(
    WebSearchEngineProviderIds.AnySearch,
    new DirectLocaleKey("AnySearch"),
    "avares://Everywhere.Core/Assets/Icons/anysearch-color.png",
    "https://www.anysearch.com",
    "https://api.anysearch.com/v1/search",
    apiKeys)
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory)
    {
        return new AnySearchConnector(
            Configuration.ApiKey.GetKey(ApiKey), // can be null
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
    }
}

[GeneratedSettingsItems]
public abstract partial class ApiKeyWebSearchEngineProvider(
    string id,
    IDynamicLocaleKey headerKey,
    string? iconUrl,
    string? docsUrl,
    string defaultEndPoint,
    ObservableCollection<ApiKey> apiKeys,
    string? apiKeyUrl = null
) : ThirdPartyWebSearchEngineProvider
{
    [JsonIgnore]
    [SettingsItemIgnore]
    public override string Id { get; } = id;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override IDynamicLocaleKey HeaderKey { get; } = headerKey;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string? IconUrl { get; } = iconUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string? DocumentsUrl { get; } = docsUrl;

    [JsonIgnore]
    [SettingsItemIgnore]
    public string? ApiKeyUrl { get; } = apiKeyUrl ?? docsUrl;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActualEndPoint))]
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineProvider_EndPoint_Header,
        LocaleKey.WebSearchEngineProvider_EndPoint_Description)]
    [SettingsItem(Group = "_", Modifier = nameof(ApplyEndPointDefaultValueItem))]
    public partial string? EndPoint { get; set; }

    [JsonIgnore]
    [SettingsItemIgnore]
    protected string ActualEndPoint => string.IsNullOrEmpty(EndPoint) ? defaultEndPoint : EndPoint;

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Guid ApiKey { get; set; }

    partial void OnApiKeyChanged(Guid value) => ValidateApiKey(value);

    protected override void ValidateProperties() => ValidateApiKey(ApiKey);

    private void ValidateApiKey(Guid value) => SetPropertyError(nameof(ApiKey), Configuration.ApiKey.Validate(value)?.ErrorMessage);

    [JsonIgnore]
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineProvider_ApiKey_Header,
        LocaleKey.WebSearchEngineProvider_ApiKey_Description)]
    [SettingsItem(
        Group = "_",
        DocumentUrlBindingPath = nameof(ApiKeyUrl),
        DocumentTextKey = LocaleKey.Common_ClickToGet)]
    public SettingsControl<ApiKeyComboBox> ApiKeyControl => new(
        () => new ApiKeyComboBox(apiKeys)
        {
            [!ApiKeyComboBox.SelectedIdProperty] = CompiledBinding.Create(
                (ApiKeyWebSearchEngineProvider x) => x.ApiKey,
                source: this,
                mode: BindingMode.TwoWay)
        },
        isCacheEnabled: false);

    /// <summary>
    /// Uses the documentation URL for API key setup. Mods compiled before the separate
    /// API key URL was added require this six-parameter constructor.
    /// </summary>
    protected ApiKeyWebSearchEngineProvider(
        string id,
        IDynamicLocaleKey headerKey,
        string? iconUrl,
        string? docsUrl,
        string defaultEndPoint,
        ObservableCollection<ApiKey> apiKeys
    ) : this(id, headerKey, iconUrl, docsUrl, defaultEndPoint, apiKeys, apiKeyUrl: null)
    {
    }

    protected SettingsDefaultValueItem ApplyEndPointDefaultValueItem(SettingsStringItem item)
    {
        item.PlaceholderText = defaultEndPoint;
        return new SettingsDefaultValueItem(item)
        {
            ResetCommand = new RelayCommand(() => EndPoint = null)
        };
    }

    protected static string EnsureApiKey(Guid id) =>
        Configuration.ApiKey.GetKey(id) ??
        throw new HandledException(
            new UnauthorizedAccessException(
                "The API key required by the configured web-search provider is missing. Ask the user to configure it in Settings > Web Search."),
            LocaleKey.BuiltInChatPlugin_Web_WebSearchEngineApiKeyNotSet_ErrorMessage);
}

public sealed class BochaWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys
) : ApiKeyWebSearchEngineProvider(
    WebSearchEngineProviderIds.Bocha,
    new DynamicLocaleKey(LocaleKey.WebSearchEngineProvider_Bocha),
    "avares://Everywhere.Core/Assets/Icons/bocha-color.png",
    "https://open.bochaai.com",
    "https://api.bocha.cn/v1/web-search",
    apiKeys,
    apiKeyUrl: "https://open.bochaai.com/api-keys")
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new BochaConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

public sealed class BraveWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys
) : ApiKeyWebSearchEngineProvider(
    WebSearchEngineProviderIds.Brave,
    new DirectLocaleKey("Brave"),
    "avares://Everywhere.Core/Assets/Icons/brave-color.png",
    "https://brave.com/search/api",
    "https://api.search.brave.com/res/v1/web/search",
    apiKeys,
    apiKeyUrl: "https://api-dashboard.search.brave.com/app/keys")
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new BraveConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

[GeneratedSettingsItems]
public sealed partial class SearXNGWebSearchEngineProvider : ThirdPartyWebSearchEngineProvider
{
    private const string DefaultEndPoint = "https://searxng.example.com/search";

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string Id => WebSearchEngineProviderIds.SearXng;

    [JsonIgnore]
    [SettingsItemIgnore]
    public override IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("SearXNG");

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string IconUrl => "avares://Everywhere.Core/Assets/Icons/searxng-color.svg";

    [JsonIgnore]
    [SettingsItemIgnore]
    public override string DocumentsUrl => "https://docs.searxng.org";

    [ObservableProperty]
    [DynamicLocaleKey(
        LocaleKey.WebSearchEngineProvider_EndPoint_Header,
        LocaleKey.WebSearchEngineProvider_EndPoint_Description)]
    [DefaultValue(DefaultEndPoint)]
    public partial string? EndPoint { get; set; }

    partial void OnEndPointChanged(string? value) => ValidateEndPointProperty(value);

    protected override void ValidateProperties() => ValidateEndPointProperty(EndPoint);

    private void ValidateEndPointProperty(string? value) => SetPropertyError(nameof(EndPoint), ValidateEndPoint(value)?.ErrorMessage);

    public static ValidationResult? ValidateEndPoint(string? endPoint)
    {
        if (string.IsNullOrWhiteSpace(endPoint))
        {
            return ValidationResult.Success;
        }

        if (!Uri.TryCreate(endPoint, UriKind.Absolute, out var uri) || uri.Scheme is not "http" and not "https")
        {
            return new ValidationResult(LocaleKey.BuiltInChatPlugin_Web_InvalidWebSearchEngineEndpoint_ErrorMessage.I18N());
        }

        return ValidationResult.Success;
    }

    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new SearxngConnector(
            httpClientFactory.CreateClient(),
            EnsureUri(string.IsNullOrWhiteSpace(EndPoint) ? DefaultEndPoint : EndPoint));
}

public sealed class TavilyWebSearchEngineProvider(
    ObservableCollection<ApiKey> apiKeys
) : ApiKeyWebSearchEngineProvider(
    WebSearchEngineProviderIds.Tavily,
    new DirectLocaleKey("Tavily"),
    "avares://Everywhere.Core/Assets/Icons/tavily-color.svg",
    "https://tavily.com",
    "https://api.tavily.com/search",
    apiKeys,
    apiKeyUrl: "https://app.tavily.com/home")
{
    public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) =>
        new TavilyConnector(
            EnsureApiKey(ApiKey),
            httpClientFactory.CreateClient(),
            EnsureUri(ActualEndPoint));
}

public sealed partial class WebSearchEngineSettings : ObservableObject
{
    [SettingsItemIgnore]
    public ObservableImmutableDictionary<string, IWebSearchEngineProvider> Providers { get; }

    [SettingsItemIgnore]
    [ObservableProperty]
    public partial string SelectedProviderId { get; set; } = WebSearchEngineProviderIds.AnySearch;

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial ObservableCollection<ApiKey> ApiKeys { get; set; }

    public WebSearchEngineSettings(IServiceProvider serviceProvider)
    {
        ApiKeys = [];
        Providers = new ObservableImmutableDictionary<string, IWebSearchEngineProvider>(
            [
                MakeKeyValuePair(new OfficialWebSearchEngineProvider(serviceProvider)),
                MakeKeyValuePair(new AnySearchWebSearchEngineProvider(ApiKeys)),
                MakeKeyValuePair(new BochaWebSearchEngineProvider(ApiKeys)),
                MakeKeyValuePair(new BraveWebSearchEngineProvider(ApiKeys)),
                MakeKeyValuePair(new SearXNGWebSearchEngineProvider()),
                MakeKeyValuePair(new TavilyWebSearchEngineProvider(ApiKeys)),
            ],
            StringComparer.OrdinalIgnoreCase);

        static KeyValuePair<string, IWebSearchEngineProvider> MakeKeyValuePair(IWebSearchEngineProvider provider)
        {
            return new KeyValuePair<string, IWebSearchEngineProvider>(provider.Id, provider);
        }
    }
}
