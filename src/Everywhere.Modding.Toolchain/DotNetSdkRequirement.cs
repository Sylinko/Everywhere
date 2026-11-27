using System.Globalization;
using System.Text.Json;

namespace Everywhere.Modding.Toolchain;

/// <summary>
/// Represents the .NET SDK roll-forward policies supported by <c>global.json</c>.
/// </summary>
public enum DotNetRollForwardPolicy
{
    /// <summary>
    /// Uses the exact version or rolls forward to the latest patch in the same feature band (latestPatch).
    /// </summary>
    LatestPatch,

    /// <summary>
    /// Fails unless the exact version is installed; allows higher patch within the requested feature band (patch).
    /// </summary>
    Patch,

    /// <summary>
    /// Allows higher feature bands in the same minor release (feature).
    /// </summary>
    Feature,

    /// <summary>
    /// Selects the highest feature band in the same minor release (latestFeature).
    /// </summary>
    LatestFeature,

    /// <summary>
    /// Allows higher minor versions in the same major release (minor).
    /// </summary>
    Minor,

    /// <summary>
    /// Selects the highest minor/feature band in the same major release (latestMinor).
    /// </summary>
    LatestMinor,

    /// <summary>
    /// Allows higher major versions (major).
    /// </summary>
    Major,

    /// <summary>
    /// Selects the highest installed SDK version regardless of major version (latestMajor).
    /// </summary>
    LatestMajor,

    /// <summary>
    /// Requires an exact SDK version match without roll-forward (disable).
    /// </summary>
    Disable
}

/// <summary>
/// Captures the minimum required .NET SDK version and roll-forward policy, synchronized by default with the repository <c>global.json</c>.
/// </summary>
/// <param name="Version">Requested .NET SDK version (for example <c>11.0.100</c>).</param>
/// <param name="AllowPrerelease">Whether prerelease SDK versions may satisfy the requirement.</param>
/// <param name="RollForward">The roll-forward policy applied when matching candidate SDK versions.</param>
public sealed record DotNetSdkRequirement(
    string Version,
    bool AllowPrerelease,
    DotNetRollForwardPolicy RollForward
)
{
    /// <summary>
    /// Gets the default SDK requirement synchronized from the repository <c>global.json</c>.
    /// </summary>
    public static DotNetSdkRequirement Default { get; } = new(
        DotNetSdkDefaults.Version,
        DotNetSdkDefaults.AllowPrerelease,
        ParseRollForwardPolicy(DotNetSdkDefaults.RollForward));

    /// <summary>
    /// Gets the major.minor release channel string (for example <c>11.0</c>) derived from <see cref="Version"/>.
    /// </summary>
    public string Channel => !TryParseSdkVersion(Version, out var parsed) ?
        throw new FormatException($"Invalid .NET SDK version format: '{Version}'.") :
        $"{parsed.Major}.{parsed.Minor}";

    /// <summary>
    /// Parses a <see cref="DotNetSdkRequirement"/> from a <c>global.json</c> JSON document.
    /// </summary>
    public static DotNetSdkRequirement FromGlobalJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("sdk", out var sdkElement) ||
            sdkElement.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("The global.json document does not contain an 'sdk' object.");
        }

        if (!sdkElement.TryGetProperty("version", out var versionElement) ||
            versionElement.GetString() is not { Length: > 0 } version ||
            !TryParseSdkVersion(version, out _))
        {
            throw new FormatException("The global.json 'sdk.version' property is missing or invalid.");
        }

        var allowPrerelease = sdkElement.TryGetProperty("allowPrerelease", out var prereleaseElement) &&
            prereleaseElement.ValueKind == JsonValueKind.True;
        var rollForwardText = sdkElement.TryGetProperty("rollForward", out var rollForwardElement) ? rollForwardElement.GetString() : null;

        return new DotNetSdkRequirement(
            version,
            allowPrerelease,
            ParseRollForwardPolicy(rollForwardText));
    }

    /// <summary>
    /// Parses a <c>global.json</c> <c>rollForward</c> string value.
    /// </summary>
    public static DotNetRollForwardPolicy ParseRollForwardPolicy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DotNetRollForwardPolicy.LatestPatch;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "latestpatch" => DotNetRollForwardPolicy.LatestPatch,
            "patch" => DotNetRollForwardPolicy.Patch,
            "feature" => DotNetRollForwardPolicy.Feature,
            "latestfeature" => DotNetRollForwardPolicy.LatestFeature,
            "minor" => DotNetRollForwardPolicy.Minor,
            "latestminor" => DotNetRollForwardPolicy.LatestMinor,
            "major" => DotNetRollForwardPolicy.Major,
            "latestmajor" => DotNetRollForwardPolicy.LatestMajor,
            "disable" => DotNetRollForwardPolicy.Disable,
            _ => throw new FormatException($"Unsupported .NET SDK rollForward policy: '{value}'.")
        };
    }

    /// <summary>
    /// Determines whether the candidate installed SDK version satisfies this requirement.
    /// </summary>
    public bool IsSatisfiedBy(string candidateVersion)
    {
        if (!TryParseSdkVersion(Version, out var requested) ||
            !TryParseSdkVersion(candidateVersion, out var candidate))
        {
            return false;
        }

        if (candidate.IsPrerelease && !AllowPrerelease && !string.Equals(
                candidate.Normalized,
                requested.Normalized,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (RollForward == DotNetRollForwardPolicy.Disable)
        {
            return string.Equals(candidate.Normalized, requested.Normalized, StringComparison.OrdinalIgnoreCase);
        }

        if (CompareVersions(candidate, requested) < 0)
        {
            return false;
        }

        return RollForward switch
        {
            DotNetRollForwardPolicy.Patch or DotNetRollForwardPolicy.LatestPatch =>
                candidate.Major == requested.Major &&
                candidate.Minor == requested.Minor &&
                candidate.FeatureBand == requested.FeatureBand,
            DotNetRollForwardPolicy.Feature or DotNetRollForwardPolicy.LatestFeature =>
                candidate.Major == requested.Major &&
                candidate.Minor == requested.Minor,
            DotNetRollForwardPolicy.Minor or DotNetRollForwardPolicy.LatestMinor =>
                candidate.Major == requested.Major,
            DotNetRollForwardPolicy.Major or DotNetRollForwardPolicy.LatestMajor =>
                true,
            _ => false
        };
    }

    /// <summary>
    /// Selects the highest candidate SDK version satisfying this requirement, or <see langword="null"/> if none match.
    /// </summary>
    public string? SelectBestVersion(IEnumerable<string> candidates)
    {
        ParsedSdkVersion bestParsed = default;
        var hasBest = false;
        string? bestRaw = null;

        foreach (var raw in candidates)
        {
            if (!IsSatisfiedBy(raw) || !TryParseSdkVersion(raw, out var parsed))
            {
                continue;
            }

            if (!hasBest || CompareVersions(parsed, bestParsed) > 0)
            {
                bestParsed = parsed;
                hasBest = true;
                bestRaw = parsed.Normalized;
            }
        }

        return bestRaw;
    }

    internal static int CompareSdkVersions(string left, string right)
    {
        if (!TryParseSdkVersion(left, out var l) || !TryParseSdkVersion(right, out var r))
        {
            return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }

        return CompareVersions(l, r);
    }

    private static int CompareVersions(ParsedSdkVersion left, ParsedSdkVersion right)
    {
        var cmp = left.Major.CompareTo(right.Major);
        if (cmp != 0) return cmp;

        cmp = left.Minor.CompareTo(right.Minor);
        if (cmp != 0) return cmp;

        cmp = left.Patch.CompareTo(right.Patch);
        if (cmp != 0) return cmp;

        if (!left.IsPrerelease && right.IsPrerelease) return 1;
        if (left.IsPrerelease && !right.IsPrerelease) return -1;
        if (!left.IsPrerelease && !right.IsPrerelease) return 0;

        return ComparePrerelease(left.Prerelease, right.Prerelease);
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var count = Math.Max(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            if (i >= leftParts.Length) return -1;
            if (i >= rightParts.Length) return 1;

            var isLeftNum = int.TryParse(leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var leftNum);
            var isRightNum = int.TryParse(rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rightNum);

            if (isLeftNum && isRightNum)
            {
                var numCmp = leftNum.CompareTo(rightNum);
                if (numCmp != 0) return numCmp;
            }
            else if (isLeftNum)
            {
                return -1;
            }
            else if (isRightNum)
            {
                return 1;
            }
            else
            {
                var strCmp = StringComparer.Ordinal.Compare(leftParts[i], rightParts[i]);
                if (strCmp != 0) return strCmp;
            }
        }

        return 0;
    }

    private static bool TryParseSdkVersion(string? raw, out ParsedSdkVersion parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var trimmed = raw.Trim();
        var plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
        {
            trimmed = trimmed[..plusIndex];
        }

        var dashIndex = trimmed.IndexOf('-');
        var core = dashIndex >= 0 ? trimmed[..dashIndex] : trimmed;
        var prerelease = dashIndex >= 0 ? trimmed[(dashIndex + 1)..] : string.Empty;

        var segments = core.Split('.');
        if (segments.Length != 3) return false;

        if (!int.TryParse(segments[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(segments[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch) ||
            patch < 100)
        {
            return false;
        }

        var featureBand = patch / 100 * 100;
        parsed = new ParsedSdkVersion(major, minor, patch, featureBand, prerelease, trimmed);
        return true;
    }

    private readonly record struct ParsedSdkVersion(
        int Major,
        int Minor,
        int Patch,
        int FeatureBand,
        string Prerelease,
        string Normalized
    )
    {
        public bool IsPrerelease => Prerelease.Length > 0;
    }
}
