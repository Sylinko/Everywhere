using System.Net;
using System.Net.Sockets;
using Everywhere.AI;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Extensions;
using Microsoft.Extensions.Logging;
using ZLinq;

namespace Everywhere.Cloud;

/// <summary>
/// Fetches anonymous preset catalog snapshots from <c>everywhere-cloud</c> for relay and sponsor
/// providers that are not listed on <c>models.dev</c>. All remote URLs are restricted to public HTTPS.
/// </summary>
public sealed class CloudPresetModelCatalogSource(
    IHttpClientFactory httpClientFactory,
    ILogger<CloudPresetModelCatalogSource> logger,
    Uri? baseUri = null,
    string? cacheFilePath = null,
    SemanticVersion? clientVersion = null
) : ModelCatalogProvider<CloudPresetCatalogSnapshot, IReadOnlyList<CloudPresetProviderPatch>>(
        new CloudPresetModelCatalogClient(httpClientFactory, HttpClientName, baseUri, MaximumCatalogBytes),
        new CloudPresetCatalogCacheStore(
            cacheFilePath ?? Path.Combine(RuntimeConstants.CacheFolderPath, "cloud-preset-catalog.json"),
            MaximumCatalogBytes),
        logger),
    IPresetModelCatalogSource
{
    /// <summary>
    /// Names the anonymous transport configured against <see cref="CloudConstants.CloudBaseUrl"/>.
    /// </summary>
    public const string HttpClientName = "CloudPresetModelCatalogSource.Anonymous";

    public PresetModelCatalogContribution Contribution => Volatile.Read(ref _contribution);

    public event EventHandler? CatalogChanged;

    /// <summary>
    /// Increment whenever this client begins reading previously ignored fields from the <c>v1</c>
    /// payload so upgraded clients do not keep serving an older parsed cache on <c>304 Not Modified</c>.
    /// </summary>
    protected override int CacheVersion => 2;

    protected override bool CanRefresh => baseUri is not null || !string.IsNullOrEmpty(CloudConstants.CloudBaseUrl);

    private const long MaximumCatalogBytes = 16 * 1024 * 1024;

    private readonly SemanticVersion _clientVersion = clientVersion ?? RuntimeConstants.Version;
    private PresetModelCatalogContribution _contribution = PresetModelCatalogContribution.Empty;

    /// <inheritdoc />
    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        BindApplicationLifetime(cancellationToken);
        if (CanRefresh)
        {
            RefreshInBackground();
        }
        else
        {
            RestoreCacheAsync(cancellationToken).Detach(_logger.ToExceptionHandler());
        }

        return Task.CompletedTask;
    }

    protected override IReadOnlyList<CloudPresetProviderPatch> PrepareCatalog(CloudPresetCatalogSnapshot catalog)
    {
        if (catalog.Version != 1 || catalog.Providers is null)
        {
            throw new InvalidDataException("Unsupported cloud preset catalog document.");
        }

        var patches = new List<CloudPresetProviderPatch>(catalog.Providers.Count);
        foreach (var (providerKey, provider) in catalog.Providers)
        {
            var id = string.IsNullOrWhiteSpace(provider.Id) ? providerKey : provider.Id;
            if (string.IsNullOrWhiteSpace(id)) continue;

            if (!MatchesClientVersion(provider.ClientVersion, _clientVersion))
            {
                if (_logger.IsEnabled(LogLevel.Information))
                {
                    _logger.LogInformation("Skipped cloud preset provider {ProviderId} due to client_version {Requirement}.", id, provider.ClientVersion);
                }

                continue;
            }

            // Explicit unknown schema or rejected api skips the provider patch instead of silently falling back.
            var schema = ParseSchema(provider.Schema);
            if (!string.IsNullOrWhiteSpace(provider.Schema) && schema is null)
            {
                _logger.LogWarning("Skipped cloud preset provider {ProviderId} with unsupported schema {Schema}.", id, provider.Schema);
                continue;
            }

            var apiUrl = SanitizeHttpsUrl(provider.Api);
            if (!string.IsNullOrWhiteSpace(provider.Api) && apiUrl is null)
            {
                _logger.LogWarning("Skipped cloud preset provider {ProviderId} with rejected api URL.", id);
                continue;
            }

            var catalogSource = ParseCatalogSource(provider.CatalogSource);
            var toggleFormat = ParseToggleFormat(provider.OpenAIReasoningToggleFormat);
            var websiteUrl = SanitizeHttpsUrl(provider.WebsiteUrl);
            var apiKeyUrl = SanitizeHttpsUrl(provider.ApiKeyUrl);
            var docUrl = SanitizeHttpsUrl(provider.Doc);
            var lightIconUrl = SanitizeHttpsUrl(provider.LightIconUrl);
            var darkIconUrl = SanitizeHttpsUrl(provider.DarkIconUrl);
            var keywords = provider.SearchKeywords is { Count: > 0 } kws
                ? kws.AsValueEnumerable().Where(static word => !string.IsNullOrWhiteSpace(word)).ToArray()
                : null;

            List<PresetCatalogModelEntry>? modelEntries = null;
            HashSet<string>? knownIds = null;
            var hasAuthoritativeModels = false;
            if (provider.Models is not null)
            {
                modelEntries = new List<PresetCatalogModelEntry>(provider.Models.Count);
                knownIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (modelKey, model) in provider.Models)
                {
                    knownIds.Add(modelKey);
                    if (model.Id is { } modelId) knownIds.Add(modelId);

                    if (!MatchesClientVersion(model.ClientVersion, _clientVersion))
                    {
                        continue;
                    }

                    // Never silently fall back to provider defaults when a model explicitly declares an unsupported schema or bad endpoint.
                    var modelSchema = ParseSchema(model.Schema);
                    if (!string.IsNullOrWhiteSpace(model.Schema) && modelSchema is null)
                    {
                        _logger.LogWarning("Skipped cloud preset model {ProviderId}/{ModelKey} with unsupported schema {Schema}.", id, modelKey, model.Schema);
                        continue;
                    }

                    var modelApi = SanitizeHttpsUrl(model.Api);
                    if (!string.IsNullOrWhiteSpace(model.Api) && modelApi is null)
                    {
                        _logger.LogWarning("Skipped cloud preset model {ProviderId}/{ModelKey} with rejected api URL.", id, modelKey);
                        continue;
                    }

                    var targetModel = string.IsNullOrWhiteSpace(model.Id) ? model with { Id = modelKey } : model;
                    var explicitSpecializations = ParseSpecializations(model.Specializations);
                    var converted = PresetModelCatalogMapping.ConvertCatalogModel(
                        targetModel,
                        policy: null,
                        deprecationDate: PresetModelCatalogMapping.ParseDate(model.DeprecationDate),
                        specializations: explicitSpecializations,
                        isDefault: model.IsDefault,
                        iconUrl: SanitizeHttpsUrl(model.IconUrl));
                    if (converted is null) continue;

                    modelEntries.Add(new PresetCatalogModelEntry(
                        converted,
                        new ModelConnectionOverrides(modelSchema, modelApi, ParseToggleFormat(model.OpenAIReasoningToggleFormat)),
                        explicitSpecializations));
                }

                // Treat an explicit empty map as authoritative; reject all-malformed non-empty maps as non-authoritative.
                hasAuthoritativeModels = provider.Models.Count == 0 || modelEntries.Count > 0;
            }

            patches.Add(new CloudPresetProviderPatch(
                Id: id,
                CatalogSource: catalogSource,
                IsHidden: provider.Hidden,
                DisplayNameKey: provider.Name,
                GroupId: string.IsNullOrWhiteSpace(provider.GroupId) ? null : provider.GroupId,
                GroupDisplayNameKey: provider.GroupName,
                VariantDisplayNameKey: provider.VariantName,
                SearchKeywords: keywords is { Length: > 0 } ? new ValueArray<string>(keywords) : null,
                LightIconUrl: lightIconUrl,
                DarkIconUrl: darkIconUrl,
                ConnectionOverrides: new ModelConnectionOverrides(schema, apiUrl, toggleFormat),
                OfficialWebsiteUrl: websiteUrl,
                ApiKeyUrl: apiKeyUrl,
                DocumentationUrl: docUrl,
                BadgeKey: provider.Badge,
                Order: provider.Order,
                Models: modelEntries,
                HasAuthoritativeModels: hasAuthoritativeModels,
                SourceModelIds: knownIds));
        }

        return patches;
    }

    protected override void ApplyCatalog(IReadOnlyList<CloudPresetProviderPatch> patches, bool isAuthoritative)
    {
        if (IsDisposed) return;

        Volatile.Write(ref _contribution, new PresetModelCatalogContribution(isAuthoritative, CloudPatches: patches));
    }

    protected override void ClearPublishedCatalog()
    {
        if (IsDisposed) return;

        Volatile.Write(ref _contribution, PresetModelCatalogContribution.Empty);
    }

    protected override void OnCatalogChanged()
    {
        if (IsDisposed) return;

        RaiseCatalogChanged(CatalogChanged);
    }

    private static bool MatchesClientVersion(string? requirement, SemanticVersion currentVersion)
    {
        if (string.IsNullOrWhiteSpace(requirement)) return true;

        return SemanticVersionRange.TryParse(requirement, out var range) && range.Contains(currentVersion);
    }

    private static PresetModelCatalogSource? ParseCatalogSource(string? value) => value?.ToLowerInvariant() switch
    {
        "cloud" => PresetModelCatalogSource.Cloud,
        "models_dev" => PresetModelCatalogSource.ModelsDev,
        _ => null
    };

    private static ModelProviderSchema? ParseSchema(string? value) =>
        Enum.TryParse<ModelProviderSchema>(value, ignoreCase: true, out var schema) && Enum.IsDefined(schema) ? schema : null;

    private static OpenAIReasoningToggleFormat? ParseToggleFormat(string? value) =>
        Enum.TryParse<OpenAIReasoningToggleFormat>(value, ignoreCase: true, out var format) && Enum.IsDefined(format) ? format : null;

    private static ModelSpecializations? ParseSpecializations(ValueArray<string>? values)
    {
        if (values is not { Count: > 0 } list) return null;

        var flags = ModelSpecializations.Default;
        foreach (var item in list)
        {
            if (Enum.TryParse<ModelSpecializations>(item, ignoreCase: true, out var flag) && Enum.IsDefined(flag))
            {
                flags |= flag;
            }
        }

        return flags;
    }

    private string? SanitizeHttpsUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            !uri.IsLoopback &&
            !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) &&
            !IsPrivateIpAddress(uri.Host))
        {
            return uri.AbsoluteUri.TrimEnd('/');
        }

        _logger.LogWarning("Rejected unsafe cloud preset catalog URL: {Url}", raw);
        return null;
    }

    private static bool IsPrivateIpAddress(string host)
    {
        if (!IPAddress.TryParse(host, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6None)) return true;

        var bytes = address.GetAddressBytes();
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork =>
                bytes[0] is 0 or 10 or 127 ||
                (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) ||
                (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                (bytes[0] == 192 && bytes[1] == 168) ||
                (bytes[0] == 169 && bytes[1] == 254),
            AddressFamily.InterNetworkV6 =>
                address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (bytes[0] & 0xFE) == 0xFC,
            _ => false
        };
    }
}
