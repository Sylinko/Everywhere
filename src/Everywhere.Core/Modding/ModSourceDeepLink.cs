using System.Diagnostics.CodeAnalysis;
using System.Web;
using Everywhere.Modding.Packaging;
using Everywhere.ProcessIsolation.Activation;

namespace Everywhere.Modding;

/// <summary>
/// Represents a validated <c>sylinko-everywhere://mods/add-source</c> deep link payload
/// requesting user confirmation to subscribe to a remote HTTPS mod repository index.
/// </summary>
public sealed record ModSourceDeepLinkRequest(
    string Url,
    string? CustomId,
    string[]? Mirrors
);

/// <summary>
/// Parses and strictly validates <c>sylinko-everywhere://mods/add-source</c> URLs
/// before pre-filling the custom repository confirmation dialog.
/// </summary>
public static class ModSourceDeepLink
{
    private const string ModsHost = "mods";
    private const string AddSourcePath = "add-source";
    private const int MaxMirrors = 8;

    /// <summary>
    /// Attempts to parse <paramref name="rawUrl"/> into a <see cref="ModSourceDeepLinkRequest"/>.
    /// Rejects non-HTTPS source or mirror URLs, local filesystem paths, embedded credentials,
    /// and invalid or reserved source identifiers.
    /// </summary>
    public static bool TryParse(string? rawUrl, [NotNullWhen(true)] out ModSourceDeepLinkRequest? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > UrlCallbackActivationRequest.MaximumUrlLength)
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, UrlCallbackActivationRequest.UrlScheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, ModsHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.AbsolutePath.Trim('/'), AddSourcePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var rawTargetUrl = query.Get("url")?.Trim();
        if (string.IsNullOrEmpty(rawTargetUrl) || !IsAllowedHttpsUrl(rawTargetUrl))
        {
            return false;
        }

        string? customId = null;
        var rawCustomId = query.Get("id")?.Trim();
        if (!string.IsNullOrEmpty(rawCustomId))
        {
            var normalizedId = rawCustomId.ToLowerInvariant();
            if (ModManager.IsReservedSourceId(normalizedId) || !ModValidationRules.IsValidIdentifier(normalizedId))
            {
                return false;
            }

            customId = normalizedId;
        }

        var mirrors = new List<string>();
        var seenMirrors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!TryAppendMirrors(query.GetValues("mirror"), mirrors, seenMirrors) ||
            !TryAppendMirrors(query.GetValues("mirrors"), mirrors, seenMirrors))
        {
            return false;
        }

        request = new ModSourceDeepLinkRequest(
            rawTargetUrl,
            customId,
            mirrors.Count > 0 ? [.. mirrors] : null);
        return true;
    }

    private static bool TryAppendMirrors(
        string[]? rawValues,
        List<string> mirrors,
        HashSet<string> seenMirrors)
    {
        if (rawValues is null)
        {
            return true;
        }

        foreach (var rawValue in rawValues)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            var tokens = rawValue.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var token in tokens)
            {
                if (!IsAllowedHttpsUrl(token))
                {
                    return false;
                }

                if (seenMirrors.Add(token))
                {
                    if (mirrors.Count >= MaxMirrors)
                    {
                        return false;
                    }

                    mirrors.Add(token);
                }
            }
        }

        return true;
    }

    private static bool IsAllowedHttpsUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        return string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(parsed.Host) &&
               string.IsNullOrEmpty(parsed.UserInfo);
    }
}
