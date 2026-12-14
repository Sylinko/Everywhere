using System.Diagnostics.CodeAnalysis;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Everywhere.Modding.Packaging;

/// <summary>
/// Reads, writes, resolves, and validates static format-1 and format-2 mod repository indexes.
/// </summary>
public static partial class ModIndexFile
{
    /// <summary>
    /// Gets the canonical filename of a repository index document.
    /// </summary>
    public const string FileName = "index.json";

    /// <summary>
    /// Gets the maximum decoded payload size in bytes allowed for legacy format-1 inline <c>data:</c> icons.
    /// </summary>
    public const int MaxInlineIconBytes = 32 * 1024;

    /// <summary>
    /// Gets the maximum file size in bytes allowed for external referenced icons in format-2 indexes.
    /// </summary>
    public const int MaxExternalIconBytes = 256 * 1024;

    internal const string SigningDomainV1 = "everywhere-mod-index-v1\n";
    internal const string SigningDomainV2 = "everywhere-mod-index-v2\n";

    private static readonly Uri ProbeBaseUri = new("https://index.invalid/a/b/c/index.json", UriKind.Absolute);

    private static readonly PackagingJsonSerializerContext JsonContext = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            RespectNullableAnnotations = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    private static readonly PackagingJsonSerializerContext CanonicalJsonContext = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            RespectNullableAnnotations = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

    /// <summary>
    /// Reads and validates an index file from disk.
    /// </summary>
    public static ModIndex Read(string path, Uri? indexUri = null)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, indexUri);
    }

    /// <summary>
    /// Reads and validates an index document synchronously from a stream.
    /// </summary>
    public static ModIndex Read(Stream stream, Uri? indexUri = null)
    {
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return Read(memory.GetBuffer().AsSpan(0, (int)memory.Length), indexUri);
    }

    /// <summary>
    /// Reads and validates an index document synchronously from raw UTF-8 JSON bytes.
    /// </summary>
    public static ModIndex Read(ReadOnlySpan<byte> rawJsonUtf8, Uri? indexUri = null)
    {
        var index = JsonSerializer.Deserialize(rawJsonUtf8, JsonContext.ModIndex);
        if (index is null)
        {
            throw new ModValidationException("MissingIndex", "The repository index document is empty.");
        }

        ValidateCore(index, indexUri, rawJsonUtf8);
        return index;
    }

    /// <summary>
    /// Reads and validates an index document asynchronously from a stream.
    /// </summary>
    public static async ValueTask<ModIndex> ReadAsync(Stream stream, Uri? indexUri = null, CancellationToken cancellationToken = default)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return Read(memory.GetBuffer().AsSpan(0, (int)memory.Length), indexUri);
    }

    /// <summary>
    /// Validates and writes an index document to a file path atomically via a temporary sibling file.
    /// </summary>
    public static void Write(string path, ModIndex index)
    {
        Validate(index);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, index, JsonContext.ModIndex);
            }

            File.Move(temporaryPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>
    /// Validates and writes an index document to a stream.
    /// </summary>
    public static void Write(Stream stream, ModIndex index)
    {
        Validate(index);
        JsonSerializer.Serialize(stream, index, JsonContext.ModIndex);
    }

    /// <summary>
    /// Validates schema version, metadata declarations, asset references, entry rules, and signatures.
    /// </summary>
    public static void Validate(ModIndex index, Uri? indexUri = null) =>
        ValidateCore(index, indexUri, rawJsonBytes: []);

    private static void ValidateCore(ModIndex index, Uri? indexUri, ReadOnlySpan<byte> rawJsonBytes)
    {
        if (indexUri is not null)
        {
            ValidateBaseIndexUri(indexUri);
        }

        if (index.Format is not (1 or 2) || !ModValidationRules.IsValidIdentifier(index.Id))
        {
            throw new ModValidationException("InvalidIndex", "Unsupported format version or invalid repository index ID.");
        }

        if (index.Title.Count == 0)
        {
            throw new ModValidationException("InvalidIndex", "Repository index must define at least one localized title.");
        }

        ModValidationRules.ValidateTranslations(index.Title);
        ModValidationRules.ValidateTranslations(index.Description);

        if (index.GeneratedAt < 0)
        {
            throw new ModValidationException("InvalidIndex", "Generated timestamp cannot be negative.");
        }

        if (index.Revocations is { } revocationsRef)
        {
            ValidateAssetReference(revocationsRef.Url, indexUri);
            if (revocationsRef.MinGeneratedAt < 0)
            {
                throw new ModValidationException("InvalidIndex", "Revocations minGeneratedAt timestamp cannot be negative.");
            }
        }

        if (index.AbuseReportUrl is { } abuseReportUrl)
        {
            ValidateAbuseReportUrl(abuseReportUrl);
        }

        ValidateMirrors(index.Mirrors);
        ValidateMetadata(index.Metadata);

        var modIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in index.Mods)
        {
            if (!modIds.Add(entry.Id))
            {
                throw new ModValidationException("DuplicateMod", $"Duplicate mod ID '{entry.Id}' in index '{index.Id}'.");
            }

            ValidateModEntry(entry, index.Format, index.Metadata, indexUri);
        }

        ValidateSignatures(index, rawJsonBytes);
    }

    /// <summary>
    /// Resolves a relative or absolute asset reference against the base URL from which the index was fetched.
    /// </summary>
    public static Uri ResolveAssetUri(Uri indexUri, string assetReference)
    {
        ValidateBaseIndexUri(indexUri);

        if (string.IsNullOrWhiteSpace(assetReference) ||
            assetReference.StartsWith("//", StringComparison.Ordinal) ||
            assetReference.Contains('\\'))
        {
            throw new ModValidationException("InvalidUrl", $"Invalid asset reference '{assetReference}'.");
        }

        if (!Uri.TryCreate(assetReference, UriKind.Absolute, out var resolved) &&
            !Uri.TryCreate(indexUri, assetReference, out resolved))
        {
            throw new ModValidationException("InvalidUrl", $"Cannot resolve asset reference '{assetReference}' against '{indexUri}'.");
        }

        if (!string.IsNullOrEmpty(resolved.UserInfo))
        {
            throw new ModValidationException("InvalidUrl", $"Credentials are disallowed in asset URL '{assetReference}'.");
        }

        var isAllowed = indexUri.Scheme.ToLowerInvariant() switch
        {
            "http" or "https" => IsHttpScheme(resolved),
            "file" => IsHttpScheme(resolved) ||
                (string.Equals(resolved.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(resolved.Host, indexUri.Host, StringComparison.OrdinalIgnoreCase)),
            _ => false
        };

        if (!isAllowed)
        {
            throw new ModValidationException(
                "InvalidUrl",
                $"Asset reference '{assetReference}' resolves to disallowed scheme '{resolved.Scheme}' for '{indexUri.Scheme}' index.");
        }

        return resolved;
    }

    /// <summary>
    /// Checks whether a string is a 64-character lowercase hexadecimal SHA-256 digest.
    /// </summary>
    public static bool IsValidSha256Hex(string value) => !string.IsNullOrEmpty(value) && Sha256HexPattern().IsMatch(value);

    /// <summary>
    /// Resolves the allowed icon MIME type from an icon file path or asset URI reference.
    /// </summary>
    public static bool TryGetIconMimeType(string iconReference, [NotNullWhen(true)] out string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(iconReference))
        {
            mimeType = null;
            return false;
        }

        var pathPart = iconReference.Split('?', '#')[0];
        mimeType = Path.GetExtension(pathPart).ToLowerInvariant() switch
        {
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => null
        };
        return mimeType is not null;
    }

    /// <summary>
    /// Builds deterministic UTF-8 canonical bytes signed by <see cref="ModSignature.SignIndex"/> and verified by <see cref="ModSignature.VerifyIndex"/>.
    /// </summary>
    internal static byte[] CreateSigningPayload(ModIndex index)
    {
        var unsigned = index with { Signature = null };
        var node = JsonSerializer.SerializeToNode(unsigned, CanonicalJsonContext.ModIndex)
            ?? throw new InvalidOperationException("Failed to serialize canonical index payload.");
        var isV2 = index.Format >= 2;
        return ModSignature.SerializeCanonicalPayload(
            isV2 ? SigningDomainV2 : SigningDomainV1,
            node,
            useRelaxedEscaping: isV2);
    }

    private static void ValidateMirrors(string[] mirrors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var mirror in mirrors)
        {
            var uri = ModValidationRules.ValidateHttpUri(mirror);
            if (!seen.Add(uri.AbsoluteUri))
            {
                throw new ModValidationException("InvalidIndex", $"Duplicate mirror URL '{mirror}'.");
            }
        }
    }

    private static void ValidateMetadata(ModIndexMetadata metadata)
    {
        foreach (var (id, declaration) in metadata.Categories)
        {
            if (string.IsNullOrWhiteSpace(id) || declaration.Title.Count == 0)
            {
                throw new ModValidationException("InvalidIndexMetadata", $"Invalid category declaration '{id}'.");
            }

            ModValidationRules.ValidateTranslations(declaration.Title);
        }

        foreach (var (id, declaration) in metadata.Labels)
        {
            if (string.IsNullOrWhiteSpace(id) || declaration.Title.Count == 0)
            {
                throw new ModValidationException("InvalidIndexMetadata", $"Invalid label declaration '{id}'.");
            }

            ModValidationRules.ValidateTranslations(declaration.Title);
        }

        foreach (var (id, declaration) in metadata.SortKeys)
        {
            if (string.IsNullOrWhiteSpace(id) ||
                declaration.Title.Count == 0 ||
                declaration.Order is not ("asc" or "desc"))
            {
                throw new ModValidationException("InvalidIndexMetadata", $"Invalid sort key declaration '{id}'.");
            }

            ModValidationRules.ValidateTranslations(declaration.Title);
        }
    }

    private static void ValidateModEntry(ModIndexEntry entry, int indexFormat, ModIndexMetadata indexMetadata, Uri? indexUri)
    {
        if (!ModValidationRules.IsValidIdentifier(entry.Id))
        {
            throw new ModValidationException("InvalidMod", $"Invalid mod ID '{entry.Id}'.");
        }

        ModValidationRules.ValidateTranslations(entry.Name);
        ModValidationRules.ValidateTranslations(entry.Description);
        ModValidationRules.ValidateAuthor(entry.Author);

        if (entry.Icon is not null)
        {
            ValidateIconReference(entry.Icon, indexFormat, indexUri);
        }

        if (entry.Homepage is not null)
        {
            ModValidationRules.ValidateHttpUri(entry.Homepage);
        }

        ModValidationRules.ValidateRepository(entry.Repository);

        if (entry.License is not null)
        {
            ModValidationRules.ValidateSpdx(entry.License.Spdx);
        }

        ValidateItemMetadata(entry.Id, entry.Metadata, indexMetadata);

        if ((entry.VersionsUrl is null) != (entry.VersionsSha256 is null))
        {
            throw new ModValidationException(
                "InvalidModVersion",
                $"Mod '{entry.Id}' must declare both versionsUrl and versionsSha256 together.");
        }

        if (entry is { VersionsUrl: { } versionsUrl, VersionsSha256: { } versionsSha256 })
        {
            ValidateAssetReference(versionsUrl, indexUri);
            if (!IsValidSha256Hex(versionsSha256))
            {
                throw new ModValidationException(
                    "InvalidModVersion",
                    $"Versions shard SHA-256 digest for '{entry.Id}' must be 64 lowercase hex characters.");
            }
        }

        if (entry.TotalVersionCount is { } totalCount && totalCount < entry.Versions.Length)
        {
            throw new ModValidationException(
                "InvalidModVersion",
                $"Mod '{entry.Id}' totalVersionCount ({totalCount}) cannot be less than inline versions count ({entry.Versions.Length}).");
        }

        if (entry.Versions.Length == 0 && entry.VersionsUrl is null)
        {
            throw new ModValidationException("InvalidModVersion", $"Mod '{entry.Id}' must declare at least one version.");
        }

        var listedVersions = new HashSet<string>(StringComparer.Ordinal);
        var normalizedVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in entry.Versions)
        {
            var parsedVersion = ModCompatibility.ParseVersion(version.Version);
            if (!listedVersions.Add(version.Version) || !normalizedVersions.Add(parsedVersion.ToNormalizedString()))
            {
                throw new ModValidationException("InvalidModVersion", $"Duplicate version '{version.Version}' in mod '{entry.Id}'.");
            }

            ValidateVersionEntry(entry.Id, version, indexUri);
        }

        foreach (var (channel, targetVersion) in entry.Channels)
        {
            if (string.IsNullOrWhiteSpace(channel))
            {
                throw new ModValidationException("InvalidChannel", $"Channel name in mod '{entry.Id}' cannot be blank.");
            }

            if (!listedVersions.Contains(targetVersion))
            {
                throw new ModValidationException(
                    "InvalidChannel",
                    $"Channel '{channel}' in mod '{entry.Id}' targets unlisted version '{targetVersion}'.");
            }
        }
    }

    internal static void ValidateVersionEntryExternal(string modId, ModIndexVersion version, Uri? indexUri) =>
        ValidateVersionEntry(modId, version, indexUri);

    private static void ValidateItemMetadata(string modId, ModIndexItemMetadata metadata, ModIndexMetadata indexMetadata)
    {
        if (metadata.Category is not null && !indexMetadata.Categories.ContainsKey(metadata.Category))
        {
            throw new ModValidationException(
                "UndeclaredIndexMetadata",
                $"Mod '{modId}' references undeclared category '{metadata.Category}'.");
        }

        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in metadata.Labels)
        {
            if (!indexMetadata.Labels.ContainsKey(label))
            {
                throw new ModValidationException("UndeclaredIndexMetadata", $"Mod '{modId}' references undeclared label '{label}'.");
            }

            if (!labels.Add(label))
            {
                throw new ModValidationException("InvalidIndexMetadata", $"Mod '{modId}' repeats label '{label}'.");
            }
        }

        foreach (var (sortKey, value) in metadata.SortValues)
        {
            if (!indexMetadata.SortKeys.ContainsKey(sortKey))
            {
                throw new ModValidationException("UndeclaredIndexMetadata", $"Mod '{modId}' references undeclared sort key '{sortKey}'.");
            }

            if (value is { } numeric && !double.IsFinite(numeric))
            {
                throw new ModValidationException(
                    "InvalidIndexMetadata",
                    $"Sort value '{sortKey}' for mod '{modId}' must be finite.");
            }
        }
    }

    private static void ValidateVersionEntry(string modId, ModIndexVersion version, Uri? indexUri)
    {
        if (version.PublishedAt < 0)
        {
            throw new ModValidationException("InvalidModVersion", $"Publish timestamp for '{modId}@{version.Version}' cannot be negative.");
        }

        ModValidationRules.ValidateTranslations(version.Readme);

        foreach (var readmeUrl in version.Readme.Values)
        {
            ValidateAssetReference(readmeUrl, indexUri);
        }

        if (version.LicenseUrl is not null)
        {
            ValidateAssetReference(version.LicenseUrl, indexUri);
        }

        foreach (var thirdPartyUrl in version.ThirdPartyLicenseUrls)
        {
            ValidateAssetReference(thirdPartyUrl, indexUri);
        }

        ModManifestFile.ValidateEntryDeclaration(version.Entry, modId);

        ValidateAssetReference(version.Artifact.Url, indexUri);
        if (version.Artifact.Size <= 0)
        {
            throw new ModValidationException("InvalidArtifact", $"Artifact size for '{modId}@{version.Version}' must be positive.");
        }

        if (!IsValidSha256Hex(version.Artifact.Sha256))
        {
            throw new ModValidationException(
                "InvalidArtifact",
                $"Artifact SHA-256 digest for '{modId}@{version.Version}' must be 64 lowercase hex characters.");
        }

        if (version.Provenance is { } provenance)
        {
            ValidateProvenance(modId, version.Version, provenance);
        }
    }

    private static void ValidateProvenance(string modId, string version, ModArtifactProvenance provenance)
    {
        if (!string.Equals(provenance.Type, "github-attestation-slsa-v1", StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "InvalidProvenance",
                $"Unsupported provenance type '{provenance.Type}' for '{modId}@{version}'.");
        }

        if (!RepositorySlugPattern().IsMatch(provenance.Repository))
        {
            throw new ModValidationException(
                "InvalidProvenance",
                $"Invalid provenance repository slug '{provenance.Repository}' for '{modId}@{version}'.");
        }

        if (!GitCommitShaPattern().IsMatch(provenance.Commit))
        {
            throw new ModValidationException(
                "InvalidProvenance",
                $"Provenance commit for '{modId}@{version}' must be a 40-character lowercase hex SHA.");
        }

        if (string.IsNullOrWhiteSpace(provenance.Workflow))
        {
            throw new ModValidationException(
                "InvalidProvenance",
                $"Provenance workflow for '{modId}@{version}' cannot be empty.");
        }

        if (provenance.VerifiedAt < 0)
        {
            throw new ModValidationException(
                "InvalidProvenance",
                $"Provenance verifiedAt timestamp for '{modId}@{version}' cannot be negative.");
        }
    }

    private static void ValidateAbuseReportUrl(string template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            throw new ModValidationException("InvalidUrl", "Abuse report URL template cannot be empty.");
        }

        var probe = template
            .Replace("{modId}", "sample.mod", StringComparison.Ordinal)
            .Replace("{version}", "1.0.0", StringComparison.Ordinal)
            .Replace("{sourceUrl}", "https%3A%2F%2Fexample.com", StringComparison.Ordinal);

        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ModValidationException("InvalidUrl", $"Abuse report URL must be an HTTPS URL without credentials: '{template}'.");
        }
    }

    private static void ValidateSignatures(ModIndex index, ReadOnlySpan<byte> rawJsonBytes)
    {
        if (index.PublicKey is null)
        {
            if (index.Signature is not null)
            {
                throw new ModValidationException("InvalidSignature", "Index signature requires a declared publicKey.");
            }

            foreach (var entry in index.Mods)
            {
                foreach (var version in entry.Versions)
                {
                    if (version.Artifact.Signature is not null)
                    {
                        throw new ModValidationException(
                            "InvalidSignature",
                            $"Artifact signature for '{entry.Id}@{version.Version}' requires an index publicKey.");
                    }
                }
            }

            return;
        }

        ModSignature.ValidatePublicKey(index.PublicKey);

        var isIndexSignatureValid = index.Format >= 2 && !rawJsonBytes.IsEmpty
            ? ModSignature.VerifyRawJson(SigningDomainV2, rawJsonBytes, index.Signature, index.PublicKey)
            : !string.IsNullOrWhiteSpace(index.Signature) && ModSignature.VerifyIndex(index, index.PublicKey);

        if (!isIndexSignatureValid)
        {
            throw new ModValidationException("InvalidSignature", $"Index '{index.Id}' failed signature verification.");
        }

        foreach (var entry in index.Mods)
        {
            foreach (var version in entry.Versions)
            {
                var artifactSignature = version.Artifact.Signature;
                if (string.IsNullOrWhiteSpace(artifactSignature) ||
                    !ModSignature.VerifyArtifact(
                        entry.Id,
                        version.Version,
                        version.Artifact.Sha256,
                        version.Artifact.Size,
                        artifactSignature,
                        index.PublicKey))
                {
                    throw new ModValidationException(
                        "InvalidSignature",
                        $"Artifact '{entry.Id}@{version.Version}' failed signature verification.");
                }
            }
        }
    }

    private static void ValidateIconReference(string icon, int indexFormat, Uri? indexUri)
    {
        var dataMatch = InlineDataIconPattern().Match(icon);
        if (dataMatch.Success)
        {
            if (indexFormat >= 2)
            {
                throw new ModValidationException(
                    "InvalidIcon",
                    "Inline data: icons are disallowed in format-2 repository indexes; use a relative or HTTPS asset URL.");
            }

            var payload = dataMatch.Groups[1].Value;
            var decodedBuffer = new byte[(payload.Length * 3 + 3) / 4];
            if (!Convert.TryFromBase64String(payload, decodedBuffer, out var decodedLength) || decodedLength > MaxInlineIconBytes)
            {
                throw new ModValidationException("InvalidIcon", $"Inline data icon exceeds {MaxInlineIconBytes} bytes or has invalid base64.");
            }

            return;
        }

        if (icon.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            throw new ModValidationException(
                "InvalidIcon",
                indexFormat >= 2
                    ? "Inline data: icons are disallowed in format-2 repository indexes."
                    : "Unsupported inline data icon MIME type or encoding.");
        }

        ValidateAssetReference(icon, indexUri);
    }

    private static void ValidateAssetReference(string assetReference, Uri? indexUri)
    {
        ResolveAssetUri(indexUri ?? ProbeBaseUri, assetReference);
    }

    private static void ValidateBaseIndexUri(Uri indexUri)
    {
        if (!indexUri.IsAbsoluteUri)
        {
            throw new ModValidationException("InvalidUrl", "Index URI must be absolute.");
        }

        var isAllowedScheme =
            IsHttpScheme(indexUri) ||
            string.Equals(indexUri.Scheme, Uri.UriSchemeFile, StringComparison.OrdinalIgnoreCase);

        if (!isAllowedScheme || !string.IsNullOrEmpty(indexUri.UserInfo))
        {
            throw new ModValidationException("InvalidUrl", $"Unsupported index URI '{indexUri}'.");
        }
    }

    private static bool IsHttpScheme(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^data:(?:image/svg\\+xml|image/png|image/jpeg|image/webp);base64,([A-Za-z0-9+/]*={0,2})$", RegexOptions.CultureInvariant)]
    private static partial Regex InlineDataIconPattern();

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256HexPattern();

    [GeneratedRegex("^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RepositorySlugPattern();

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex GitCommitShaPattern();
}
