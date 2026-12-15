using System.Diagnostics.CodeAnalysis;
using Everywhere.Common;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Hosting.Resolution;

/// <summary>
/// Classifies why a mod index entry has no version compatible with a target host environment.
/// </summary>
public enum ModHostIncompatibilityKind
{
    /// <summary>
    /// At least one compatible version is available, or no host constraint was supplied.
    /// </summary>
    None,

    /// <summary>
    /// The mod entry publishes no packaged versions, or the requested exact version does not exist.
    /// </summary>
    NoPackagedVersions,

    /// <summary>
    /// None of the published versions support the host runtime identifier.
    /// </summary>
    UnsupportedPlatform,

    /// <summary>
    /// At least one version matches the host platform, but its target framework, host version range,
    /// or Mod API version range does not match the running host.
    /// </summary>
    VersionOrFrameworkMismatch
}

/// <summary>
/// Centralizes host-environment compatibility rules and semantic version helpers shared by
/// <see cref="ModDependencySolver"/>, catalog merging, and installation planning.
/// </summary>
public static class ModHostCompatibility
{
    /// <summary>
    /// Parses <paramref name="value"/> as a <see cref="SemanticVersion"/>, returning <c>0.0.0</c> when invalid or empty.
    /// </summary>
    public static SemanticVersion ParseVersionOrZero(string? value)
    {
        return !string.IsNullOrWhiteSpace(value) && SemanticVersion.TryParse(value, out var parsed)
            ? parsed
            : new SemanticVersion(0);
    }

    /// <summary>
    /// Compares two version strings for semantic equivalence (ignoring <c>+build</c> metadata when valid SemVer).
    /// </summary>
    public static bool AreVersionsEquivalent(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;

        if (SemanticVersion.TryParse(left, out var parsedLeft) && SemanticVersion.TryParse(right, out var parsedRight))
        {
            return parsedLeft.Equals(parsedRight);
        }

        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Strips any <c>+buildMetadata</c> suffix from <paramref name="version"/>.
    /// </summary>
    public static string StripBuildMetadata(string version)
    {
        var plusIndex = version.IndexOf('+');
        return plusIndex >= 0 ? version[..plusIndex] : version;
    }

    /// <summary>
    /// Determines whether an already-selected <see cref="UniversalModEntry"/> satisfies the given host versions and target framework.
    /// </summary>
    public static bool IsEntryCompatible(
        UniversalModEntry entry,
        SemanticVersion hostVersion,
        SemanticVersion modApiVersion,
        string hostFramework)
    {
        if (!SemanticVersionRange.TryParse(entry.ModApiVersion, out var apiRange) || !apiRange.Contains(modApiVersion))
        {
            return false;
        }

        if (entry.HostVersion is { } hv &&
            (!SemanticVersionRange.TryParse(hv, out var hostRange) || !hostRange.Contains(hostVersion)))
        {
            return false;
        }

        return ModCompatibility.IsFrameworkCompatible(hostFramework, entry.Framework);
    }

    /// <summary>
    /// Attempts to select a platform-matching <see cref="UniversalModEntry"/> from <paramref name="entry"/>
    /// and verifies that it satisfies the given host environment.
    /// </summary>
    public static bool TrySelectCompatibleEntry(
        ModEntry entry,
        string runtimeIdentifier,
        SemanticVersion hostVersion,
        SemanticVersion modApiVersion,
        string hostFramework,
        [NotNullWhen(true)] out UniversalModEntry? selectedEntry)
    {
        var candidate = ModPlatformSelector.Select(entry, runtimeIdentifier);
        if (candidate is not null && IsEntryCompatible(candidate, hostVersion, modApiVersion, hostFramework))
        {
            selectedEntry = candidate;
            return true;
        }

        selectedEntry = null;
        return false;
    }

    /// <summary>
    /// Determines whether <paramref name="version"/> can run on <paramref name="host"/>.
    /// </summary>
    public static bool IsVersionCompatible(ModIndexVersion version, ModHostEnvironment host)
    {
        var hostVersion = ModCompatibility.ParseVersion(host.HostVersion);
        var modApiVersion = ModCompatibility.ParseVersion(host.ModApiVersion);
        return TrySelectCompatibleEntry(
            version.Entry,
            host.RuntimeIdentifier,
            hostVersion,
            modApiVersion,
            host.HostFramework,
            out _);
    }

    /// <summary>
    /// Selects the preferred compatible version of <paramref name="entry"/> for <paramref name="host"/>,
    /// honoring an optional exact version or channel name (defaulting to <c>stable</c>).
    /// </summary>
    public static ModIndexVersion? SelectCompatibleVersion(
        ModIndexEntry entry,
        ModHostEnvironment? host,
        out ModHostIncompatibilityKind incompatibility,
        string? exactVersion = null,
        string? preferredChannel = null)
    {
        incompatibility = ModHostIncompatibilityKind.None;
        if (entry.Versions.Length == 0)
        {
            incompatibility = ModHostIncompatibilityKind.NoPackagedVersions;
            return null;
        }

        if (!string.IsNullOrWhiteSpace(exactVersion))
        {
            var matched = entry.Versions.FirstOrDefault(v => AreVersionsEquivalent(v.Version, exactVersion));
            if (matched is null)
            {
                incompatibility = ModHostIncompatibilityKind.NoPackagedVersions;
                return null;
            }

            if (host is null || IsVersionCompatible(matched, host))
            {
                return matched;
            }

            incompatibility = ClassifyIncompatibility(entry, host);
            return null;
        }

        var targetChannel = string.IsNullOrWhiteSpace(preferredChannel) ? "stable" : preferredChannel;
        entry.Channels.TryGetValue(targetChannel, out var preferredChannelVersion);

        if (host is null)
        {
            return entry.Versions
                .OrderByDescending(v => preferredChannelVersion is not null && AreVersionsEquivalent(v.Version, preferredChannelVersion))
                .ThenByDescending(static v => ParseVersionOrZero(v.Version))
                .FirstOrDefault();
        }

        var parsedHostVersion = ModCompatibility.ParseVersion(host.HostVersion);
        var parsedApiVersion = ModCompatibility.ParseVersion(host.ModApiVersion);

        var compatible = entry.Versions
            .Where(version => TrySelectCompatibleEntry(
                version.Entry,
                host.RuntimeIdentifier,
                parsedHostVersion,
                parsedApiVersion,
                host.HostFramework,
                out _))
            .OrderByDescending(version => preferredChannelVersion is not null && AreVersionsEquivalent(version.Version, preferredChannelVersion))
            .ThenByDescending(static version => ParseVersionOrZero(version.Version))
            .FirstOrDefault();

        if (compatible is not null)
        {
            return compatible;
        }

        incompatibility = ClassifyIncompatibility(entry, host);
        return null;
    }

    private static ModHostIncompatibilityKind ClassifyIncompatibility(ModIndexEntry entry, ModHostEnvironment host)
    {
        var hasPlatform = entry.Versions.Any(v => ModPlatformSelector.Select(v.Entry, host.RuntimeIdentifier) is not null);
        return hasPlatform
            ? ModHostIncompatibilityKind.VersionOrFrameworkMismatch
            : ModHostIncompatibilityKind.UnsupportedPlatform;
    }
}
