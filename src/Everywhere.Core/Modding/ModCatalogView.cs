using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding;

/// <summary>
/// Represents one subscribed repository source's catalog entry for a mod, pre-evaluated against the current host environment.
/// </summary>
public sealed record ModResolvedCatalogItem(
    ModSourceInfo Source,
    ModIndex Index,
    ModIndexEntry Entry,
    ModIndexVersion? CompatibleVersion,
    ModIndexVersion? DisplayVersion,
    IDynamicLocaleKey? IncompatibilityReason,
    IReadOnlyDictionary<string, string>? CategoryTitle,
    int SourceOrder,
    int ModOrder,
    Uri? ActiveIndexUri = null
);

/// <summary>
/// Provides an immutable, UI-independent view over fetched repository catalog snapshots, configured sources,
/// and the running host environment for source name resolution, primary-catalog selection, signature checks,
/// and available-update detection.
/// </summary>
public sealed class ModCatalogView
{
    /// <summary>
    /// Gets an empty catalog view with no fetched snapshots or configured sources.
    /// </summary>
    public static ModCatalogView Empty { get; } = new([], [], host: null);

    /// <summary>
    /// Gets the raw catalog snapshots backing this view in source priority order.
    /// </summary>
    public IReadOnlyList<ModSourceCatalogSnapshot> Snapshots { get; }

    /// <summary>
    /// Gets the host environment against which compatibility and updates were evaluated.
    /// </summary>
    public ModHostEnvironment? Host { get; }

    /// <summary>
    /// Gets all mod identifiers present in at least one non-empty catalog snapshot.
    /// </summary>
    public IReadOnlyCollection<string> CatalogModIds => _catalogsByModId.Keys;

    private readonly Dictionary<string, ModSourceInfo> _sourcesById;
    private readonly Dictionary<string, ModSourceCatalogSnapshot> _snapshotsBySourceId;
    private readonly Dictionary<string, List<ModResolvedCatalogItem>> _catalogsByModId;
    private readonly IReadOnlyList<ModSourceInfo> _configuredSources;
    private readonly ModRevocationList? _officialRevocations;

    /// <summary>
    /// Initializes a new <see cref="ModCatalogView"/> from <paramref name="snapshots"/> and <paramref name="configuredSources"/>.
    /// </summary>
    public ModCatalogView(
        IReadOnlyList<ModSourceCatalogSnapshot> snapshots,
        IReadOnlyList<ModSourceInfo> configuredSources,
        ModHostEnvironment? host,
        ModRevocationList? officialRevocations = null)
    {
        Snapshots = snapshots;
        _configuredSources = configuredSources;
        Host = host;
        _officialRevocations = officialRevocations;

        _sourcesById = new Dictionary<string, ModSourceInfo>(configuredSources.Count, StringComparer.Ordinal);
        foreach (var source in configuredSources)
        {
            _sourcesById.TryAdd(source.Id, source);
        }

        _snapshotsBySourceId = new Dictionary<string, ModSourceCatalogSnapshot>(snapshots.Count, StringComparer.Ordinal);
        _catalogsByModId = new Dictionary<string, List<ModResolvedCatalogItem>>(StringComparer.Ordinal);

        for (var sourceOrder = 0; sourceOrder < snapshots.Count; sourceOrder++)
        {
            var snapshot = snapshots[sourceOrder];
            _snapshotsBySourceId.TryAdd(snapshot.Source.Id, snapshot);
            if (snapshot.Index is null) continue;

            for (var modOrder = 0; modOrder < snapshot.Index.Mods.Length; modOrder++)
            {
                var entry = snapshot.Index.Mods[modOrder];
                if (!_catalogsByModId.TryGetValue(entry.Id, out var bucket))
                {
                    bucket = [];
                    _catalogsByModId[entry.Id] = bucket;
                }
                else if (bucket.Any(existing => string.Equals(existing.Source.Id, snapshot.Source.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                bucket.Add(
                    CreateResolvedCatalogItem(
                        snapshot.Source,
                        snapshot.Index,
                        entry,
                        host,
                        sourceOrder,
                        modOrder,
                        snapshot.ActiveIndexUri));
            }
        }
    }

    /// <summary>
    /// Returns all enabled subscribed catalog entries available for <paramref name="modId"/> in source priority order.
    /// </summary>
    public IReadOnlyList<ModResolvedCatalogItem> GetAvailableCatalogs(string modId)
    {
        return _catalogsByModId.TryGetValue(modId, out var list) ? list : [];
    }

    /// <summary>
    /// Finds a configured source by canonical <paramref name="sourceId"/>, or <see langword="null"/> when absent.
    /// </summary>
    public ModSourceInfo? FindConfiguredSource(string sourceId) => _sourcesById.GetValueOrDefault(sourceId);

    /// <summary>
    /// Finds a configured source whose primary URL or mirrors match <paramref name="sourceUrl"/>.
    /// </summary>
    public ModSourceInfo? FindConfiguredSourceByUrl(string sourceUrl) =>
        FindConfiguredSourceByUrl(_configuredSources, sourceUrl);

    /// <summary>
    /// Finds a configured source in <paramref name="sources"/> whose primary URL or mirrors match <paramref name="sourceUrl"/>.
    /// </summary>
    public static ModSourceInfo? FindConfiguredSourceByUrl(IReadOnlyList<ModSourceInfo> sources, string sourceUrl)
    {
        var normalized = NormalizeUrl(sourceUrl);
        foreach (var source in sources)
        {
            var sourceNormalized = NormalizeUrl(source.Url);
            if (string.Equals(sourceNormalized, normalized, StringComparison.OrdinalIgnoreCase) ||
                source.Mirrors.Any(mirror => string.Equals(NormalizeUrl(mirror), normalized, StringComparison.OrdinalIgnoreCase)))
            {
                return source;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds the latest fetched snapshot for <paramref name="sourceId"/>, if present.
    /// </summary>
    public ModSourceCatalogSnapshot? FindSnapshot(string sourceId) => _snapshotsBySourceId.GetValueOrDefault(sourceId);

    /// <summary>
    /// Determines whether <paramref name="sourceId"/> requires or carries cryptographic signing metadata.
    /// </summary>
    public bool IsSourceSigned(
        string sourceId,
        ModResolvedCatalogItem? catalog = null,
        ModSourceInfo? configuredSource = null)
    {
        var effectiveSource = configuredSource ?? catalog?.Source ?? FindConfiguredSource(sourceId);
        var snapshot = FindSnapshot(sourceId);
        return effectiveSource?.IsSignatureRequired == true ||
            !string.IsNullOrWhiteSpace(effectiveSource?.PublicKey) ||
            !string.IsNullOrWhiteSpace(catalog?.Index.PublicKey) ||
            !string.IsNullOrWhiteSpace(snapshot?.Index?.PublicKey);
    }

    /// <summary>
    /// Resolves a dynamic localization key for <paramref name="sourceId"/>, preferring the repository index title when available.
    /// </summary>
    public IDynamicLocaleKey CreateSourceNameKey(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId)) return DirectLocaleKey.Empty;

        if (_snapshotsBySourceId.TryGetValue(sourceId, out var matching) &&
            matching.Index?.Title is { Count: > 0 } titleMap &&
            ModLocalizedText.ResolveEntry(titleMap) is { } localized &&
            !string.IsNullOrWhiteSpace(localized))
        {
            return new DirectLocaleKey(localized);
        }

        return ModLocalizedText.CreateSourceDisplayNameKey(sourceId);
    }

    /// <summary>
    /// Resolves the newer compatible repository version available for <paramref name="installed"/>,
    /// or <see langword="null"/> when up to date, pinned, locally imported, or blocked by an active revocation.
    /// </summary>
    public string? ResolveAvailableUpdateVersion(ModSummary? installed, ModResolvedCatalogItem? primaryCatalog)
    {
        if (installed is null ||
            installed.PinnedVersion is not null ||
            installed.SourceId is ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId)
        {
            return null;
        }

        var installedVersion = ModHostCompatibility.ParseVersionOrZero(installed.Version);
        ModIndexVersion? candidate = null;

        // Prefer updates from the source that originally installed the mod when that catalog is available.
        if (_snapshotsBySourceId.TryGetValue(installed.SourceId, out var matchingSource) &&
            matchingSource.Index?.Mods.FirstOrDefault(m => string.Equals(m.Id, installed.Id, StringComparison.Ordinal)) is { } matchingEntry)
        {
            candidate = SelectCompatibleVersion(matchingEntry, Host, out _);
        }
        else if (installed.SourceId != ModManager.BuiltInSourceId && primaryCatalog?.CompatibleVersion is { } compatible)
        {
            candidate = compatible;
        }

        if (candidate is null) return null;

        if (string.Equals(installed.SourceId, ModManager.OfficialSourceId, StringComparison.Ordinal) &&
            _officialRevocations?.FindMatching(installed.Id, candidate.Version, candidate.Artifact.Sha256, "disable") is not null)
        {
            return null;
        }

        var candidateVersion = ModHostCompatibility.ParseVersionOrZero(candidate.Version);
        return candidateVersion > installedVersion ? candidate.Version : null;
    }

    /// <summary>
    /// Selects the primary catalog entry representing a mod among <paramref name="availableCatalogs"/>.
    /// </summary>
    public static ModResolvedCatalogItem? SelectPrimaryCatalog(
        ModSummary? installed,
        IReadOnlyList<ModResolvedCatalogItem> availableCatalogs,
        string? selectedPreviewSourceId = null)
    {
        if (availableCatalogs.Count == 0) return null;

        if (installed is not null)
        {
            return availableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, installed.SourceId, StringComparison.Ordinal))
                ?? availableCatalogs.FirstOrDefault(static c => c.CompatibleVersion is not null)
                ?? availableCatalogs[0];
        }

        if (!string.IsNullOrWhiteSpace(selectedPreviewSourceId) &&
            availableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, selectedPreviewSourceId, StringComparison.Ordinal)) is { } previewMatch)
        {
            return previewMatch;
        }

        return availableCatalogs.FirstOrDefault(static c => c.CompatibleVersion is not null) ?? availableCatalogs[0];
    }

    /// <summary>
    /// Evaluates <paramref name="entry"/> from <paramref name="source"/> against <paramref name="host"/>
    /// to build a <see cref="ModResolvedCatalogItem"/>.
    /// </summary>
    public static ModResolvedCatalogItem CreateResolvedCatalogItem(
        ModSourceInfo source,
        ModIndex index,
        ModIndexEntry entry,
        ModHostEnvironment? host,
        int sourceOrder,
        int modOrder,
        Uri? activeIndexUri = null)
    {
        var compatibleVersion = SelectCompatibleVersion(entry, host, out var incompatibilityReason);
        var displayVersion = compatibleVersion ?? entry.Versions.FirstOrDefault();

        IReadOnlyDictionary<string, string>? categoryTitle = null;
        if (!string.IsNullOrWhiteSpace(entry.Metadata.Category) &&
            index.Metadata.Categories.TryGetValue(entry.Metadata.Category, out var categoryDecl))
        {
            categoryTitle = categoryDecl.Title;
        }

        return new ModResolvedCatalogItem(
            source,
            index,
            entry,
            compatibleVersion,
            displayVersion,
            incompatibilityReason,
            categoryTitle,
            sourceOrder,
            modOrder,
            activeIndexUri);
    }

    /// <summary>
    /// Selects a host-compatible <see cref="ModIndexVersion"/> and produces a localized <paramref name="incompatibilityReason"/> when none matches.
    /// </summary>
    public static ModIndexVersion? SelectCompatibleVersion(
        ModIndexEntry entry,
        ModHostEnvironment? host,
        out IDynamicLocaleKey? incompatibilityReason,
        string? exactVersion = null,
        string? preferredChannel = null)
    {
        var selected = ModHostCompatibility.SelectCompatibleVersion(
            entry,
            host,
            out var incompatibilityKind,
            exactVersion,
            preferredChannel);
        incompatibilityReason = incompatibilityKind switch
        {
            ModHostIncompatibilityKind.NoPackagedVersions =>
                new DynamicLocaleKey(LocaleKey.ModPage_Incompatible_NoPackagedVersions),
            ModHostIncompatibilityKind.UnsupportedPlatform when host is not null =>
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_Incompatible_Platform,
                    new DirectLocaleKey(host.RuntimeIdentifier)),
            ModHostIncompatibilityKind.VersionOrFrameworkMismatch when host is not null =>
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_Incompatible_Version,
                    new DirectLocaleKey(host.HostVersion),
                    new DirectLocaleKey(host.ModApiVersion)),
            _ => null
        };
        return selected;
    }

    private static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim();
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            ? parsed.AbsoluteUri.TrimEnd('/')
            : trimmed.TrimEnd('/');
    }
}
