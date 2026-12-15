using Everywhere.Modding;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;
using Everywhere.Utilities;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

/// <summary>
/// Classifies the primary intent of a mod installation confirmation dialog.
/// </summary>
public enum ModInstallPlanKind
{
    /// <summary>
    /// Installing a mod that is not yet installed (or reinstalling an identical version).
    /// </summary>
    Install,

    /// <summary>
    /// Updating an already-installed mod to a newer version from its current source.
    /// </summary>
    Update,

    /// <summary>
    /// Downgrading an already-installed mod to an older version from its current source.
    /// </summary>
    Downgrade,

    /// <summary>
    /// Migrating an already-installed mod to a different repository source.
    /// </summary>
    SwitchSource
}

/// <summary>
/// Classifies the action taken on an affected dependency inside the install confirmation dialog.
/// </summary>
public enum ModInstallDependencyAction
{
    /// <summary>
    /// Installing a dependency package that is not currently installed.
    /// </summary>
    Install,

    /// <summary>
    /// Updating an already-installed dependency to a newer version.
    /// </summary>
    Update,

    /// <summary>
    /// Downgrading an already-installed dependency to an older version.
    /// </summary>
    Downgrade,

    /// <summary>
    /// Migrating an already-installed dependency to a different source.
    /// </summary>
    SwitchSource,

    /// <summary>
    /// Enabling an already-installed but currently disabled dependency.
    /// </summary>
    Enable
}

/// <summary>
/// Represents one package entry to display inside the install/update confirmation dialog.
/// </summary>
public sealed record ModInstallPackageEntry(
    string Id,
    string DisplayName,
    string Version,
    IDynamicLocaleKey SourceNameKey,
    string? IconSource = null,
    long? Size = null,
    string? LicenseSpdx = null,
    ModSourceBadge? SourceBadge = null,
    IDynamicLocaleKey? PublisherBadgeKey = null,
    TablerIconKind TrustIcon = TablerIconKind.Shield,
    IDynamicLocaleKey? TrustToolTipKey = null,
    bool IsTrusted = false,
    bool IsTrustWarning = false,
    string? PreviousVersion = null,
    IDynamicLocaleKey? PreviousSourceNameKey = null)
{
    /// <summary>
    /// Gets the formatted target version label (with build metadata stripped unless only metadata changed).
    /// </summary>
    public string VersionLabel => $"v{(IsMetadataOnlyChange ? Version : ModHostCompatibility.StripBuildMetadata(Version))}";

    /// <summary>
    /// Gets the formatted previous version label when upgrading or switching versions.
    /// </summary>
    public string? PreviousVersionLabel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PreviousVersion)) return null;

            return $"v{(IsMetadataOnlyChange ? PreviousVersion : ModHostCompatibility.StripBuildMetadata(PreviousVersion))}";
        }
    }

    /// <summary>
    /// Gets the full version string including build metadata for tooltip inspection, or <see langword="null"/>.
    /// </summary>
    public string? FullVersionToolTip => Version.Contains('+') ? $"v{Version}" : null;

    /// <summary>
    /// Gets the human-readable package artifact size when available.
    /// </summary>
    public string? SizeLabel => Size is > 0 and var bytes ? Humanizer.HumanizeBytes(bytes) : null;

    /// <summary>
    /// Gets whether a positive package artifact size is available.
    /// </summary>
    public bool HasSize => Size is > 0;

    /// <summary>
    /// Gets whether this operation changes the installed version of the package.
    /// </summary>
    public bool HasVersionChange =>
        !string.IsNullOrWhiteSpace(PreviousVersion) &&
        !string.Equals(PreviousVersion, Version, StringComparison.Ordinal);

    /// <summary>
    /// Gets whether this operation migrates the package from a different source.
    /// </summary>
    public bool HasSourceChange => PreviousSourceNameKey is not null;

    /// <summary>
    /// Gets the primary intent kind derived from version and source transitions.
    /// </summary>
    public ModInstallPlanKind Kind
    {
        get
        {
            if (HasSourceChange) return ModInstallPlanKind.SwitchSource;
            if (string.IsNullOrWhiteSpace(PreviousVersion)) return ModInstallPlanKind.Install;

            var comparison = ModHostCompatibility.ParseVersionOrZero(Version).CompareTo(ModHostCompatibility.ParseVersionOrZero(PreviousVersion));
            return comparison switch
            {
                > 0 => ModInstallPlanKind.Update,
                < 0 => ModInstallPlanKind.Downgrade,
                _ => ModInstallPlanKind.Install
            };
        }
    }

    private bool IsMetadataOnlyChange
    {
        get
        {
            if (!HasVersionChange || string.IsNullOrWhiteSpace(PreviousVersion)) return false;

            return string.Equals(
                ModHostCompatibility.StripBuildMetadata(PreviousVersion),
                ModHostCompatibility.StripBuildMetadata(Version),
                StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Represents one pending license acceptance row inside the install/update confirmation dialog.
/// </summary>
public sealed record ModInstallLicenseEntry(
    string ModId,
    string Spdx,
    string SummaryText,
    string SourceId,
    string? DocumentReference
)
{
    /// <summary>
    /// Gets whether a remote or bundled license document reference can be previewed.
    /// </summary>
    public bool HasDocument => !string.IsNullOrWhiteSpace(DocumentReference);
}

/// <summary>
/// Represents one affected dependency row inside the install/update confirmation dialog.
/// </summary>
public sealed record ModInstallDependencyEntry(
    string Id,
    string DisplayName,
    string? IconSource,
    IDynamicLocaleKey SourceNameKey,
    string VersionLabel,
    string? PreviousVersionLabel,
    ModInstallDependencyAction Action,
    bool IsTrustWarning,
    ModInstallLicenseEntry? License)
{
    /// <summary>
    /// Gets the localized action label displayed ahead of the dependency version.
    /// </summary>
    public IDynamicLocaleKey ActionLabelKey
    {
        get
        {
            return Action switch
            {
                ModInstallDependencyAction.Update =>
                    new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Update),
                ModInstallDependencyAction.Downgrade =>
                    new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Downgrade),
                ModInstallDependencyAction.SwitchSource =>
                    new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_SwitchSource),
                ModInstallDependencyAction.Enable =>
                    new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Enable),
                _ => new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Install)
            };
        }
    }

    /// <summary>
    /// Gets whether this dependency undergoes a version change.
    /// </summary>
    public bool HasVersionChange => PreviousVersionLabel is not null;

    /// <summary>
    /// Gets whether this dependency carries a license requiring explicit acceptance.
    /// </summary>
    public bool HasLicense => License is not null && !string.IsNullOrWhiteSpace(License.Spdx);

    /// <summary>
    /// Gets whether a previewable license document is attached to this dependency.
    /// </summary>
    public bool HasLicenseDocument => License?.HasDocument == true;

    /// <summary>
    /// Gets whether the dependency license should render as plain text without a preview link.
    /// </summary>
    public bool HasPlainLicense => HasLicense && !HasLicenseDocument;
}

/// <summary>
/// Describes an unsubscribed remote repository source that will be added alongside a mod installation.
/// </summary>
public sealed record ModInstallNewSourceNotice(string Url, bool IsSigned)
{
    /// <summary>
    /// Gets whether the new repository source does not carry a cryptographic signature.
    /// </summary>
    public bool IsUnsigned => !IsSigned;
}

/// <summary>
/// Summarizes the hero package, affected dependencies, and licenses pending user approval before installation or update.
/// </summary>
public sealed record ModInstallPlanPreview(
    ModInstallPackageEntry? HeroPackage,
    IReadOnlyList<ModInstallDependencyEntry> Dependencies,
    IReadOnlyList<ModInstallLicenseEntry> PendingLicenses,
    bool HasUnsignedPackages = false,
    ModInstallNewSourceNotice? NewSourceNotice = null,
    Func<string, CancellationToken, Task<string?>>? DocumentReader = null)
{
    /// <summary>
    /// Gets whether any package needs to be downloaded or installed (the hero package or non-enable dependencies).
    /// </summary>
    public bool HasPackages => HeroPackage is not null || Dependencies.Any(static d => d.Action != ModInstallDependencyAction.Enable);

    /// <summary>
    /// Gets whether a primary target package is shown in the hero section.
    /// </summary>
    public bool HasHeroPackage => HeroPackage is not null;

    /// <summary>
    /// Gets whether any dependency packages are installed, updated, switched, or enabled by this plan.
    /// </summary>
    public bool HasDependencies => Dependencies.Count > 0;

    /// <summary>
    /// Gets the total count of affected dependencies shown in the dependencies card header.
    /// </summary>
    public int DependencyCount => Dependencies.Count;

    /// <summary>
    /// Gets whether any license terms require explicit user acceptance.
    /// </summary>
    public bool HasLicenses => PendingLicenses.Count > 0;

    /// <summary>
    /// Gets whether confirming this plan also subscribes to a new remote repository source.
    /// </summary>
    public bool HasNewSourceNotice => NewSourceNotice is not null;

    /// <summary>
    /// Gets the pending license acceptance entry matching <see cref="HeroPackage"/>, if any.
    /// </summary>
    public ModInstallLicenseEntry? HeroLicense =>
        HeroPackage is { } hero ? PendingLicenses.FirstOrDefault(l => l.ModId == hero.Id) : null;

    /// <summary>
    /// Gets the SPDX label displayed for the hero package license row.
    /// </summary>
    public string? HeroLicenseLabel =>
        !string.IsNullOrWhiteSpace(HeroPackage?.LicenseSpdx) ? HeroPackage.LicenseSpdx : HeroLicense?.Spdx;

    /// <summary>
    /// Gets whether the hero package has a license label to display.
    /// </summary>
    public bool HasHeroLicense => !string.IsNullOrWhiteSpace(HeroLicenseLabel);

    /// <summary>
    /// Gets whether the hero package license has an attached previewable document requiring user consent.
    /// </summary>
    public bool HasHeroLicenseDocument => HeroLicense?.HasDocument == true;

    /// <summary>
    /// Gets whether the hero package license should be rendered as plain text without a preview link.
    /// </summary>
    public bool HasHeroPlainLicense => HasHeroLicense && !HasHeroLicenseDocument;

    /// <summary>
    /// Gets the primary intent kind of this confirmation dialog derived from <see cref="HeroPackage"/>.
    /// </summary>
    public ModInstallPlanKind Kind => HeroPackage?.Kind ?? ModInstallPlanKind.Install;
}

/// <summary>
/// Summarizes affected dependents and orphan auto-dependencies before confirming mod uninstallation.
/// </summary>
public sealed record ModUninstallPreview(
    string ModId,
    string DisplayName,
    string Message,
    string? DependentsWarning,
    string? OrphansLabel)
{
    /// <summary>
    /// Gets whether dependent mods will also be uninstalled alongside the target mod.
    /// </summary>
    public bool HasDependentsWarning => !string.IsNullOrWhiteSpace(DependentsWarning);

    /// <summary>
    /// Gets whether unused auto-installed dependencies can be cleaned up together.
    /// </summary>
    public bool HasOrphans => !string.IsNullOrWhiteSpace(OrphansLabel);
}

/// <summary>
/// Represents one pending restart mod entry with its icon and action label.
/// </summary>
public sealed record ModRestartPendingEntry(
    TablerIconKind Icon,
    string DisplayName,
    IDynamicLocaleKey ActionBadgeKey
    );

/// <summary>
/// Summarizes pending restart operations and collected technical diagnostics for display in the restart dialog.
/// </summary>
public sealed record ModRestartDetailsSnapshot(
    IReadOnlyList<ModRestartPendingEntry> PendingEntries,
    string? DiagnosticText,
    IDynamicLocaleKey ExplanationKey)
{
    /// <summary>
    /// Gets whether at least one mod operation is queued for host restart.
    /// </summary>
    public bool HasPendingEntries => PendingEntries.Count > 0;

    /// <summary>
    /// Gets whether any host or mod diagnostics were captured.
    /// </summary>
    public bool HasDiagnostics => !string.IsNullOrWhiteSpace(DiagnosticText);
}

/// <summary>
/// Represents one missing dependency or conflict item shown in the dependency error dialog.
/// </summary>
public sealed record ModDependencyIssueEntry(
    TablerIconKind Icon,
    string Title,
    string? Detail)
{
    /// <summary>
    /// Gets whether secondary detail text is present.
    /// </summary>
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>
/// Summarizes dependency solver failures for structured dialog display.
/// </summary>
public sealed record ModDependencyFailurePreview(
    IDynamicLocaleKey HeaderKey,
    IReadOnlyList<ModDependencyIssueEntry> Entries
);

/// <summary>
/// Pure stateless builders projecting mod manager plans, remote probes, and diagnostic results into dialog preview models.
/// </summary>
public static class ModOperationPreviewBuilder
{
    /// <summary>
    /// Projects an interactive installation plan result into View-ready hero, dependency, and license entries.
    /// </summary>
    public static ModInstallPlanPreview BuildInstallPlanPreview(
        ModOperationResult plan,
        string targetModId,
        ModCatalogView catalogView,
        IReadOnlyDictionary<string, ModItemPresentation> itemsById)
    {
        var packagesToApply = (plan.SolveResult?.Packages ?? [])
            .AsValueEnumerable()
            .Where(static pkg => !pkg.IsAlreadyInstalledVersion)
            .ToArray();
        var packageEntries = new List<ModInstallPackageEntry>(packagesToApply.Length);
        var hasUnsigned = false;

        foreach (var pkg in packagesToApply)
        {
            itemsById.TryGetValue(pkg.Id, out var item);
            var displayName = item?.DisplayName ?? pkg.Id;
            var sourceNameKey = catalogView.CreateSourceNameKey(pkg.SourceId);
            var configuredSource = catalogView.FindConfiguredSource(pkg.SourceId);
            var itemCatalog = item?.FindCatalogFromSource(pkg.SourceId);
            var isSigned = catalogView.IsSourceSigned(pkg.SourceId, itemCatalog, configuredSource);

            IDynamicLocaleKey publisherBadgeKey;
            if (ModManager.IsOfficialFirstPartyMod(pkg.Id, pkg.SourceId, isSigned))
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Official);
            }
            else if (string.Equals(pkg.SourceId, ModManager.OfficialSourceId, StringComparison.Ordinal))
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Community);
            }
            else
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_ThirdParty);
                if (!isSigned && !string.Equals(pkg.SourceId, ModManager.BuiltInSourceId, StringComparison.Ordinal))
                {
                    hasUnsigned = true;
                }
            }

            var verification = ModTrustPresentation.ComputeVerification(
                pkg.Id,
                pkg.SourceId,
                sourceNameKey,
                itemCatalog,
                configuredSource,
                ephemeralProbe: null);
            var prevInstalled = item?.InstalledSummary;
            var prevSourceNameKey = prevInstalled is not null &&
                !string.Equals(prevInstalled.SourceId, pkg.SourceId, StringComparison.Ordinal)
                    ? catalogView.CreateSourceNameKey(prevInstalled.SourceId)
                    : null;
            long? artifactSize = pkg.IndexVersion?.Artifact.Size is > 0 and var size ? size : null;
            packageEntries.Add(
                new ModInstallPackageEntry(
                    Id: pkg.Id,
                    DisplayName: displayName,
                    Version: pkg.Version,
                    SourceNameKey: sourceNameKey,
                    IconSource: item?.IconSource,
                    Size: artifactSize,
                    LicenseSpdx: pkg.IndexEntry?.License?.Spdx ?? item?.LicenseSpdx,
                    SourceBadge: ModTrustPresentation.ComputeSourceBadge(pkg.SourceId, isSigned),
                    PublisherBadgeKey: publisherBadgeKey,
                    TrustIcon: verification.Icon,
                    TrustToolTipKey: verification.TextKey,
                    IsTrusted: verification.IsTrusted,
                    IsTrustWarning: verification.IsWarning,
                    PreviousVersion: prevInstalled?.Version,
                    PreviousSourceNameKey: prevSourceNameKey));
        }

        var licenseEntries = plan.PendingLicenses
            .AsValueEnumerable()
            .Select(requirement =>
            {
                var displayName = itemsById.TryGetValue(requirement.ModId, out var existing)
                    ? existing.DisplayName
                    : requirement.ModId;
                var summaryText = LocaleKey.ModPage_ConfirmInstall_LicenseEntry
                    .I18N()
                    .Format(displayName, requirement.Version, requirement.Spdx);
                return new ModInstallLicenseEntry(
                    requirement.ModId,
                    requirement.Spdx,
                    summaryText,
                    requirement.SourceId,
                    requirement.LicenseDocumentReference);
            })
            .ToArray();
        var licensesByModId = new Dictionary<string, ModInstallLicenseEntry>(StringComparer.Ordinal);
        foreach (var license in licenseEntries)
        {
            licensesByModId.TryAdd(license.ModId, license);
        }

        ModInstallPackageEntry? heroPackage = null;
        var dependencies = new List<ModInstallDependencyEntry>(packageEntries.Count);
        var addedDependencyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in packageEntries)
        {
            if (heroPackage is null && string.Equals(entry.Id, targetModId, StringComparison.Ordinal))
            {
                heroPackage = entry;
                continue;
            }

            addedDependencyIds.Add(entry.Id);
            dependencies.Add(
                new ModInstallDependencyEntry(
                    Id: entry.Id,
                    DisplayName: entry.DisplayName,
                    IconSource: entry.IconSource,
                    SourceNameKey: entry.SourceNameKey,
                    VersionLabel: entry.VersionLabel,
                    PreviousVersionLabel: entry.HasVersionChange ? entry.PreviousVersionLabel : null,
                    Action: MapDependencyAction(entry.Kind),
                    IsTrustWarning: entry.IsTrustWarning,
                    License: licensesByModId.GetValueOrDefault(entry.Id)));
        }

        var disabledDependencies = plan.AffectedDependencies.Count > 0
            ? plan.AffectedDependencies
            : (plan.SolveResult?.Packages ?? [])
            .AsValueEnumerable()
            .Select(static pkg => pkg.Id)
            .Where(id =>
                !string.Equals(id, targetModId, StringComparison.Ordinal) &&
                itemsById.TryGetValue(id, out var existing) &&
                existing is { IsInstalled: true, IsEnabled: false })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var depId in disabledDependencies)
        {
            if (!addedDependencyIds.Add(depId)) continue;

            itemsById.TryGetValue(depId, out var existing);
            dependencies.Add(
                new ModInstallDependencyEntry(
                    Id: depId,
                    DisplayName: existing?.DisplayName ?? depId,
                    IconSource: existing?.IconSource,
                    SourceNameKey: existing?.SourceDisplayNameKey ?? DirectLocaleKey.Empty,
                    VersionLabel: existing is not null ? $"v{ModHostCompatibility.StripBuildMetadata(existing.Version)}" : string.Empty,
                    PreviousVersionLabel: null,
                    Action: ModInstallDependencyAction.Enable,
                    IsTrustWarning: existing?.Verification.IsWarning ?? false,
                    License: licensesByModId.GetValueOrDefault(depId)));
        }

        return new ModInstallPlanPreview(
            heroPackage,
            dependencies,
            licenseEntries,
            hasUnsigned);
    }

    /// <summary>
    /// Projects a probed unsubscribed remote repository entry into a View-ready installation confirmation preview.
    /// </summary>
    public static ModInstallPlanPreview BuildRemoteProbeInstallPreview(
        ModRemoteSourceProbeResult probe,
        ModIndexEntry entry,
        ModIndexVersion selectedVersion,
        ModCatalogView catalogView,
        ModSummary? existingInstalled = null,
        string? iconSource = null)
    {
        var displayName = ModLocalizedText.Resolve(entry.Name, entry.Id);
        var sourceLabel = probe.Index?.Title is { Count: > 0 } titleMap && ModLocalizedText.ResolveEntry(titleMap) is { } localizedTitle
            ? (IDynamicLocaleKey)new DirectLocaleKey(localizedTitle)
            : new DirectLocaleKey(probe.SuggestedSourceId ?? probe.NormalizedUrl);
        var sourceId = probe.SuggestedSourceId ?? probe.NormalizedUrl;
        var verification = ModTrustPresentation.ComputeVerification(
            entry.Id,
            sourceId,
            sourceLabel,
            catalog: null,
            configuredSource: null,
            ephemeralProbe: probe);
        long? artifactSize = selectedVersion.Artifact.Size is > 0 and var size ? size : null;
        var packageEntry = new ModInstallPackageEntry(
            Id: entry.Id,
            DisplayName: displayName,
            Version: selectedVersion.Version,
            SourceNameKey: sourceLabel,
            IconSource: iconSource,
            Size: artifactSize,
            LicenseSpdx: entry.License?.Spdx,
            SourceBadge: ModTrustPresentation.ComputeSourceBadge(sourceId, probe.IsSigned),
            PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_ThirdParty),
            TrustIcon: verification.Icon,
            TrustToolTipKey: verification.TextKey,
            IsTrusted: verification.IsTrusted,
            IsTrustWarning: verification.IsWarning,
            PreviousVersion: existingInstalled?.Version,
            PreviousSourceNameKey: existingInstalled is not null ? catalogView.CreateSourceNameKey(existingInstalled.SourceId) : null);

        var licenseEntries = new List<ModInstallLicenseEntry>();
        if (entry.License is { IsAcceptanceRequired: true, Spdx.Length: > 0 } license)
        {
            var summaryText = LocaleKey.ModPage_ConfirmInstall_LicenseEntry.I18N().Format(displayName, selectedVersion.Version, license.Spdx);
            licenseEntries.Add(
                new ModInstallLicenseEntry(
                    entry.Id,
                    license.Spdx,
                    summaryText,
                    probe.SuggestedSourceId ?? string.Empty,
                    selectedVersion.LicenseUrl));
        }

        return new ModInstallPlanPreview(
            packageEntry,
            [],
            licenseEntries,
            HasUnsignedPackages: !probe.IsSigned,
            NewSourceNotice: new ModInstallNewSourceNotice(probe.NormalizedUrl, probe.IsSigned),
            DocumentReader: probe.DocumentReader);
    }

    /// <summary>
    /// Creates a View-ready preview of affected dependents and orphan auto-dependencies before uninstalling <paramref name="item"/>.
    /// </summary>
    public static ModUninstallPreview CreateUninstallPreview(
        ModItemPresentation item,
        IModManager modManager,
        IReadOnlyDictionary<string, ModItemPresentation> itemsById)
    {
        var dependents = modManager.GetReverseDependents(item.Id, shouldIncludeDisabled: true);
        var removeSet = new HashSet<string>(dependents, StringComparer.Ordinal) { item.Id };
        var orphans = modManager.GetOrphanAutoDependencies(removeSet);

        var message = LocaleKey.ModPage_ConfirmUninstall_Message.I18N().Format(item.DisplayName);
        var dependentsWarning = dependents.Count > 0
            ? LocaleKey.ModPage_ConfirmUninstall_DependentsWarning.I18N().Format(FormatModList(dependents, itemsById))
            : null;
        var orphansLabel = orphans.Count > 0
            ? LocaleKey.ModPage_ConfirmUninstall_RemoveOrphansCheckBox.I18N().Format(FormatModList(orphans, itemsById))
            : null;

        return new ModUninstallPreview(item.Id, item.DisplayName, message, dependentsWarning, orphansLabel);
    }

    /// <summary>
    /// Creates a View-ready summary of pending restart entries and combined diagnostic logs.
    /// </summary>
    public static ModRestartDetailsSnapshot CreateRestartDetailsSnapshot(
        IModManager modManager,
        bool isPersistenceReconciliationRequired,
        IReadOnlyList<ModDiagnostic>? extraDiagnostics = null)
    {
        var pendingEntries = modManager.InstalledMods
            .AsValueEnumerable()
            .Where(static summary => summary.IsPendingRestart)
            .Select(static summary =>
            {
                var displayName = ModLocalizedText.Resolve(summary.Name, summary.Id);
                return summary.PendingRestartKind switch
                {
                    ModPendingRestartKind.Uninstall => new ModRestartPendingEntry(
                        TablerIconKind.Trash,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionUninstall)),
                    ModPendingRestartKind.Update when summary.PendingOperation?.TargetInstallation is { } targetSlot =>
                        new ModRestartPendingEntry(
                            TablerIconKind.Refresh,
                            displayName,
                            new FormattedDynamicLocaleKey(
                                LocaleKey.ModPage_RestartDialog_ActionUpdate,
                                new DirectLocaleKey(targetSlot.Version))),
                    ModPendingRestartKind.Enable => new ModRestartPendingEntry(
                        TablerIconKind.PlugConnected,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionEnable)),
                    _ => new ModRestartPendingEntry(
                        TablerIconKind.PlugOff,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionDisable))
                };
            })
            .ToArray();

        var combinedDiagnostics = (extraDiagnostics is { Count: > 0 } ? extraDiagnostics : [])
            .AsValueEnumerable()
            .Concat(modManager.RestartDiagnostics)
            .GroupBy(static d => $"{d.ModId}|{d.Code}|{d.Detail}", StringComparer.Ordinal)
            .Select(static g => g.First())
            .ToArray();

        var diagnosticText = combinedDiagnostics.Length > 0
            ? string.Join(
                Environment.NewLine,
                combinedDiagnostics.AsValueEnumerable().Select(static d =>
                    string.IsNullOrWhiteSpace(d.ModId)
                        ? $"[{d.Code}] {d.Detail}"
                        : $"[{d.ModId} / {d.Code}] {d.Detail}"))
            : null;

        var explanationKey = isPersistenceReconciliationRequired
            ? new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_PersistenceDescription)
            : pendingEntries.Length > 0
                ? new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_Explanation)
                : new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_StartupFault_Description);

        return new ModRestartDetailsSnapshot(pendingEntries, diagnosticText, explanationKey);
    }

    /// <summary>
    /// Builds a structured dependency failure preview for dialog presentation.
    /// </summary>
    public static ModDependencyFailurePreview BuildDependencyFailurePreview(ModSolveResult solve, string? fallbackMessage)
    {
        if (!solve.IsSuccess)
        {
            var missingClauses = solve.Conflicts
                .AsValueEnumerable()
                .Where(static clause => clause.Reason.Contains("was not found in any eligible source", StringComparison.Ordinal))
                .Select(static clause => new ModDependencyIssueEntry(
                    TablerIconKind.PackageOff,
                    clause.DependencyId,
                    clause.RequiredRange))
                .Distinct()
                .ToArray();

            if (missingClauses.Length > 0)
            {
                return new ModDependencyFailurePreview(
                    new DynamicLocaleKey(LocaleKey.ModPage_Error_MissingDependencies_Header),
                    missingClauses);
            }

            var conflictClauses = solve.Conflicts
                .AsValueEnumerable()
                .Select(static clause => new ModDependencyIssueEntry(
                    TablerIconKind.ArrowsDiff,
                    clause.ConsumerId is { Length: > 0 } consumer
                        ? $"{consumer}  →  {clause.DependencyId}"
                        : clause.DependencyId,
                    clause.Reason))
                .Distinct()
                .ToArray();

            if (conflictClauses.Length == 0 && !string.IsNullOrWhiteSpace(solve.FailureSummary))
            {
                conflictClauses =
                [
                    new ModDependencyIssueEntry(
                        TablerIconKind.ArrowsDiff,
                        solve.FailureSummary,
                        Detail: null)
                ];
            }

            return new ModDependencyFailurePreview(
                new DynamicLocaleKey(LocaleKey.ModPage_Error_DependencyConflict_Header),
                conflictClauses);
        }

        var missing = solve.Packages
            .AsValueEnumerable()
            .Where(static pkg => !pkg.IsAlreadyInstalledVersion)
            .Select(static pkg => new ModDependencyIssueEntry(TablerIconKind.PackageOff, pkg.Id, $"v{pkg.Version}"))
            .Distinct()
            .ToArray();

        if (missing.Length > 0)
        {
            return new ModDependencyFailurePreview(
                new DynamicLocaleKey(LocaleKey.ModPage_Error_MissingDependencies_Header),
                missing);
        }

        ModDependencyIssueEntry[] fallbackEntries = string.IsNullOrWhiteSpace(fallbackMessage)
            ? []
            : [new ModDependencyIssueEntry(TablerIconKind.ArrowsDiff, fallbackMessage, Detail: null)];
        return new ModDependencyFailurePreview(
            new DynamicLocaleKey(LocaleKey.ModPage_Error_DependencyConflict_Header),
            fallbackEntries);
    }

    /// <summary>
    /// Formats a concise single-line summary for diagnostic or operation failures.
    /// </summary>
    public static string? FormatConciseFailureSummary(
        ModOperationResult result,
        IReadOnlyDictionary<string, ModItemPresentation> itemsById)
    {
        if (result.Diagnostics.Count > 0)
        {
            var firstDiagnostic = result.Diagnostics[0];
            var formatted = ModDiagnosticFormatter.Format(firstDiagnostic);

            var modLabel = firstDiagnostic.ModId is { Length: > 0 } modId && itemsById.TryGetValue(modId, out var modItem)
                ? modItem.DisplayName
                : firstDiagnostic.ModId;
            var title = formatted.TitleKey.ToString() ?? string.Empty;
            var summary = formatted.SummaryKey.ToString();
            var header = !string.IsNullOrWhiteSpace(modLabel)
                ? $"{modLabel}: {title}"
                : title;

            return !string.IsNullOrWhiteSpace(summary) && !string.Equals(summary, title, StringComparison.Ordinal)
                ? $"{header} — {summary}"
                : header;
        }

        return result.MessageKey?.ToString() ?? result.Message;
    }

    /// <summary>
    /// Formats a list of mod identifiers using their localized display names where known.
    /// </summary>
    public static string FormatModList(
        IReadOnlyList<string> modIds,
        IReadOnlyDictionary<string, ModItemPresentation> itemsById)
    {
        return string.Join(
            ", ",
            modIds.AsValueEnumerable().Select(id => itemsById.TryGetValue(id, out var item) ? $"{item.DisplayName} ({id})" : id));
    }

    private static ModInstallDependencyAction MapDependencyAction(ModInstallPlanKind kind)
    {
        return kind switch
        {
            ModInstallPlanKind.Update => ModInstallDependencyAction.Update,
            ModInstallPlanKind.Downgrade => ModInstallDependencyAction.Downgrade,
            ModInstallPlanKind.SwitchSource => ModInstallDependencyAction.SwitchSource,
            _ => ModInstallDependencyAction.Install
        };
    }
}
