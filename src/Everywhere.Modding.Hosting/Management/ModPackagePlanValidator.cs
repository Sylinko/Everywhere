using Everywhere.Common;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Packaging;
using NuGet.Frameworks;

namespace Everywhere.Modding.Hosting.Management;

/// <summary>
/// Semantically binds an imported package archive to the repository plan and platform selection
/// chosen by dependency resolution before any runtime application or state persistence occurs.
/// </summary>
public static class ModPackagePlanValidator
{
    /// <summary>
    /// Verifies that <paramref name="installation"/> matches the solved identity, normalized version,
    /// platform-selected entry, dependency constraints, and acceptance-relevant license terms.
    /// </summary>
    public static void ValidateImportedPackage(
        ModInstallation installation,
        string expectedId,
        string expectedVersion,
        UniversalModEntry expectedSelectedEntry,
        ModIndexLicense? expectedIndexLicense,
        string runtimeIdentifier
    )
    {
        ArgumentNullException.ThrowIfNull(installation);
        ArgumentNullException.ThrowIfNull(expectedSelectedEntry);

        var manifest = installation.Manifest;
        if (!string.Equals(manifest.Id, expectedId, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package declares mod ID '{manifest.Id}', expected '{expectedId}'.");
        }

        var actualVersion = ModCompatibility.ParseVersion(manifest.Version);
        var plannedVersion = ModCompatibility.ParseVersion(expectedVersion);
        if (actualVersion.CompareTo(plannedVersion) != 0)
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' declares version '{manifest.Version}', expected '{expectedVersion}'.");
        }

        var actualEntry = ModPlatformSelector.Select(manifest, runtimeIdentifier) ??
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}@{manifest.Version}' has no compatible entry for '{runtimeIdentifier}'.");

        ValidateSelectedEntry(expectedId, expectedSelectedEntry, actualEntry);
        ValidateLicense(expectedId, expectedIndexLicense, manifest.License);
    }

    private static void ValidateSelectedEntry(
        string expectedId,
        UniversalModEntry expectedEntry,
        UniversalModEntry actualEntry
    )
    {
        if (expectedEntry is ModPlatformVariant expectedVariant)
        {
            if (actualEntry is not ModPlatformVariant actualVariant ||
                !string.Equals(actualVariant.Platform, expectedVariant.Platform, StringComparison.OrdinalIgnoreCase))
            {
                throw new ModValidationException(
                    "ArtifactManifestMismatch",
                    $"Imported package '{expectedId}' selected platform does not match planned platform '{expectedVariant.Platform}'.");
            }
        }
        else if (actualEntry is ModPlatformVariant)
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' declares a platform-specific entry where a universal entry was planned.");
        }

        if (!string.Equals(NormalizePath(actualEntry.Assembly), NormalizePath(expectedEntry.Assembly), StringComparison.Ordinal) ||
            !string.Equals(actualEntry.Type, expectedEntry.Type, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' entry point '{actualEntry.Type}' ({actualEntry.Assembly}) does not match planned '{expectedEntry.Type}' ({expectedEntry.Assembly}).");
        }

        var actualFramework = NuGetFramework.ParseFolder(actualEntry.Framework);
        var expectedFramework = NuGetFramework.ParseFolder(expectedEntry.Framework);
        if (actualFramework.IsUnsupported || !actualFramework.Equals(expectedFramework))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' targets framework '{actualEntry.Framework}', expected '{expectedEntry.Framework}'.");
        }

        if (!AreVersionRangesEqual(actualEntry.ModApiVersion, expectedEntry.ModApiVersion, out var apiError) ||
            !AreOptionalVersionRangesEqual(actualEntry.HostVersion, expectedEntry.HostVersion))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                apiError ?? $"Imported package '{expectedId}' compatibility constraints do not match the solved plan.");
        }

        var actualAssemblies = actualEntry.Assemblies.Select(NormalizePath).ToHashSet(StringComparer.Ordinal);
        var expectedAssemblies = expectedEntry.Assemblies.Select(NormalizePath).ToHashSet(StringComparer.Ordinal);
        if (!actualAssemblies.SetEquals(expectedAssemblies))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' declared assembly set does not match the solved plan.");
        }

        ValidateDependencies(expectedId, expectedEntry.Dependencies, actualEntry.Dependencies);
    }

    private static void ValidateDependencies(
        string expectedId,
        ModDependency[] expectedDependencies,
        ModDependency[] actualDependencies
    )
    {
        var expectedById = expectedDependencies.ToDictionary(static dep => dep.Id, StringComparer.Ordinal);
        var actualById = actualDependencies.ToDictionary(static dep => dep.Id, StringComparer.Ordinal);

        if (expectedById.Count != actualById.Count || !expectedById.Keys.All(actualById.ContainsKey))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' dependencies do not match the solved plan.");
        }

        foreach (var (depId, expectedDep) in expectedById)
        {
            var actualDep = actualById[depId];
            if (actualDep.IsOptional != expectedDep.IsOptional ||
                !AreVersionRangesEqual(actualDep.Version, expectedDep.Version, out _))
            {
                throw new ModValidationException(
                    "ArtifactManifestMismatch",
                    $"Imported package '{expectedId}' dependency '{depId}' constraint '{actualDep.Version}' (optional={actualDep.IsOptional}) does not match planned '{expectedDep.Version}' (optional={expectedDep.IsOptional}).");
            }

            var actualDepAssemblies = actualDep.Assemblies.Select(static name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expectedDepAssemblies = expectedDep.Assemblies.Select(static name => name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!actualDepAssemblies.SetEquals(expectedDepAssemblies))
            {
                throw new ModValidationException(
                    "ArtifactManifestMismatch",
                    $"Imported package '{expectedId}' dependency '{depId}' allowed assemblies do not match the solved plan.");
            }
        }
    }

    private static void ValidateLicense(
        string expectedId,
        ModIndexLicense? expectedLicense,
        ModLicense? actualLicense
    )
    {
        var isExpectedRequired = expectedLicense?.IsAcceptanceRequired == true;
        var isActualRequired = actualLicense?.IsAcceptanceRequired == true;
        if (isExpectedRequired != isActualRequired)
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' license acceptance requirement ({isActualRequired}) does not match the index ({isExpectedRequired}).");
        }

        if (isActualRequired &&
            !string.Equals(actualLicense?.Spdx, expectedLicense?.Spdx, StringComparison.Ordinal))
        {
            throw new ModValidationException(
                "ArtifactManifestMismatch",
                $"Imported package '{expectedId}' requires license '{actualLicense?.Spdx}', expected '{expectedLicense?.Spdx}'.");
        }
    }

    private static bool AreOptionalVersionRangesEqual(string? actual, string? expected)
    {
        if (string.IsNullOrWhiteSpace(actual) && string.IsNullOrWhiteSpace(expected))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        return AreVersionRangesEqual(actual, expected, out _);
    }

    private static bool AreVersionRangesEqual(string actualText, string expectedText, out string? error)
    {
        if (!SemanticVersionRange.TryParse(actualText, out var actual) ||
            !SemanticVersionRange.TryParse(expectedText, out var expected))
        {
            error = $"Invalid version range ('{actualText}' vs '{expectedText}').";
            return false;
        }

        var isEqual = AreBoundsEqual(actual.MinVersion, expected.MinVersion) &&
            AreBoundsEqual(actual.MaxVersion, expected.MaxVersion) &&
            actual.IsMinInclusive == expected.IsMinInclusive &&
            actual.IsMaxInclusive == expected.IsMaxInclusive;
        error = isEqual ? null : $"Version range '{actualText}' does not match expected '{expectedText}'.";
        return isEqual;
    }

    private static bool AreBoundsEqual(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : right is not null && left.CompareTo(right) == 0;

    private static string NormalizePath(string path) => path.Replace('\\', '/').Trim();
}
