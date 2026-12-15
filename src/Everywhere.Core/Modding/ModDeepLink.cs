using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Web;
using Everywhere.Common;
using Everywhere.Messages;
using Everywhere.Modding.Packaging;
using Everywhere.Navigation;
using Everywhere.ProcessIsolation.Activation;

namespace Everywhere.Modding;

/// <summary>
/// Base type for validated <c>sylinko-everywhere://mods/...</c> deep-link requests.
/// </summary>
public abstract record ModDeepLinkRequest
{
    /// <summary>
    /// Converts this deep-link request into the canonical internal <see cref="INavigationService"/> route string.
    /// </summary>
    public abstract string ToNavigationRoute();

    /// <summary>
    /// Formats query string pairs from a sequence of non-null key/value items.
    /// </summary>
    protected static string BuildQuerySuffix(IEnumerable<(string Key, string Value)> parameters)
    {
        var pairs = parameters.AsValueEnumerable().Select(static p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}").ToArray();
        return pairs.Length > 0 ? "?" + string.Join("&", pairs) : string.Empty;
    }
}

/// <summary>
/// Requests user confirmation to subscribe to a remote HTTPS mod repository index.
/// </summary>
public sealed record ModAddSourceDeepLinkRequest(
    string Url,
    string? CustomId,
    string[]? Mirrors
) : ModDeepLinkRequest
{
    /// <inheritdoc />
    public override string ToNavigationRoute()
    {
        var parameters = new List<(string Key, string Value)> { ("url", Url) };
        if (!string.IsNullOrWhiteSpace(CustomId))
        {
            parameters.Add(("id", CustomId));
        }

        if (Mirrors is { Length: > 0 })
        {
            foreach (var mirror in Mirrors)
            {
                parameters.Add(("mirror", mirror));
            }
        }

        return $"{MainViewNavigateMessage.ModPageRoute}/{ModDeepLink.AddSourceAction}{BuildQuerySuffix(parameters)}";
    }
}

/// <summary>
/// Requests navigating to a mod's detail page (with optional remote fallback source metadata).
/// </summary>
public sealed record ModOpenDeepLinkRequest(
    string ModId,
    string? SourceUrl,
    string[]? Mirrors
) : ModDeepLinkRequest
{
    /// <inheritdoc />
    public override string ToNavigationRoute() =>
        $"{MainViewNavigateMessage.ModPageRoute}/{ModDeepLink.OpenAction}/{Uri.EscapeDataString(ModId)}" +
        BuildSourceQuerySuffix(SourceUrl, Mirrors, version: null);

    internal static string BuildSourceQuerySuffix(
        string? sourceUrl,
        string[]? mirrors,
        string? version,
        string? channel = null)
    {
        var parameters = new List<(string Key, string Value)>();
        if (!string.IsNullOrWhiteSpace(sourceUrl))
        {
            parameters.Add(("sourceUrl", sourceUrl));
            if (mirrors is { Length: > 0 })
            {
                foreach (var mirror in mirrors)
                {
                    parameters.Add(("mirror", mirror));
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(version))
        {
            parameters.Add(("version", version));
        }

        if (!string.IsNullOrWhiteSpace(channel))
        {
            parameters.Add(("channel", channel));
        }

        return BuildQuerySuffix(parameters);
    }
}

/// <summary>
/// Requests opening a mod's detail page and presenting an explicit installation confirmation dialog.
/// </summary>
public sealed record ModInstallDeepLinkRequest(
    string ModId,
    string? SourceUrl,
    string[]? Mirrors,
    string? Version,
    string? Channel = null
) : ModDeepLinkRequest
{
    /// <inheritdoc />
    public override string ToNavigationRoute() =>
        $"{MainViewNavigateMessage.ModPageRoute}/{ModDeepLink.InstallAction}/{Uri.EscapeDataString(ModId)}" +
        ModOpenDeepLinkRequest.BuildSourceQuerySuffix(SourceUrl, Mirrors, Version, Channel);
}

/// <summary>
/// Parses and validates <c>sylinko-everywhere://mods/...</c> deep links and <see cref="NavigationContext"/> parameters.
/// Enforces HTTPS-only remote repository and mirror URLs without embedded credentials.
/// </summary>
public static class ModDeepLink
{
    internal const string ModsHost = "mods";
    internal const string AddSourceAction = "add-source";
    internal const string OpenAction = "open";
    internal const string InstallAction = "install";

    private const int MaxMirrors = 8;
    private const int MaxChannelLength = 32;

    /// <summary>
    /// Attempts to parse a <c>sylinko-everywhere://mods/...</c> protocol URI into a typed <see cref="ModDeepLinkRequest"/>.
    /// </summary>
    public static bool TryParse(string? rawUrl, [NotNullWhen(true)] out ModDeepLinkRequest? request)
    {
        request = null;
        if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > UrlCallbackActivationRequest.MaximumUrlLength)
        {
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, UrlCallbackActivationRequest.UrlScheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, ModsHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = uri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .AsValueEnumerable()
            .Select(static s => Uri.UnescapeDataString(s))
            .ToArray();
        if (segments.Length == 0)
        {
            return false;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var action = segments[0];

        if (segments.Length == 1 && string.Equals(action, AddSourceAction, StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseAddSourceQuery(query.Get("url"), query.Get("id"), GetCombinedMirrorValues(query), out var addRequest))
            {
                request = addRequest;
                return true;
            }

            return false;
        }

        if (segments.Length == 2 && string.Equals(action, OpenAction, StringComparison.OrdinalIgnoreCase))
        {
            if (TryParseTargetAndOptionalSource(
                    segments[1],
                    query.Get("sourceUrl"),
                    GetCombinedMirrorValues(query),
                    out var modId,
                    out var sourceUrl,
                    out var mirrors))
            {
                request = new ModOpenDeepLinkRequest(modId, sourceUrl, mirrors);
                return true;
            }

            return false;
        }

        if (segments.Length == 2 && string.Equals(action, InstallAction, StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParseTargetAndOptionalSource(
                    segments[1],
                    query.Get("sourceUrl"),
                    GetCombinedMirrorValues(query),
                    out var modId,
                    out var sourceUrl,
                    out var mirrors) ||
                !TryParseInstallVersionAndChannel(
                    query.Get("version"),
                    query.Get("channel"),
                    out var normalizedVersion,
                    out var normalizedChannel))
            {
                return false;
            }

            request = new ModInstallDeepLinkRequest(modId, sourceUrl, mirrors, normalizedVersion, normalizedChannel);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Validates and builds a <see cref="ModAddSourceDeepLinkRequest"/> from parsed route query values.
    /// </summary>
    public static bool TryParseAddSourceQuery(
        string? rawTargetUrl,
        string? rawCustomId,
        IEnumerable<string>? rawMirrors,
        [NotNullWhen(true)] out ModAddSourceDeepLinkRequest? request)
    {
        request = null;
        var targetUrl = rawTargetUrl?.Trim();
        if (string.IsNullOrEmpty(targetUrl) || !IsAllowedHttpsUrl(targetUrl))
        {
            return false;
        }

        string? customId = null;
        var trimmedId = rawCustomId?.Trim();
        if (!string.IsNullOrEmpty(trimmedId))
        {
            var normalizedId = trimmedId.ToLowerInvariant();
            if (ModManager.IsReservedSourceId(normalizedId) || !ModValidationRules.IsValidIdentifier(normalizedId))
            {
                return false;
            }

            customId = normalizedId;
        }

        if (!TryParseMirrors(rawMirrors, out var mirrors))
        {
            return false;
        }

        request = new ModAddSourceDeepLinkRequest(targetUrl, customId, mirrors.Length > 0 ? mirrors : null);
        return true;
    }

    /// <summary>
    /// Validates target mod identifier and optional HTTPS remote fallback source + mirrors from route values.
    /// </summary>
    public static bool TryParseTargetAndOptionalSource(
        string? rawModId,
        string? rawSourceUrl,
        IEnumerable<string>? rawMirrors,
        out string modId,
        out string? sourceUrl,
        out string[]? mirrors)
    {
        modId = string.Empty;
        sourceUrl = null;
        mirrors = null;

        var trimmedId = rawModId?.Trim();
        if (string.IsNullOrEmpty(trimmedId))
        {
            return false;
        }

        var normalizedId = trimmedId.ToLowerInvariant();
        if (!ModValidationRules.IsValidIdentifier(normalizedId))
        {
            return false;
        }

        var trimmedSourceUrl = rawSourceUrl?.Trim();
        if (!string.IsNullOrEmpty(trimmedSourceUrl))
        {
            if (!IsAllowedHttpsUrl(trimmedSourceUrl))
            {
                return false;
            }

            sourceUrl = trimmedSourceUrl;
        }

        if (!TryParseMirrors(rawMirrors, out var parsedMirrors))
        {
            return false;
        }

        if (parsedMirrors.Length > 0 && sourceUrl is null)
        {
            return false;
        }

        modId = normalizedId;
        mirrors = parsedMirrors.Length > 0 ? parsedMirrors : null;
        return true;
    }

    /// <summary>
    /// Validates an optional repository channel name (e.g. <c>stable</c> or <c>canary</c>).
    /// </summary>
    public static bool TryParseChannel(string? rawChannel, out string? normalizedChannel)
    {
        normalizedChannel = null;
        var trimmed = rawChannel?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return true;
        }

        var candidate = trimmed.ToLowerInvariant();
        if (candidate.Length > MaxChannelLength || !ModValidationRules.IsValidIdentifier(candidate))
        {
            return false;
        }

        normalizedChannel = candidate;
        return true;
    }

    /// <summary>
    /// Validates optional <c>version</c> and <c>channel</c> query arguments for an install deep link,
    /// rejecting invalid syntax or simultaneous specification of both parameters.
    /// </summary>
    public static bool TryParseInstallVersionAndChannel(
        string? rawVersion,
        string? rawChannel,
        out string? normalizedVersion,
        out string? normalizedChannel)
    {
        normalizedVersion = null;
        normalizedChannel = null;

        var trimmedVersion = rawVersion?.Trim();
        if (!string.IsNullOrEmpty(trimmedVersion))
        {
            if (!SemanticVersion.TryParse(trimmedVersion, out var parsedVersion))
            {
                return false;
            }

            normalizedVersion = parsedVersion.ToNormalizedString();
        }

        if (!TryParseChannel(rawChannel, out normalizedChannel))
        {
            normalizedVersion = null;
            return false;
        }

        if (normalizedVersion is not null && normalizedChannel is not null)
        {
            normalizedVersion = null;
            normalizedChannel = null;
            return false;
        }

        return true;
    }

    internal static IReadOnlyList<string> GetMirrorsFromNavigationContext(NavigationContext context)
    {
        var values = new List<string>();
        values.AddRange(context.GetQueryValues("mirror"));
        values.AddRange(context.GetQueryValues("mirrors"));
        return values;
    }

    private static IEnumerable<string> GetCombinedMirrorValues(NameValueCollection query)
    {
        if (query.GetValues("mirror") is { } singular)
        {
            foreach (var item in singular)
            {
                yield return item;
            }
        }

        if (query.GetValues("mirrors") is { } plural)
        {
            foreach (var item in plural)
            {
                yield return item;
            }
        }
    }

    private static bool TryParseMirrors(IEnumerable<string>? rawValues, out string[] mirrors)
    {
        if (rawValues is null)
        {
            mirrors = [];
            return true;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                    mirrors = [];
                    return false;
                }

                if (seen.Add(token))
                {
                    if (result.Count >= MaxMirrors)
                    {
                        mirrors = [];
                        return false;
                    }

                    result.Add(token);
                }
            }
        }

        mirrors = [.. result];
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
