using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Everywhere.Modding.Packaging;

/// <summary>
/// Reads, writes, signs, and validates standalone signed revocation lists (<see cref="ModRevocationList"/>).
/// </summary>
public static partial class ModRevocationListFile
{
    /// <summary>
    /// Gets the canonical filename of a companion revocation list document.
    /// </summary>
    public const string FileName = "revocations.json";

    /// <summary>
    /// Gets the domain-separation header prepended to canonical payloads before signing.
    /// </summary>
    public const string SigningDomain = "everywhere-mod-revocations-v1\n";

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
    /// Signs <paramref name="list"/> using ECDSA P-256 over the canonical revocation payload.
    /// </summary>
    public static ModRevocationList Sign(ModRevocationList list, ReadOnlySpan<char> privateKeyPem)
    {
        var publicKey = ModSignature.GetPublicKey(privateKeyPem);
        var unsigned = list with { PublicKey = publicKey, Signature = null };
        ValidateStructure(unsigned, expectedId: null);

        var unsignedBytes = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonContext.ModRevocationList);
        var signature = ModSignature.SignRawJson(SigningDomain, unsignedBytes, privateKeyPem);
        return unsigned with { Signature = signature };
    }

    /// <summary>
    /// Validates and writes a <see cref="ModRevocationList"/> atomically to <paramref name="path"/>.
    /// </summary>
    public static void Write(string path, ModRevocationList list)
    {
        ValidateStructure(list, expectedId: null);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(list, JsonContext.ModRevocationList);
        if (!string.IsNullOrWhiteSpace(list.PublicKey))
        {
            if (!ModSignature.VerifyRawJson(SigningDomain, bytes, list.Signature, list.PublicKey))
            {
                throw new ModValidationException("InvalidSignature", $"Revocation list '{list.Id}' failed signature verification.");
            }
        }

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
    /// Parses, validates, and verifies a <see cref="ModRevocationList"/> from raw UTF-8 JSON bytes.
    /// </summary>
    public static ModRevocationList Read(
        ReadOnlySpan<byte> rawBytes,
        string? expectedId = null,
        string? trustedPublicKey = null,
        bool isSignatureRequired = false)
    {
        var list = JsonSerializer.Deserialize(rawBytes, JsonContext.ModRevocationList);
        if (list is null)
        {
            throw new ModValidationException("InvalidRevocations", "The revocation list document is empty.");
        }

        ValidateStructure(list, expectedId);

        if (trustedPublicKey is not null)
        {
            ModSignature.ValidatePublicKey(trustedPublicKey);
            if (!string.Equals(list.PublicKey, trustedPublicKey, StringComparison.Ordinal))
            {
                throw new ModValidationException(
                    "PublicKeyMismatch",
                    $"Revocation list '{list.Id}' public key does not match the pinned key.");
            }
        }

        var effectiveKey = trustedPublicKey ?? list.PublicKey;
        var shouldVerify = isSignatureRequired || !string.IsNullOrWhiteSpace(list.PublicKey) || !string.IsNullOrWhiteSpace(list.Signature);
        if (shouldVerify)
        {
            if (string.IsNullOrWhiteSpace(effectiveKey) ||
                string.IsNullOrWhiteSpace(list.Signature) ||
                !ModSignature.VerifyRawJson(SigningDomain, rawBytes, list.Signature, effectiveKey))
            {
                throw new ModValidationException(
                    "InvalidSignature",
                    $"Revocation list '{list.Id}' failed cryptographic signature verification.");
            }
        }

        return list;
    }

    private static void ValidateStructure(ModRevocationList list, string? expectedId)
    {
        if (list.Format != 1 || !ModValidationRules.IsValidIdentifier(list.Id))
        {
            throw new ModValidationException("InvalidRevocations", "Unsupported revocation list format or invalid repository ID.");
        }

        if (expectedId is not null && !string.Equals(list.Id, expectedId, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "InvalidRevocations",
                $"Revocation list ID '{list.Id}' does not match expected repository ID '{expectedId}'.");
        }

        if (list.GeneratedAt < 0)
        {
            throw new ModValidationException("InvalidRevocations", "Revocation list generatedAt timestamp cannot be negative.");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in list.Revocations)
        {
            if (!RevocationIdPattern().IsMatch(entry.Id) || !seenIds.Add(entry.Id))
            {
                throw new ModValidationException("InvalidRevocations", $"Invalid or duplicate revocation ID '{entry.Id}'.");
            }

            if (entry.ModId is not null && !ModValidationRules.IsValidIdentifier(entry.ModId))
            {
                throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' has invalid modId '{entry.ModId}'.");
            }

            if (entry.Versions is { } versions)
            {
                foreach (var version in versions)
                {
                    ModCompatibility.ParseVersion(version);
                }
            }

            if (entry.Sha256 is { } hashes)
            {
                foreach (var digest in hashes)
                {
                    if (!ModIndexFile.IsValidSha256Hex(digest))
                    {
                        throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' contains invalid SHA-256 '{digest}'.");
                    }
                }
            }

            var hasModTarget = entry.ModId is not null;
            var hasHashTarget = entry.Sha256 is { Length: > 0 };
            if (!hasModTarget && !hasHashTarget)
            {
                throw new ModValidationException(
                    "InvalidRevocations",
                    $"Revocation '{entry.Id}' must specify either modId or at least one sha256 digest.");
            }

            if (entry.Severity is not ("critical" or "high" or "moderate"))
            {
                throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' has invalid severity '{entry.Severity}'.");
            }

            if (entry.Action is not ("disable" or "warn"))
            {
                throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' has invalid action '{entry.Action}'.");
            }

            if (entry.RevokedAt < 0)
            {
                throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' revokedAt cannot be negative.");
            }

            if (entry.Reason.Count == 0)
            {
                throw new ModValidationException("InvalidRevocations", $"Revocation '{entry.Id}' must provide at least one localized reason.");
            }

            ModValidationRules.ValidateTranslations(entry.Reason);

            if (entry.AdvisoryUrl is not null)
            {
                var uri = ModValidationRules.ValidateHttpUri(entry.AdvisoryUrl);
                if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModValidationException(
                        "InvalidRevocations",
                        $"Revocation '{entry.Id}' advisoryUrl must use HTTPS.");
                }
            }
        }
    }

    [GeneratedRegex("^[A-Za-z0-9._-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RevocationIdPattern();
}
