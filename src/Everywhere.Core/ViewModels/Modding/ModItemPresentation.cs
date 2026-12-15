using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

/// <summary>
/// Represents a stable, owner-free, UI-thread presentation model for one logical mod across Installed, Discover, and Detail views.
/// </summary>
public sealed partial class ModItemPresentation : ObservableObject
{
    private static readonly ModVerificationInfo DefaultVerification = new(
        TablerIconKind.RosetteDiscountCheck,
        DirectLocaleKey.Empty,
        DirectLocaleKey.Empty);

    /// <summary>
    /// Gets the canonical mod identifier.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the localized display name.
    /// </summary>
    [ObservableProperty]
    public partial string DisplayName { get; private set; }

    /// <summary>
    /// Gets the localized short description.
    /// </summary>
    [ObservableProperty]
    public partial string? Description { get; private set; }

    /// <summary>
    /// Gets the active installed version or latest catalog version string.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VersionBadgeText))]
    public partial string Version { get; private set; } = "0.0.0";

    /// <summary>
    /// Gets the available newer catalog version when an update exists.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasUpdate),
        nameof(CanUpdate),
        nameof(UpdateButtonContentKey),
        nameof(VersionBadgeText))]
    public partial string? AvailableUpdateVersion { get; private set; }

    /// <summary>
    /// Gets the formatted version label shown in the hover card header.
    /// </summary>
    public string VersionBadgeText =>
        HasUpdate && AvailableUpdateVersion is { Length: > 0 } next ? $"v{Version} → v{next}" : $"v{Version}";

    /// <summary>
    /// Gets whether a newer compatible repository update is available.
    /// </summary>
    public bool HasUpdate => !string.IsNullOrWhiteSpace(AvailableUpdateVersion);

    /// <summary>
    /// Gets the localized text for the update action button.
    /// </summary>
    public IDynamicLocaleKey? UpdateButtonContentKey => AvailableUpdateVersion is { Length: > 0 } nextVersion
        ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_UpdateButton_Content, new DirectLocaleKey(nextVersion))
        : null;

    /// <summary>
    /// Gets the optional author string.
    /// </summary>
    [ObservableProperty]
    public partial string? Author { get; private set; }

    /// <summary>
    /// Gets the owning source identifier.
    /// </summary>
    [ObservableProperty]
    public partial string SourceId { get; private set; } = string.Empty;

    /// <summary>
    /// Gets the localized display label for <see cref="SourceId"/>.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey SourceDisplayNameKey { get; private set; } = DirectLocaleKey.Empty;

    /// <summary>
    /// Gets the resolved icon URI or data URL for <c>AsyncImageLoader</c>.
    /// </summary>
    [ObservableProperty]
    public partial string? IconSource { get; private set; }

    /// <summary>
    /// Gets whether the mod is currently installed.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanInstall),
        nameof(CanUpdate),
        nameof(CanRollback),
        nameof(CanToggleEnabled),
        nameof(CanShowEnableSwitch),
        nameof(CanUninstall),
        nameof(CanReloadLocalDirectory),
        nameof(CanRestartToApply),
        nameof(IsIncompatible))]
    public partial bool IsInstalled { get; private set; }

    /// <summary>
    /// Gets the pending cold-start action awaiting application restart for this mod, if any.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsPendingUninstall),
        nameof(IsPendingUpdate),
        nameof(HasCancellablePendingOperation),
        nameof(CanShowEnableSwitch),
        nameof(CanUninstall),
        nameof(CanReloadLocalDirectory),
        nameof(CanRestartToApply),
        nameof(CanUpdate),
        nameof(CanRollback),
        nameof(CanToggleEnabled))]
    public partial ModPendingRestartKind PendingRestartKind { get; private set; }

    /// <summary>
    /// Gets the localized cancel button label when a pending uninstall or update can be undone before restart.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? CancelPendingOperationLabelKey { get; private set; }

    /// <summary>
    /// Gets whether a list-initiated installation for this mod is currently in progress.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInstalling { get; internal set; }

    /// <summary>
    /// Gets the user-desired enablement state for the installed mod.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnabled { get; private set; }

    /// <summary>
    /// Gets the runtime activation state.
    /// </summary>
    [ObservableProperty]
    public partial ModState State { get; private set; }

    /// <summary>
    /// Gets the current runtime or compatibility status badge snapshot, or <see langword="null"/> when none applies.
    /// </summary>
    [ObservableProperty]
    public partial ModStatusBadge? StatusBadge { get; private set; }

    /// <summary>
    /// Gets the source trust and signature verification snapshot.
    /// </summary>
    [ObservableProperty]
    public partial ModVerificationInfo Verification { get; private set; } = DefaultVerification;

    /// <summary>
    /// Gets the top-right corner status badge snapshot for installed mods, or <see langword="null"/> when uninstalled.
    /// </summary>
    [ObservableProperty]
    public partial ModCornerBadge? CornerBadge { get; private set; }

    /// <summary>
    /// Gets whether this mod is installed and currently in an inactive runtime state.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInstalledAndDisabled { get; private set; }

    /// <summary>
    /// Gets icon-paired verification and secondary metadata items displayed in the action flyout.
    /// </summary>
    public IReadOnlyBindableList<ModHeaderMetaItem> ToolTipChips => _toolTipChips;

    /// <summary>
    /// Gets supplementary footer notes displayed in the hover card.
    /// </summary>
    public IReadOnlyBindableList<ModToolTipNote> ToolTipNotes => _toolTipNotes;

    /// <summary>
    /// Gets whether the Overview Resources section has at least one link or action to display.
    /// </summary>
    public bool HasResources =>
        !string.IsNullOrWhiteSpace(Homepage) ||
        !string.IsNullOrWhiteSpace(RepositoryUrl) ||
        HasLicense ||
        HasProvenance ||
        HasRevocationAdvisoryUrl ||
        HasAbuseReportUrl ||
        IsLocalDirectory;

    /// <summary>
    /// Gets whether this installed mod version is disabled by an active security revocation.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanShowEnableSwitch),
        nameof(CanToggleEnabled),
        nameof(CanInstall),
        nameof(CanUpdate),
        nameof(CanRollback))]
    public partial bool IsRevoked { get; private set; }

    /// <summary>
    /// Gets the optional HTTPS security advisory URL for a revoked mod.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRevocationAdvisoryUrl), nameof(HasResources))]
    public partial string? RevocationAdvisoryUrl { get; private set; }

    /// <summary>
    /// Gets whether <see cref="RevocationAdvisoryUrl"/> is available.
    /// </summary>
    public bool HasRevocationAdvisoryUrl => !string.IsNullOrWhiteSpace(RevocationAdvisoryUrl);

    /// <summary>
    /// Gets the optional SLSA provenance metadata for the catalog version.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasProvenance),
        nameof(ProvenanceCommitUrl),
        nameof(ProvenanceLinkLabelKey),
        nameof(HasResources))]
    public partial ModArtifactProvenance? Provenance { get; private set; }

    /// <summary>
    /// Gets whether verified SLSA build provenance is available.
    /// </summary>
    public bool HasProvenance => Provenance is not null;

    /// <summary>
    /// Gets the HTTPS commit URL associated with <see cref="Provenance"/>, if available.
    /// </summary>
    public string? ProvenanceCommitUrl => Provenance is { Repository: { Length: > 0 } repo, Commit: { Length: > 0 } commit }
        ? $"https://github.com/{repo}/commit/{commit}"
        : null;

    /// <summary>
    /// Gets the localized label key for the verified-build resource link.
    /// </summary>
    public IDynamicLocaleKey? ProvenanceLinkLabelKey => Provenance is { Commit: { Length: >= 7 } commit }
        ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Metadata_VerifiedBuild, new DirectLocaleKey(commit[..7]))
        : null;

    /// <summary>
    /// Gets the optional HTTPS abuse-report URL prefilled for this mod.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAbuseReportUrl), nameof(HasResources))]
    public partial string? AbuseReportUrl { get; private set; }

    /// <summary>
    /// Gets whether <see cref="AbuseReportUrl"/> is available.
    /// </summary>
    public bool HasAbuseReportUrl => !string.IsNullOrWhiteSpace(AbuseReportUrl);

    /// <summary>
    /// Gets whether the mod is uninstalled and incompatible with the current host environment.
    /// </summary>
    public bool IsIncompatible => !IsInstalled && !IsCompatible;

    /// <summary>
    /// Gets whether this installed mod currently exposes a settings view via <see cref="Configuration.IModSettingsRegistry"/>.
    /// </summary>
    [ObservableProperty]
    public partial bool HasSettings { get; private set; }

    /// <summary>
    /// Gets whether the mod was imported as an unpacked local directory.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResources), nameof(CanReloadLocalDirectory))]
    public partial bool IsLocalDirectory { get; private set; }

    /// <summary>
    /// Gets the local directory path when <see cref="IsLocalDirectory"/> is true.
    /// </summary>
    [ObservableProperty]
    public partial string? LocalDirectoryPath { get; private set; }

    /// <summary>
    /// Gets the retained prior version for rollback when an <c>N=1</c> rollback slot is available.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRollback), nameof(RollbackButtonContentKey))]
    public partial string? PreviousVersion { get; private set; }

    /// <summary>
    /// Gets the formatted label key for the rollback button.
    /// </summary>
    public IDynamicLocaleKey? RollbackButtonContentKey => PreviousVersion is { Length: > 0 }
        ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_RollbackButton_Content, new DirectLocaleKey(PreviousVersion))
        : null;

    /// <summary>
    /// Gets whether a compatible version exists in the repository catalog.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanInstall), nameof(IsIncompatible))]
    public partial bool IsCompatible { get; private set; } = true;

    /// <summary>
    /// Gets a localized incompatibility message when <see cref="IsCompatible"/> is false.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? IncompatibilityReason { get; private set; }

    /// <summary>
    /// Gets whether the mod is scheduled to be uninstalled on the next application restart.
    /// </summary>
    public bool IsPendingUninstall => PendingRestartKind == ModPendingRestartKind.Uninstall;

    /// <summary>
    /// Gets whether the mod has a staged update or rollback waiting for the next application restart.
    /// </summary>
    public bool IsPendingUpdate => PendingRestartKind == ModPendingRestartKind.Update;

    /// <summary>
    /// Gets whether the mod has a cancellable pending uninstall or update operation.
    /// </summary>
    public bool HasCancellablePendingOperation => IsPendingUninstall || IsPendingUpdate;

    /// <summary>
    /// Gets whether the enable/disable switch should be shown for this mod.
    /// </summary>
    public bool CanShowEnableSwitch => IsInstalled && !IsPendingUninstall && !IsRevoked;

    /// <summary>
    /// Gets whether the uninstall button should be shown for this mod.
    /// </summary>
    public bool CanUninstall => IsInstalled && !IsPendingUninstall;

    /// <summary>
    /// Gets whether reloading an unpacked local folder is available.
    /// </summary>
    public bool CanReloadLocalDirectory => IsLocalDirectory && !IsPendingUninstall;

    /// <summary>
    /// Gets whether a direct restart button should be shown for pending changes on this mod.
    /// </summary>
    public bool CanRestartToApply => IsInstalled && PendingRestartKind != ModPendingRestartKind.None;

    /// <summary>
    /// Gets whether the Install button is available.
    /// </summary>
    public bool CanInstall => !IsInstalled && HasCatalogEntry && IsCompatible && !_isHostMutationBlocked && !IsRevoked;

    /// <summary>
    /// Gets whether the Update button is available.
    /// </summary>
    public bool CanUpdate => IsInstalled && HasUpdate && !_isHostMutationBlocked && !HasCancellablePendingOperation && !IsRevoked;

    /// <summary>
    /// Gets whether the Rollback button is available.
    /// </summary>
    public bool CanRollback =>
        IsInstalled && PreviousVersion is { Length: > 0 } && !_isHostMutationBlocked && !HasCancellablePendingOperation;

    /// <summary>
    /// Gets whether the enablement switch may change this mod's state.
    /// </summary>
    public bool CanToggleEnabled => IsInstalled && !_isHostMutationBlocked && !IsPendingUninstall && !IsRevoked;

    /// <summary>
    /// Gets whether this mod has a catalog entry.
    /// </summary>
    public bool HasCatalogEntry => CatalogEntry is not null;

    /// <summary>
    /// Gets the optional homepage URL.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResources))]
    public partial string? Homepage { get; private set; }

    /// <summary>
    /// Gets the optional source repository URL.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResources))]
    public partial string? RepositoryUrl { get; private set; }

    /// <summary>
    /// Gets the optional SPDX license identifier.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLicense), nameof(LicenseLabelKey), nameof(HasResources))]
    public partial string? LicenseSpdx { get; private set; }

    /// <summary>
    /// Gets whether license metadata or documentation is available.
    /// </summary>
    public bool HasLicense =>
        !string.IsNullOrWhiteSpace(LicenseSpdx) ||
        InstalledSummary?.License?.File is { Length: > 0 } ||
        CatalogVersion?.LicenseUrl is { Length: > 0 };

    /// <summary>
    /// Gets the localized label shown on the license viewer button.
    /// </summary>
    public IDynamicLocaleKey LicenseLabelKey => !string.IsNullOrWhiteSpace(LicenseSpdx)
        ? new DirectLocaleKey(LicenseSpdx)
        : new DynamicLocaleKey(LocaleKey.ModPage_Metadata_ViewLicense);

    /// <summary>
    /// Gets host-owned runtime diagnostics and skip notices for display in the detail pane.
    /// </summary>
    public IReadOnlyBindableList<ModNoticeItem> Notices => _notices;

    /// <summary>
    /// Gets the localized category title declared by the repository.
    /// </summary>
    public string? CategoryTitle { get; private set; }

    /// <summary>
    /// Gets the category identifier declared by the repository.
    /// </summary>
    public string? CategoryId => CatalogEntry?.Metadata.Category;

    /// <summary>
    /// Gets the latest installed snapshot if installed.
    /// </summary>
    public ModSummary? InstalledSummary { get; private set; }

    /// <summary>
    /// Gets the merged catalog entry if present in an enabled catalog.
    /// </summary>
    public ModIndexEntry? CatalogEntry { get; private set; }

    /// <summary>
    /// Gets the repository index containing <see cref="CatalogEntry"/>, when available.
    /// </summary>
    public ModIndex? CatalogIndex { get; private set; }

    /// <summary>
    /// Gets the selected compatible catalog version, or fallback display version when incompatible.
    /// </summary>
    public ModIndexVersion? CatalogVersion { get; private set; }

    /// <summary>
    /// Gets the catalog source owning <see cref="CatalogEntry"/>.
    /// </summary>
    public ModSourceInfo? CatalogSource { get; private set; }

    /// <summary>
    /// Gets all enabled subscribed catalog entries available for this mod ID in source priority order.
    /// </summary>
    public IReadOnlyList<ModResolvedCatalogItem> AvailableCatalogs { get; private set; } = [];

    /// <summary>
    /// Gets the explicitly chosen preview source identifier while the mod is uninstalled.
    /// </summary>
    public string? SelectedPreviewSourceId { get; private set; }

    /// <summary>
    /// Gets the best compatible catalog entry from a different source than <see cref="SourceId"/>,
    /// preferring the newest compatible version and breaking ties by source priority order.
    /// </summary>
    public ModResolvedCatalogItem? PrimaryAdoptionCatalog
    {
        get
        {
            return AvailableCatalogs
                .Where(c => c.CompatibleVersion is not null && !string.Equals(c.Source.Id, SourceId, StringComparison.Ordinal))
                .OrderByDescending(static c => c.CompatibleVersion is { } compat
                    ? ModHostCompatibility.ParseVersionOrZero(compat.Version)
                    : new SemanticVersion(0))
                .ThenBy(static c => c.SourceOrder)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Gets the source priority order in the merged catalog.
    /// </summary>
    internal int CatalogSourceOrder { get; private set; }

    /// <summary>
    /// Gets the entry order within its repository index.
    /// </summary>
    internal int CatalogModOrder { get; private set; }

    /// <summary>
    /// Gets all searchable strings for text filtering.
    /// </summary>
    internal IReadOnlyList<string> SearchValues { get; private set; } = [];

    /// <summary>
    /// Gets the probed unsubscribed remote source backing this item, or <see langword="null"/> for tracked mods.
    /// </summary>
    internal ModRemoteSourceProbeResult? EphemeralProbe { get; }

    /// <summary>
    /// Gets whether this presentation backs an ephemeral unsubscribed remote preview rather than a tracked source.
    /// </summary>
    internal bool IsEphemeral => EphemeralProbe is not null;

    /// <summary>
    /// Gets the relative catalog icon reference awaiting asynchronous data-URI resolution, or <see langword="null"/>.
    /// </summary>
    internal string? UnresolvedRelativeIconReference { get; private set; }

    private readonly BindableList<ModNoticeItem> _notices = [];
    private readonly BindableList<ModHeaderMetaItem> _toolTipChips = [];
    private readonly BindableList<ModToolTipNote> _toolTipNotes = [];
    private IReadOnlyDictionary<string, string>? _categoryTitleMap;
    private bool _isHostMutationBlocked;

    /// <summary>
    /// Initializes a presentation object with stable identity <paramref name="id"/>.
    /// </summary>
    public ModItemPresentation(string id, ModRemoteSourceProbeResult? ephemeralProbe = null)
    {
        Id = id;
        EphemeralProbe = ephemeralProbe;
        DisplayName = id;
    }

    /// <summary>
    /// Creates an ephemeral presentation backed by an unsubscribed remote source probe result.
    /// </summary>
    public static ModItemPresentation CreateEphemeralRemotePreview(
        ModRemoteSourceProbeResult probe,
        ModIndexEntry entry,
        ModHostEnvironment? host,
        bool isHostMutationBlocked)
    {
        var index = probe.Index ?? throw new ArgumentException("Remote source probe succeeded without an index.", nameof(probe));
        var syntheticSource = new ModSourceInfo
        {
            Id = probe.SuggestedSourceId ?? probe.NormalizedUrl,
            Url = probe.NormalizedUrl,
            Mirrors = probe.NormalizedMirrors,
            IsEnabled = true,
            IsSignatureRequired = probe.IsSigned,
            PublicKey = probe.PublicKey
        };

        var modOrder = Array.IndexOf(index.Mods, entry);
        var resolvedCatalog = ModCatalogView.CreateResolvedCatalogItem(
            syntheticSource,
            index,
            entry,
            host,
            sourceOrder: int.MaxValue,
            modOrder: modOrder >= 0 ? modOrder : 0,
            activeIndexUri: probe.ActiveIndexUri);

        var presentation = new ModItemPresentation(entry.Id, probe);
        presentation.Update(
            installed: null,
            resolvedCatalog,
            availableCatalogs: [resolvedCatalog],
            configuredSource: null,
            availableUpdateVersion: null,
            catalogView: ModCatalogView.Empty,
            hasSettings: false,
            isHostMutationBlocked: isHostMutationBlocked);
        return presentation;
    }

    /// <summary>
    /// Checks whether <paramref name="sourceId"/> offers this mod in <see cref="AvailableCatalogs"/>.
    /// </summary>
    public bool HasCatalogFromSource(string sourceId) => FindCatalogFromSource(sourceId) is not null;

    /// <summary>
    /// Finds the catalog entry from <paramref name="sourceId"/> in <see cref="AvailableCatalogs"/>, if present.
    /// </summary>
    public ModResolvedCatalogItem? FindCatalogFromSource(string sourceId) =>
        AvailableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, sourceId, StringComparison.Ordinal));

    /// <summary>
    /// Switches the active catalog preview to <paramref name="sourceId"/> while uninstalled.
    /// </summary>
    public bool SelectPreviewCatalog(string sourceId, ModCatalogView catalogView)
    {
        if (IsInstalled || IsEphemeral) return false;

        var matched = FindCatalogFromSource(sourceId);
        if (matched is null) return false;

        SelectedPreviewSourceId = sourceId;
        Update(
            installed: null,
            matched,
            AvailableCatalogs,
            configuredSource: matched.Source,
            availableUpdateVersion: null,
            catalogView,
            hasSettings: false,
            _isHostMutationBlocked);
        return true;
    }

    /// <summary>
    /// Updates the resolved icon URI asynchronously after loading an embedded or relative asset.
    /// </summary>
    public void SetResolvedIconSource(string iconSource)
    {
        UnresolvedRelativeIconReference = null;
        IconSource = iconSource;
    }

    /// <summary>
    /// Updates the host-mutation lock state (for example when persistence reconciliation changes) and notifies dependent bindings.
    /// </summary>
    public void SetHostMutationBlocked(bool isBlocked)
    {
        if (_isHostMutationBlocked == isBlocked) return;

        _isHostMutationBlocked = isBlocked;
        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(CanRollback));
        OnPropertyChanged(nameof(CanToggleEnabled));
    }

    /// <summary>
    /// Updates all state and catalog fields in place without replacing this object reference.
    /// </summary>
    public void Update(
        ModSummary? installed,
        ModResolvedCatalogItem? catalog,
        IReadOnlyList<ModResolvedCatalogItem> availableCatalogs,
        ModSourceInfo? configuredSource,
        string? availableUpdateVersion,
        ModCatalogView catalogView,
        bool hasSettings,
        bool isHostMutationBlocked)
    {
        InstalledSummary = installed;
        AvailableCatalogs = availableCatalogs;
        if (installed is not null)
        {
            SelectedPreviewSourceId = null;
        }

        CatalogEntry = catalog?.Entry;
        CatalogIndex = catalog?.Index;
        CatalogVersion = catalog?.DisplayVersion;
        CatalogSource = catalog?.Source;
        CatalogSourceOrder = catalog?.SourceOrder ?? int.MaxValue;
        CatalogModOrder = catalog?.ModOrder ?? int.MaxValue;
        _categoryTitleMap = catalog?.CategoryTitle;
        _isHostMutationBlocked = isHostMutationBlocked;

        IsInstalled = installed is not null;
        IsEnabled = installed?.IsEnabled ?? false;
        State = installed?.State ?? ModState.Inactive;
        PendingRestartKind = installed?.PendingRestartKind ?? ModPendingRestartKind.None;
        CancelPendingOperationLabelKey = PendingRestartKind switch
        {
            ModPendingRestartKind.Uninstall => new DynamicLocaleKey(LocaleKey.ModPage_CancelUninstallButton_Content),
            ModPendingRestartKind.Update => new DynamicLocaleKey(LocaleKey.ModPage_CancelUpdateButton_Content),
            _ => null
        };
        HasSettings = installed is not null && hasSettings;
        Version = installed?.Version ?? catalog?.DisplayVersion?.Version ?? "0.0.0";
        AvailableUpdateVersion = availableUpdateVersion;
        Author = installed?.Author ?? catalog?.Entry.Author;
        SourceId = installed?.SourceId ?? catalog?.Source.Id ?? string.Empty;
        SourceDisplayNameKey = EphemeralProbe is { } probe
            ? probe.Index?.Title is { Count: > 0 } titleMap && ModLocalizedText.ResolveEntry(titleMap) is { } localizedTitle
                ? new DirectLocaleKey(localizedTitle)
                : new DirectLocaleKey(probe.NormalizedUrl)
            : string.IsNullOrEmpty(SourceId)
                ? DirectLocaleKey.Empty
                : catalogView.CreateSourceNameKey(SourceId);

        var resolvedIcon = ModLocalizedText.ResolveIconSource(
            installed,
            catalog?.Entry,
            catalog?.Source,
            catalog?.ActiveIndexUri);
        IconSource = resolvedIcon;
        UnresolvedRelativeIconReference = !IsEphemeral &&
            resolvedIcon is null &&
            catalog?.Entry.Icon is { Length: > 0 } relativeIcon &&
            !relativeIcon.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
            !relativeIcon.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !relativeIcon.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? relativeIcon
                : null;

        IsLocalDirectory = installed?.SourceId == ModStateRecord.LocalDirectorySourceId;
        LocalDirectoryPath = installed?.LocalDirectoryPath;
        PreviousVersion = installed is { HasRollback: true } ? installed.PreviousVersion : null;
        IsRevoked = installed?.IsRevoked ?? false;
        RevocationAdvisoryUrl = installed?.ActiveRevocation?.AdvisoryUrl;

        var isCompatible = installed is not null || catalog is null || catalog.CompatibleVersion is not null;
        IsCompatible = isCompatible;
        IncompatibilityReason = isCompatible ? null : catalog?.IncompatibilityReason;

        Homepage = installed?.Homepage ?? catalog?.Entry.Homepage;
        RepositoryUrl = installed?.Repository?.Url ?? catalog?.Entry.Repository?.Url;
        LicenseSpdx = installed?.License?.Spdx ?? catalog?.Entry.License?.Spdx;
        Provenance = catalog?.DisplayVersion?.Provenance;
        AbuseReportUrl = SourceId is ModManager.BuiltInSourceId or ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId
            ? null
            : ComputeAbuseReportUrl(
                catalog?.Index,
                Id,
                Version,
                RepositoryUrl ?? Homepage ?? catalog?.DisplayVersion?.Artifact.Url);
        OnPropertyChanged(nameof(HasLicense));
        OnPropertyChanged(nameof(HasResources));

        StatusBadge = ComputeStatusBadge(installed, catalog);
        Verification = ModTrustPresentation.ComputeVerification(Id, SourceId, SourceDisplayNameKey, catalog, configuredSource, EphemeralProbe);
        RebuildNotices(installed, catalog, configuredSource, catalogView);
        CornerBadge = ComputeCornerBadge();
        IsInstalledAndDisabled = IsInstalled && StatusBadge?.Kind == ModStatusBadgeKind.Inactive;
        RefreshLocale();

        OnPropertyChanged(nameof(CanInstall));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(CanRollback));
        OnPropertyChanged(nameof(CanToggleEnabled));
        OnPropertyChanged(nameof(IsIncompatible));
        OnPropertyChanged(nameof(VersionBadgeText));
    }

    /// <summary>
    /// Re-resolves locale-sensitive strings when the application language changes.
    /// </summary>
    public void RefreshLocale()
    {
        DisplayName = ModLocalizedText.Resolve(
            InstalledSummary?.Name ?? CatalogEntry?.Name,
            fallback: Id);
        Description = ModLocalizedText.ResolveEntry(
            InstalledSummary?.Description ?? CatalogEntry?.Description);
        CategoryTitle = _categoryTitleMap is not null
            ? ModLocalizedText.Resolve(_categoryTitleMap, CategoryId ?? string.Empty)
            : null;

        RefreshToolTip();

        var search = new List<string> { Id, DisplayName };
        if (!string.IsNullOrWhiteSpace(Description)) search.Add(Description);
        if (!string.IsNullOrWhiteSpace(Author)) search.Add(Author);
        if (!string.IsNullOrWhiteSpace(SourceId)) search.Add(SourceId);
        if (!string.IsNullOrWhiteSpace(CategoryTitle)) search.Add(CategoryTitle);
        if (CatalogEntry?.Metadata.Keywords is { Length: > 0 } keywords) search.AddRange(keywords);
        SearchValues = search;
    }

    /// <summary>
    /// Gets an optional numeric sort metric declared in repository catalog metadata.
    /// </summary>
    internal double? TryGetSortValue(string key) =>
        CatalogEntry?.Metadata.SortValues.TryGetValue(key, out var value) == true ? value : null;

    private static string? ComputeAbuseReportUrl(
        ModIndex? catalogIndex,
        string modId,
        string version,
        string? sourceUrl)
    {
        var template = catalogIndex?.AbuseReportUrl;
        if (string.IsNullOrWhiteSpace(template)) return null;

        var resolved = template
            .Replace("{modId}", Uri.EscapeDataString(modId), StringComparison.Ordinal)
            .Replace("{version}", Uri.EscapeDataString(version), StringComparison.Ordinal)
            .Replace("{sourceUrl}", Uri.EscapeDataString(sourceUrl ?? string.Empty), StringComparison.Ordinal);

        return Uri.TryCreate(resolved, UriKind.Absolute, out var uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(uri.UserInfo)
                ? uri.AbsoluteUri
                : null;
    }

    private void RefreshToolTip()
    {
        if (!IsInstalled)
        {
            _toolTipChips.Clear();
            _toolTipNotes.Clear();
            return;
        }

        var chips = new List<ModHeaderMetaItem>
        {
            new(
                Verification.Icon,
                Verification.BadgeKey,
                Verification.TextKey,
                Verification.IsTrusted,
                Verification.IsWarning)
        };

        if (!string.IsNullOrWhiteSpace(Author))
        {
            chips.Add(
                new ModHeaderMetaItem(
                    TablerIconKind.User,
                    new DirectLocaleKey(Author),
                    new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Author)));
        }

        if (!string.IsNullOrWhiteSpace(LicenseSpdx))
        {
            chips.Add(
                new ModHeaderMetaItem(
                    TablerIconKind.Scale,
                    new DirectLocaleKey(LicenseSpdx),
                    new DynamicLocaleKey(LocaleKey.ModPage_Metadata_License)));
        }

        if (!string.IsNullOrWhiteSpace(CategoryTitle))
        {
            chips.Add(
                new ModHeaderMetaItem(
                    TablerIconKind.Tag,
                    new DirectLocaleKey(CategoryTitle),
                    new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Category)));
        }

        ModTrustPresentation.AppendSortMetricChips(chips, CatalogIndex, CatalogEntry);
        _toolTipChips.Reset(chips);

        var notes = new List<ModToolTipNote>();
        if (InstalledSummary?.Intent == ModInstallIntent.AutoDependency)
        {
            notes.Add(new ModToolTipNote(TablerIconKind.GitFork, new DynamicLocaleKey(LocaleKey.ModPage_ToolTip_AutoDependency)));
        }

        if (CatalogEntry?.Channels is { Count: > 0 } channels)
        {
            foreach (var (channelName, channelVersion) in channels)
            {
                if (string.Equals(channelName, "stable", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(channelVersion, Version, StringComparison.Ordinal))
                {
                    continue;
                }

                notes.Add(
                    new ModToolTipNote(
                        TablerIconKind.Stack2,
                        new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_ToolTip_ChannelAvailable,
                            new DirectLocaleKey(channelName),
                            new DirectLocaleKey(channelVersion))));
                break;
            }
        }

        if (InstalledSummary is { IsPendingRestart: true } pendingSummary)
        {
            notes.Add(
                new ModToolTipNote(
                    TablerIconKind.Clock,
                    CreatePendingRestartLabelKey(pendingSummary),
                    IsWarning: false));
        }
        else if (_notices.FirstOrDefault(static n => !n.IsInfo) is { } warningOrErrorNotice)
        {
            notes.Add(new ModToolTipNote(warningOrErrorNotice.IconKind, warningOrErrorNotice.SummaryKey, IsWarning: true));
        }

        _toolTipNotes.Reset(notes);
    }

    private static ModStatusBadge? ComputeStatusBadge(ModSummary? installed, ModResolvedCatalogItem? catalog)
    {
        if (installed is null)
        {
            return catalog is { CompatibleVersion: null }
                ? new ModStatusBadge(ModStatusBadgeKind.Warning, new DynamicLocaleKey(LocaleKey.ModPage_IncompatibleBadge))
                : null;
        }

        if (installed.IsRevoked)
        {
            return new ModStatusBadge(
                ModStatusBadgeKind.Error,
                new DynamicLocaleKey(LocaleKey.ModPage_Status_Revoked));
        }

        if (installed.IsPendingRestart)
        {
            return new ModStatusBadge(ModStatusBadgeKind.PendingRestart, CreatePendingRestartLabelKey(installed));
        }

        return installed.State switch
        {
            ModState.Active => new ModStatusBadge(ModStatusBadgeKind.Active, new DynamicLocaleKey(LocaleKey.ModPage_Status_Active)),
            ModState.Initializing or ModState.Stopping => new ModStatusBadge(
                ModStatusBadgeKind.Transitioning,
                new DynamicLocaleKey(LocaleKey.ModPage_Status_Loading)),
            ModState.Failed or ModState.Blocked => new ModStatusBadge(
                ModStatusBadgeKind.Error,
                new DynamicLocaleKey(LocaleKey.ModPage_Status_Error)),
            ModState.Skipped => new ModStatusBadge(ModStatusBadgeKind.Warning, new DynamicLocaleKey(LocaleKey.ModPage_Status_Skipped)),
            _ => new ModStatusBadge(ModStatusBadgeKind.Inactive, new DynamicLocaleKey(LocaleKey.ModPage_Status_Inactive))
        };
    }

    private ModCornerBadge? ComputeCornerBadge()
    {
        if (!IsInstalled) return null;

        if (StatusBadge?.Kind == ModStatusBadgeKind.PendingRestart)
        {
            return new ModCornerBadge(
                ModCornerBadgeKind.PendingRestart,
                TablerIconKind.Clock,
                StatusBadge.TextKey);
        }

        var firstAlertNotice = _notices.FirstOrDefault(static n => !n.IsInfo);
        if (StatusBadge?.Kind == ModStatusBadgeKind.Error)
        {
            return new ModCornerBadge(
                ModCornerBadgeKind.Error,
                IsRevoked ? TablerIconKind.ShieldOff : TablerIconKind.AlertCircle,
                firstAlertNotice?.TitleKey ?? StatusBadge.TextKey);
        }

        if (StatusBadge?.Kind == ModStatusBadgeKind.Warning || firstAlertNotice is not null)
        {
            return new ModCornerBadge(
                ModCornerBadgeKind.Warning,
                TablerIconKind.AlertTriangle,
                firstAlertNotice?.TitleKey ?? StatusBadge?.TextKey);
        }

        if (HasUpdate)
        {
            return new ModCornerBadge(ModCornerBadgeKind.Update, TablerIconKind.ArrowUp, UpdateButtonContentKey);
        }

        return StatusBadge?.Kind switch
        {
            ModStatusBadgeKind.Active => new ModCornerBadge(ModCornerBadgeKind.Active, TablerIconKind.Check, StatusBadge.TextKey),
            ModStatusBadgeKind.Transitioning => new ModCornerBadge(ModCornerBadgeKind.Transitioning, TablerIconKind.Loader, StatusBadge.TextKey),
            _ => new ModCornerBadge(ModCornerBadgeKind.Disabled, TablerIconKind.CircleOff, StatusBadge?.TextKey)
        };
    }

    private static IDynamicLocaleKey CreatePendingRestartLabelKey(ModSummary summary)
    {
        return summary.PendingRestartKind switch
        {
            ModPendingRestartKind.Uninstall => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Uninstall),
            ModPendingRestartKind.Update when summary.PendingOperation?.TargetInstallation is { } targetSlot =>
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_PendingRestart_Update_WithVersion,
                    new DirectLocaleKey(targetSlot.Version)),
            ModPendingRestartKind.Update => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Update),
            ModPendingRestartKind.Enable => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Enable),
            _ => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Disable)
        };
    }

    private void RebuildNotices(
        ModSummary? installed,
        ModResolvedCatalogItem? catalog,
        ModSourceInfo? configuredSource,
        ModCatalogView catalogView)
    {
        var next = new List<ModNoticeItem>();
        if (EphemeralProbe != null)
        {
            var summaryKey = EphemeralProbe.IsSigned
                ? new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_SignedSummary,
                    new DirectLocaleKey(EphemeralProbe.NormalizedUrl))
                : new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_UnsignedSummary,
                    new DirectLocaleKey(EphemeralProbe.NormalizedUrl));
            next.Add(
                new ModNoticeItem(
                    new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_Title),
                    summaryKey,
                    TechnicalDetail: null,
                    IsError: false));
        }
        else if (installed is { SourceId: ModStateRecord.LocalZipSourceId, IsPendingRestart: false } &&
                 PrimaryAdoptionCatalog is { CompatibleVersion: { } adoptVersion } zipAdoption)
        {
            var targetSourceId = zipAdoption.Source.Id;
            var targetSourceNameKey = catalogView.CreateSourceNameKey(targetSourceId);
            var isNewer = ModHostCompatibility.ParseVersionOrZero(adoptVersion.Version) >
                ModHostCompatibility.ParseVersionOrZero(installed.Version);

            if (isNewer)
            {
                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_Notice_LocalZipUpdateAvailable_Title),
                        new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_Notice_LocalZipUpdateAvailable_Summary,
                            targetSourceNameKey,
                            new DirectLocaleKey(adoptVersion.Version),
                            new DirectLocaleKey(installed.Version)),
                        TechnicalDetail: null,
                        IsError: false,
                        SeverityOverride: ModNoticeSeverity.Info,
                        ActionLabelKey: new DynamicLocaleKey(LocaleKey.ModPage_Notice_SwitchAndUpdate_Button),
                        TargetSourceId: targetSourceId));
            }
            else
            {
                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_Notice_LocalZipAdoptable_Title),
                        new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_Notice_LocalZipAdoptable_Summary,
                            targetSourceNameKey,
                            new DirectLocaleKey(adoptVersion.Version)),
                        TechnicalDetail: null,
                        IsError: false,
                        SeverityOverride: ModNoticeSeverity.Info,
                        ActionLabelKey: new DynamicLocaleKey(LocaleKey.ModPage_Notice_SwitchToManaged_Button),
                        TargetSourceId: targetSourceId));
            }
        }
        else if (installed is not null &&
                 configuredSource is null &&
                 !string.IsNullOrWhiteSpace(installed.SourceId) &&
                 installed.SourceId is not (ModManager.BuiltInSourceId or ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId))
        {
            IDynamicLocaleKey? switchLabelKey = null;
            string? targetSourceId = null;
            if (!installed.IsPendingRestart && PrimaryAdoptionCatalog is { CompatibleVersion: not null } missingAdoption)
            {
                targetSourceId = missingAdoption.Source.Id;
                switchLabelKey = new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_Notice_SwitchSourceTo_Button,
                    catalogView.CreateSourceNameKey(targetSourceId));
            }

            next.Add(
                new ModNoticeItem(
                    new DynamicLocaleKey(LocaleKey.ModPage_Notice_MissingSource_Title),
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Notice_MissingSource_Summary,
                        new DirectLocaleKey(installed.SourceId)),
                    TechnicalDetail: null,
                    IsError: false,
                    ActionLabelKey: switchLabelKey,
                    TargetSourceId: targetSourceId));
        }

        if (installed?.ActiveRevocation is { } activeRevocation)
        {
            var localizedReason = ModLocalizedText.Resolve(activeRevocation.Reason, activeRevocation.Id);
            next.Add(
                new ModNoticeItem(
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRevoked),
                    new DirectLocaleKey(localizedReason),
                    TechnicalDetail: $"{activeRevocation.Id} ({activeRevocation.Severity})",
                    IsError: true));
        }

        if (installed?.SkipReason is { } skipReason)
        {
            var (skipTitle, skipSummary) = skipReason == ModSkipReason.UnsupportedPlatform
                ? (
                    new DynamicLocaleKey(LocaleKey.ModPage_SkipReason_UnsupportedPlatform_Title) as IDynamicLocaleKey,
                    new DynamicLocaleKey(LocaleKey.ModPage_SkipReason_UnsupportedPlatform_Detail) as IDynamicLocaleKey
                )
                : (
                    new FormattedDynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic, new DirectLocaleKey(skipReason.ToString())),
                    new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic_Summary)
                );
            next.Add(new ModNoticeItem(skipTitle, skipSummary, TechnicalDetail: null, IsError: false));
        }
        else if (catalog is { CompatibleVersion: null, IncompatibilityReason: { } reasonKey })
        {
            next.Add(
                new ModNoticeItem(
                    new DynamicLocaleKey(LocaleKey.ModPage_IncompatibleBadge),
                    reasonKey,
                    TechnicalDetail: null,
                    IsError: false));
        }

        if (installed is { Diagnostics.Count: > 0 })
        {
            var initFailedDiagnostic = installed.Diagnostics.FirstOrDefault(static d =>
                d.Code is "ModInitializeFailed" or "ModBinaryIncompatible");
            var initCleanupDiagnostic = installed.Diagnostics.FirstOrDefault(static d =>
                string.Equals(d.Code, "ModInitializeCleanupFailed", StringComparison.Ordinal));
            var shouldConsolidateCleanup = initFailedDiagnostic is not null && initCleanupDiagnostic is not null;

            foreach (var diagnostic in installed.Diagnostics)
            {
                if (installed.ActiveRevocation is not null &&
                    string.Equals(diagnostic.Code, "ModRevoked", StringComparison.Ordinal))
                {
                    continue;
                }

                if (shouldConsolidateCleanup && ReferenceEquals(diagnostic, initCleanupDiagnostic))
                {
                    continue;
                }

                var formatted = ModDiagnosticFormatter.Format(diagnostic);
                var notice = new ModNoticeItem(
                    formatted.TitleKey,
                    formatted.SummaryKey,
                    formatted.TechnicalDetail,
                    formatted.IsError);
                if (shouldConsolidateCleanup &&
                    ReferenceEquals(diagnostic, initFailedDiagnostic) &&
                    !string.IsNullOrWhiteSpace(initCleanupDiagnostic?.Detail))
                {
                    var cleanupDetail = initCleanupDiagnostic.Detail.Trim();
                    var combinedDetail = string.IsNullOrWhiteSpace(notice.TechnicalDetail)
                        ? cleanupDetail
                        : $"{notice.TechnicalDetail}\n\n--- Cleanup error ---\n{cleanupDetail}";
                    notice = notice with { TechnicalDetail = combinedDetail };
                }

                next.Add(notice);
            }
        }

        _notices.Reset(next);
    }
}
