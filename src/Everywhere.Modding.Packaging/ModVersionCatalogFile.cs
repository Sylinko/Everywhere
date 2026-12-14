using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Everywhere.Modding.Packaging;

/// <summary>
/// Reads, writes, and verifies hash-anchored per-mod cold version catalog shards (<see cref="ModVersionCatalog"/>).
/// </summary>
public static class ModVersionCatalogFile
{
    private static readonly PackagingJsonSerializerContext JsonContext = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            RespectNullableAnnotations = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    /// <summary>
    /// Serializes a <see cref="ModVersionCatalog"/> to UTF-8 JSON bytes after validating its contents.
    /// </summary>
    public static byte[] SerializeToUtf8Bytes(ModVersionCatalog catalog)
    {
        ValidateCatalogStructure(catalog, catalogUri: null);
        return JsonSerializer.SerializeToUtf8Bytes(catalog, JsonContext.ModVersionCatalog);
    }

    /// <summary>
    /// Validates and writes a <see cref="ModVersionCatalog"/> atomically to <paramref name="path"/>.
    /// </summary>
    public static void Write(string path, ModVersionCatalog catalog)
    {
        var bytes = SerializeToUtf8Bytes(catalog);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(directory);
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            File.WriteAllBytes(temporaryPath, bytes);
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
    /// Verifies the SHA-256 digest of <paramref name="rawBytes"/>, parses the cold version catalog,
    /// validates every version entry, and enforces artifact signatures when required.
    /// </summary>
    public static ModVersionCatalog Read(
        ReadOnlySpan<byte> rawBytes,
        string expectedModId,
        string expectedSha256,
        string? effectivePublicKey,
        bool isSignatureRequired,
        Uri? catalogUri = null)
    {
        if (!ModIndexFile.IsValidSha256Hex(expectedSha256))
        {
            throw new ModValidationException("VersionCatalogHashMismatch", $"Invalid expected shard SHA-256 '{expectedSha256}'.");
        }

        var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
        if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ModValidationException(
                "VersionCatalogHashMismatch",
                $"Versions catalog for '{expectedModId}' SHA-256 mismatch: expected '{expectedSha256}', got '{actualSha256}'.");
        }

        var catalog = JsonSerializer.Deserialize(rawBytes, JsonContext.ModVersionCatalog);
        if (catalog is null)
        {
            throw new ModValidationException("InvalidVersionCatalog", $"Versions catalog for '{expectedModId}' is empty.");
        }

        if (!string.Equals(catalog.ModId, expectedModId, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "InvalidVersionCatalog",
                $"Versions catalog declares modId '{catalog.ModId}' instead of '{expectedModId}'.");
        }

        ValidateCatalogStructure(catalog, catalogUri);

        foreach (var version in catalog.Versions)
        {
            var artifactSignature = version.Artifact.Signature;
            var shouldVerifySignature = isSignatureRequired || !string.IsNullOrWhiteSpace(artifactSignature);
            if (!shouldVerifySignature) continue;

            if (string.IsNullOrWhiteSpace(effectivePublicKey) ||
                string.IsNullOrWhiteSpace(artifactSignature) ||
                !ModSignature.VerifyArtifact(
                    catalog.ModId,
                    version.Version,
                    version.Artifact.Sha256,
                    version.Artifact.Size,
                    artifactSignature,
                    effectivePublicKey))
            {
                throw new ModValidationException(
                    "InvalidSignature",
                    $"Artifact '{catalog.ModId}@{version.Version}' in versions catalog failed cryptographic signature verification.");
            }
        }

        return catalog;
    }

    private static void ValidateCatalogStructure(ModVersionCatalog catalog, Uri? catalogUri)
    {
        if (catalog.Format != 2 || !ModValidationRules.IsValidIdentifier(catalog.ModId))
        {
            throw new ModValidationException("InvalidVersionCatalog", "Unsupported versions catalog format or invalid modId.");
        }

        if (catalog.Versions.Length == 0)
        {
            throw new ModValidationException("InvalidVersionCatalog", $"Versions catalog for '{catalog.ModId}' cannot be empty.");
        }

        var listedVersions = new HashSet<string>(StringComparer.Ordinal);
        var normalizedVersions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in catalog.Versions)
        {
            var parsedVersion = ModCompatibility.ParseVersion(version.Version);
            if (!listedVersions.Add(version.Version) || !normalizedVersions.Add(parsedVersion.ToNormalizedString()))
            {
                throw new ModValidationException(
                    "InvalidVersionCatalog",
                    $"Duplicate version '{version.Version}' in versions catalog for '{catalog.ModId}'.");
            }

            ModIndexFile.ValidateVersionEntryExternal(catalog.ModId, version, catalogUri);
        }
    }
}
