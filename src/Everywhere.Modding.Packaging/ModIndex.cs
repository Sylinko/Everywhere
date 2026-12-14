namespace Everywhere.Modding.Packaging;

/// <summary>
/// Represents a static v1 or v2 mod repository index published alongside downloadable packages or embedded assets.
/// </summary>
public sealed record ModIndex
{
    /// <summary>
    /// Gets or sets the static repository index format version (<c>1</c> or <c>2</c>).
    /// </summary>
    public int Format { get; set; } = 1;

    /// <summary>
    /// Gets the stable lowercase identifier of this repository source.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets or sets localized display titles keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Title
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets localized repository descriptions keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Description
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the Unix timestamp in seconds when this index snapshot was generated.
    /// </summary>
    public long GeneratedAt { get; init; }

    /// <summary>
    /// Gets the optional ECDSA P-256 public key used to verify this index and its artifact signatures.
    /// </summary>
    public string? PublicKey { get; init; }

    /// <summary>
    /// Gets the optional ECDSA P-256 signature over the canonical index payload.
    /// </summary>
    public string? Signature { get; init; }

    /// <summary>
    /// Gets or sets mirror <c>index.json</c> URLs tried alongside the primary source endpoint.
    /// </summary>
    public string[] Mirrors { get; set; } = [];

    /// <summary>
    /// Gets the optional companion revocation list declaration (<c>format >= 2</c>).
    /// </summary>
    public ModIndexRevocationsReference? Revocations { get; init; }

    /// <summary>
    /// Gets the optional HTTPS abuse-report URL template supporting <c>{modId}</c>, <c>{version}</c>, and <c>{sourceUrl}</c> placeholders.
    /// </summary>
    public string? AbuseReportUrl { get; init; }

    /// <summary>
    /// Gets or sets repository-defined taxonomy declarations for categories, labels, and sort keys.
    /// </summary>
    public ModIndexMetadata Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets listed mods in publisher-preferred display order.
    /// </summary>
    public ModIndexEntry[] Mods { get; set; } = [];
}

/// <summary>
/// Declares opaque repository categories, labels, and sort keys rendered by the discovery UI.
/// </summary>
public sealed record ModIndexMetadata
{
    /// <summary>
    /// Gets or sets declared category IDs mapped to localized display metadata.
    /// </summary>
    public Dictionary<string, ModIndexDeclaration> Categories { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets declared label IDs mapped to localized display metadata.
    /// </summary>
    public Dictionary<string, ModIndexDeclaration> Labels { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets declared sort key IDs mapped to localized titles and default direction.
    /// </summary>
    public Dictionary<string, ModIndexSortKeyDeclaration> SortKeys { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Describes a repository-declared category or label display title.
/// </summary>
public sealed record ModIndexDeclaration
{
    /// <summary>
    /// Gets or sets localized display titles keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Title
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Describes a repository-declared numeric sort key and its default direction.
/// </summary>
public sealed record ModIndexSortKeyDeclaration
{
    /// <summary>
    /// Gets or sets localized display titles keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Title
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the initial sort direction (<c>asc</c> or <c>desc</c>).
    /// </summary>
    public string Order { get; set; } = "desc";
}

/// <summary>
/// Associates a mod entry with categories, labels, keywords, and sort metric values declared by its repository.
/// </summary>
public sealed record ModIndexItemMetadata
{
    /// <summary>
    /// Gets the optional category ID declared in the owning index's metadata.
    /// </summary>
    public string? Category { get; init; }

    /// <summary>
    /// Gets or sets label IDs declared in the owning index's metadata.
    /// </summary>
    public string[] Labels { get; set; } = [];

    /// <summary>
    /// Gets or sets free-form search keywords for client discovery.
    /// </summary>
    public string[] Keywords { get; set; } = [];

    /// <summary>
    /// Gets or sets numeric sort values mapped by declared sort key ID; <see langword="null"/> indicates unavailable metrics.
    /// </summary>
    public Dictionary<string, double?> SortValues { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Represents one logical mod listed inside a static repository index.
/// </summary>
public sealed record ModIndexEntry
{
    /// <summary>
    /// Gets the unique stable mod identifier matching <see cref="ModManifest.Id"/>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets or sets localized display names keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Name
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets localized short descriptions keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Description
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the optional author or publisher display name.
    /// </summary>
    public string? Author { get; init; }

    /// <summary>
    /// Gets the optional inline <c>data:</c> URI (max 32 KiB) or relative/HTTPS icon URL.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// Gets the optional HTTP(S) web URL describing this mod.
    /// </summary>
    public string? Homepage { get; init; }

    /// <summary>
    /// Gets the optional source repository metadata for display purposes.
    /// </summary>
    public ModRepositoryInfo? Repository { get; init; }

    /// <summary>
    /// Gets the optional license summary declared for this mod.
    /// </summary>
    public ModIndexLicense? License { get; init; }

    /// <summary>
    /// Gets or sets repository taxonomy tags and sort metrics for this mod.
    /// </summary>
    public ModIndexItemMetadata Metadata { get; set; } = new();

    /// <summary>
    /// Gets or sets whether built-in or repository-recommended installations enable this mod by default.
    /// </summary>
    public bool IsDefaultEnabled { get; set; }

    /// <summary>
    /// Gets or sets named distribution channels (such as <c>stable</c> or <c>preview</c>) mapped to exact listed versions.
    /// </summary>
    public Dictionary<string, string> Channels { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the optional relative or HTTPS URL to the full per-mod version catalog shard (<c>format >= 2</c>).
    /// </summary>
    public string? VersionsUrl { get; init; }

    /// <summary>
    /// Gets the expected lowercase SHA-256 hex digest of <see cref="VersionsUrl"/>.
    /// </summary>
    public string? VersionsSha256 { get; init; }

    /// <summary>
    /// Gets the optional total number of published versions available across hot and cold storage.
    /// </summary>
    public int? TotalVersionCount { get; init; }

    /// <summary>
    /// Gets the available packaged versions listed directly in this index.
    /// </summary>
    public required ModIndexVersion[] Versions { get; init; }
}

/// <summary>
/// Represents one installable version of a mod inside a static repository index.
/// </summary>
public sealed record ModIndexVersion
{
    /// <summary>
    /// Gets the exact semantic version matching the packaged manifest.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// Gets the publish timestamp in Unix seconds.
    /// </summary>
    public long PublishedAt { get; init; }

    /// <summary>
    /// Gets or sets localized Markdown documentation references relative to the index URL (or absolute HTTPS URLs).
    /// </summary>
    public Dictionary<string, string> Readme
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the optional relative or HTTPS URL for the full license text document.
    /// </summary>
    public string? LicenseUrl { get; init; }

    /// <summary>
    /// Gets or sets optional relative or HTTPS URLs for bundled third-party license notices.
    /// </summary>
    public string[] ThirdPartyLicenseUrls { get; set; } = [];

    /// <summary>
    /// Gets the entry declaration (universal or per-platform) copied directly from <c>mod.json</c>.
    /// </summary>
    public required ModEntry Entry { get; init; }

    /// <summary>
    /// Gets the optional SLSA / GitHub Artifact Attestation provenance verified for this build.
    /// </summary>
    public ModArtifactProvenance? Provenance { get; init; }

    /// <summary>
    /// Gets the downloadable ZIP archive location, integrity digest, and optional signature.
    /// </summary>
    public required ModArtifact Artifact { get; init; }
}

/// <summary>
/// Declares the companion signed revocation list location and minimum monotonic timestamp anchored by an index.
/// </summary>
public sealed record ModIndexRevocationsReference
{
    /// <summary>
    /// Gets the relative or HTTPS URL to <c>revocations.json</c>.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// Gets the minimum accepted <see cref="ModRevocationList.GeneratedAt"/> timestamp in Unix seconds.
    /// </summary>
    public long MinGeneratedAt { get; set; }
}

/// <summary>
/// Describes cryptographic build provenance verified from GitHub Artifact Attestations.
/// </summary>
public sealed record ModArtifactProvenance
{
    /// <summary>
    /// Gets the provenance attestation schema identifier (e.g. <c>github-attestation-slsa-v1</c>).
    /// </summary>
    public required string Type { get; init; }

    /// <summary>
    /// Gets the source GitHub repository slug (<c>owner/repo</c>).
    /// </summary>
    public required string Repository { get; init; }

    /// <summary>
    /// Gets the lowercase 40-character hexadecimal Git commit SHA that produced this artifact.
    /// </summary>
    public required string Commit { get; init; }

    /// <summary>
    /// Gets the repository-relative workflow path that signed the attestation.
    /// </summary>
    public required string Workflow { get; init; }

    /// <summary>
    /// Gets the Unix timestamp in seconds when provenance verification succeeded.
    /// </summary>
    public long VerifiedAt { get; set; }
}

/// <summary>
/// Represents a hash-anchored per-mod cold version catalog shard containing full version history.
/// </summary>
public sealed record ModVersionCatalog
{
    /// <summary>
    /// Gets or sets the catalog shard format version (currently <c>2</c>).
    /// </summary>
    public int Format { get; set; } = 2;

    /// <summary>
    /// Gets the logical mod identifier owning this shard.
    /// </summary>
    public required string ModId { get; init; }

    /// <summary>
    /// Gets the full ordered list of installable versions for <see cref="ModId"/>.
    /// </summary>
    public required ModIndexVersion[] Versions { get; init; }
}

/// <summary>
/// Represents a standalone signed revocation list (kill-switch) published alongside a mod repository index.
/// </summary>
public sealed record ModRevocationList
{
    /// <summary>
    /// Gets or sets the revocation document format version (currently <c>1</c>).
    /// </summary>
    public int Format { get; set; } = 1;

    /// <summary>
    /// Gets the repository identifier matching the owning <see cref="ModIndex.Id"/>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the Unix timestamp in seconds when this revocation snapshot was generated.
    /// </summary>
    public long GeneratedAt { get; init; }

    /// <summary>
    /// Gets the optional ECDSA P-256 public key used to verify this revocation list.
    /// </summary>
    public string? PublicKey { get; init; }

    /// <summary>
    /// Gets the optional ECDSA P-256 signature over the canonical revocation payload.
    /// </summary>
    public string? Signature { get; init; }

    /// <summary>
    /// Gets or sets the active revocation entries.
    /// </summary>
    public ModRevocationEntry[] Revocations { get; set; } = [];

    /// <summary>
    /// Returns the first revocation entry matching <paramref name="modId"/>, <paramref name="version"/>,
    /// and/or <paramref name="sha256"/>, optionally filtered by <paramref name="requiredAction"/>.
    /// </summary>
    public ModRevocationEntry? FindMatching(
        string modId,
        string? version,
        string? sha256 = null,
        string? requiredAction = null)
    {
        var normalizedVersion = version is { Length: > 0 } && Everywhere.Common.SemanticVersion.TryParse(version, out var parsed)
            ? parsed.ToNormalizedString()
            : version;

        foreach (var entry in Revocations)
        {
            if (requiredAction is not null && !string.Equals(entry.Action, requiredAction, StringComparison.Ordinal))
            {
                continue;
            }

            if (entry.ModId is not null && !string.Equals(entry.ModId, modId, StringComparison.Ordinal))
            {
                continue;
            }

            var hashTargets = entry.Sha256 is { Length: > 0 } hashes ? hashes : null;
            var versionTargets = entry.Versions is { Length: > 0 } versions ? versions : null;

            if (hashTargets is not null)
            {
                if (string.IsNullOrWhiteSpace(sha256) || !ContainsOrdinalIgnoreCase(hashTargets, sha256))
                {
                    continue;
                }

                if (versionTargets is not null &&
                    (string.IsNullOrWhiteSpace(normalizedVersion) || !ContainsNormalizedVersion(versionTargets, normalizedVersion)))
                {
                    continue;
                }

                return entry;
            }

            if (versionTargets is not null)
            {
                if (!string.IsNullOrWhiteSpace(normalizedVersion) && ContainsNormalizedVersion(versionTargets, normalizedVersion))
                {
                    return entry;
                }

                continue;
            }

            return entry;
        }

        return null;
    }

    private static bool ContainsOrdinalIgnoreCase(string[] items, string target)
    {
        foreach (var item in items)
        {
            if (string.Equals(item, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsNormalizedVersion(string[] rawVersions, string normalizedTarget)
    {
        foreach (var raw in rawVersions)
        {
            var candidate = Everywhere.Common.SemanticVersion.TryParse(raw, out var parsed)
                ? parsed.ToNormalizedString()
                : raw;
            if (string.Equals(candidate, normalizedTarget, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Describes one revoked mod, version set, or package SHA-256 digest.
/// </summary>
public sealed record ModRevocationEntry
{
    /// <summary>
    /// Gets the unique stable advisory or revocation identifier (e.g. <c>REV-2026-001</c>).
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the optional target mod identifier. When omitted, <see cref="Sha256"/> must be specified.
    /// </summary>
    public string? ModId { get; init; }

    /// <summary>
    /// Gets the optional targeted semantic versions; when omitted alongside <see cref="ModId"/>, all versions are targeted.
    /// </summary>
    public string[]? Versions { get; init; }

    /// <summary>
    /// Gets the optional targeted lowercase SHA-256 archive digests.
    /// </summary>
    public string[]? Sha256 { get; init; }

    /// <summary>
    /// Gets the severity classification (<c>critical</c>, <c>high</c>, or <c>moderate</c>).
    /// </summary>
    public required string Severity { get; init; }

    /// <summary>
    /// Gets the enforcement action (<c>disable</c> or <c>warn</c>).
    /// </summary>
    public required string Action { get; init; }

    /// <summary>
    /// Gets the Unix timestamp in seconds when the revocation took effect.
    /// </summary>
    public long RevokedAt { get; set; }

    /// <summary>
    /// Gets or sets localized user-facing reasons keyed by BCP-47 language tag.
    /// </summary>
    public Dictionary<string, string> Reason
    {
        get;
        set => field = ModValidationRules.NormalizeTranslations(value);
    } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the optional HTTPS advisory URL providing further details.
    /// </summary>
    public string? AdvisoryUrl { get; init; }
}

/// <summary>
/// Describes a downloadable mod package ZIP archive and its cryptographic verification metadata.
/// </summary>
public sealed record ModArtifact
{
    /// <summary>
    /// Gets the archive URL, typically relative to the containing <c>index.json</c>.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// Gets the exact archive byte length used for download bounds and verification.
    /// </summary>
    public required long Size { get; init; }

    /// <summary>
    /// Gets the expected lowercase hexadecimal SHA-256 digest of the ZIP archive.
    /// </summary>
    public required string Sha256 { get; init; }

    /// <summary>
    /// Gets the optional ECDSA P-256 signature binding mod ID, version, digest, and byte length.
    /// </summary>
    public string? Signature { get; init; }
}
