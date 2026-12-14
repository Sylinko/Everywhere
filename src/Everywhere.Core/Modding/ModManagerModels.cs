using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding;

/// <summary>
/// Controls which installed mods are eligible to activate during the current application run.
/// </summary>
public enum ModLaunchMode
{
    /// <summary>
    /// Normal startup: activates all enabled built-in, repository, and local development mods.
    /// </summary>
    Normal,

    /// <summary>
    /// Safe mode: activates only built-in mods and suppresses third-party and local development mods.
    /// </summary>
    SafeMode,

    /// <summary>
    /// Emergency diagnostic mode: skips all mod activations while keeping persisted state manageable.
    /// </summary>
    NoMods
}

/// <summary>
/// Explains why the host entered a restricted <see cref="ModLaunchMode"/>.
/// </summary>
public enum ModSafeModeReason
{
    /// <summary>
    /// The host launched normally without restriction.
    /// </summary>
    None,

    /// <summary>
    /// Restricted startup was explicitly requested via command-line arguments (<c>--safe-mode</c> or <c>--no-mods</c>).
    /// </summary>
    CommandLine,

    /// <summary>
    /// Restricted startup was selected automatically or by the user after an unclean crash during the previous run.
    /// </summary>
    CrashRecovery
}

/// <summary>
/// Configures persistent paths, host metadata overrides, official repository defaults, and runtime policy for <see cref="ModManager"/>.
/// </summary>
public sealed record ModManagerOptions
{
    /// <summary>
    /// Gets the launch restriction mode applied to mod activation for this session.
    /// </summary>
    public ModLaunchMode LaunchMode { get; init; } = ModLaunchMode.Normal;

    /// <summary>
    /// Gets why <see cref="LaunchMode"/> entered restricted startup, if applicable.
    /// </summary>
    public ModSafeModeReason SafeModeReason { get; init; } = ModSafeModeReason.None;

    /// <summary>
    /// Gets the optional path to the atomic boot-guard sentinel file (<c>mods-boot.json</c>).
    /// Defaults to the directory containing <see cref="StateFilePath"/>, or <c>~/.everywhere/mods-boot.json</c>.
    /// </summary>
    public string? BootGuardFilePath { get; init; }

    /// <summary>
    /// Gets the optional path to the bounded mod operation audit log (<c>mods-operations.jsonl</c>).
    /// Defaults to the directory containing <see cref="StateFilePath"/>, or <c>~/.everywhere/mods-operations.jsonl</c>.
    /// </summary>
    public string? OperationLogPath { get; init; }

    /// <summary>
    /// Gets how long the application remains ready before clearing the startup boot guard.
    /// Defaults to 10 seconds.
    /// </summary>
    public TimeSpan BootStabilizationDelay { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>
    /// Gets the optional path to <c>mods-state.json</c>. Defaults to <c>~/.everywhere/mods-state.json</c>.
    /// </summary>
    public string? StateFilePath { get; init; }

    /// <summary>
    /// Gets the optional root directory for the immutable extracted package store.
    /// Defaults to the rebuildable application cache under <c>cache/mods</c>.
    /// </summary>
    public string? PackageStoreDirectory { get; init; }

    /// <summary>
    /// Gets the optional root directory for per-mod persistent user data.
    /// Defaults to <c>~/.everywhere/mods-data</c>.
    /// </summary>
    public string? DataDirectory { get; init; }

    /// <summary>
    /// Gets the optional staging directory used while validating incoming packages.
    /// Defaults to <c>cache/mods/staging</c>.
    /// </summary>
    public string? StagingDirectory { get; init; }

    /// <summary>
    /// Gets the optional cache directory for HTTP repository indexes and streamed artifact verification.
    /// Defaults to <c>cache/mods/http-cache</c>.
    /// </summary>
    public string? HttpCacheDirectory { get; init; }

    /// <summary>
    /// Gets an optional override for the host runtime and version environment.
    /// When omitted, metadata is read from <c>mod-host.json</c> under <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public ModHostEnvironment? HostEnvironment { get; init; }

    /// <summary>
    /// Gets an optional override for the shared host assembly catalog passed to <see cref="ModEngine"/>.
    /// When omitted, assemblies are loaded from the deployment's <c>HostReferenceSet</c>.
    /// </summary>
    public HostAssemblyCatalog? HostAssemblyCatalog { get; init; }

    /// <summary>
    /// Gets an optional override for the official repository index URL.
    /// When null, <see cref="ModdingConstants.OfficialSourceUrl"/> is used; an empty value disables the official source.
    /// </summary>
    public string? OfficialSourceUrl { get; init; }

    /// <summary>
    /// Gets an optional override for comma- or whitespace-separated official mirror index URLs.
    /// When null, <see cref="ModdingConstants.OfficialSourceMirrors"/> is used.
    /// </summary>
    public string? OfficialSourceMirrors { get; init; }

    /// <summary>
    /// Gets an optional override for the pinned ECDSA P-256 SPKI public key of the official repository.
    /// When null, <see cref="ModdingConstants.OfficialSourcePublicKey"/> is used; an empty value disables the official source.
    /// </summary>
    public string? OfficialSourcePublicKey { get; init; }

    /// <summary>
    /// Gets the runtime activation and collection policy passed to <see cref="ModEngine"/>.
    /// </summary>
    public ModEngineOptions EngineOptions { get; init; } = new();

    /// <summary>
    /// Gets initial local mod <c>.zip</c> archives or unpacked development directories to import and activate on startup.
    /// </summary>
    public IReadOnlyList<string> InitialDevModPaths { get; init; } = [];

    /// <summary>
    /// Gets whether default built-in mod installation/activation should be suppressed in favor of explicit dev mods.
    /// </summary>
    public bool OnlyDevMods { get; init; }
}

/// <summary>
/// Captures host-owned state and metadata for an installed mod without retaining collectible mod objects.
/// </summary>
public sealed record ModSummary
{
    /// <summary>
    /// Gets the stable lowercase mod identifier.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the currently active installed version.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>
    /// Gets the source identifier or local import marker (<c>local-zip</c> / <c>local-dir</c>).
    /// </summary>
    public required string SourceId { get; init; }

    /// <summary>
    /// Gets whether the user intends this mod to be active.
    /// </summary>
    public bool IsEnabled { get; init; }

    /// <summary>
    /// Gets whether the mod was explicitly installed or automatically pulled as a dependency.
    /// </summary>
    public ModInstallIntent Intent { get; init; }

    /// <summary>
    /// Gets the current runtime activation state.
    /// </summary>
    public ModState State { get; init; }

    /// <summary>
    /// Gets why the mod was skipped when <see cref="State"/> is <see cref="ModState.Skipped"/>.
    /// </summary>
    public ModSkipReason? SkipReason { get; init; }

    /// <summary>
    /// Gets localized display names keyed by BCP 47 language tag.
    /// </summary>
    public IReadOnlyDictionary<string, string> Name { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets localized summary descriptions keyed by BCP 47 language tag.
    /// </summary>
    public IReadOnlyDictionary<string, string> Description { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets localized README relative paths inside the active installation.
    /// </summary>
    public IReadOnlyDictionary<string, string> Readme { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the optional author string declared in <c>mod.json</c>.
    /// </summary>
    public string? Author { get; init; }

    /// <summary>
    /// Gets the resolved filesystem path to the mod's icon inside its active installation, when available.
    /// </summary>
    public string? IconPath { get; init; }

    /// <summary>
    /// Gets the optional homepage URL declared in <c>mod.json</c>.
    /// </summary>
    public string? Homepage { get; init; }

    /// <summary>
    /// Gets the optional source repository metadata declared in <c>mod.json</c>.
    /// </summary>
    public ModRepositoryInfo? Repository { get; init; }

    /// <summary>
    /// Gets the optional license metadata declared in <c>mod.json</c>.
    /// </summary>
    public ModLicense? License { get; init; }

    /// <summary>
    /// Gets the universal or platform-selected entry declaration from <c>mod.json</c>, when available.
    /// </summary>
    public ModEntry? Entry { get; init; }

    /// <summary>
    /// Gets whether a single prior installation slot is retained for rollback.
    /// </summary>
    public bool HasRollback { get; init; }

    /// <summary>
    /// Gets the retained prior version available for rollback, if any.
    /// </summary>
    public string? PreviousVersion { get; init; }

    /// <summary>
    /// Gets a deferred cold-start mutation queued when hot unloading required a restart.
    /// </summary>
    public ModPendingOperation? PendingOperation { get; init; }

    /// <summary>
    /// Gets the unified restart-pending action represented by this mod's state, if any.
    /// </summary>
    public ModPendingRestartKind PendingRestartKind { get; init; }

    /// <summary>
    /// Gets whether this mod has a pending enable, disable, update, or removal waiting for application restart.
    /// </summary>
    public bool IsPendingRestart => PendingRestartKind != ModPendingRestartKind.None;

    /// <summary>
    /// Gets the tracked unpacked development directory when imported from <see cref="ModStateRecord.LocalDirectorySourceId"/>.
    /// </summary>
    public string? LocalDirectoryPath { get; init; }

    /// <summary>
    /// Gets the preferred distribution channel saved for updates.
    /// </summary>
    public string? PreferredChannel { get; init; }

    /// <summary>
    /// Gets an optional pinned version configured for this mod.
    /// </summary>
    public string? PinnedVersion { get; init; }

    /// <summary>
    /// Gets host-owned runtime diagnostics associated with this mod.
    /// </summary>
    public IReadOnlyList<ModDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>
    /// Gets the active security revocation matching this installed version, if any.
    /// </summary>
    public ModRevocationEntry? ActiveRevocation { get; init; }

    /// <summary>
    /// Gets whether this installed mod version is disabled due to an active security revocation.
    /// </summary>
    public bool IsRevoked => ActiveRevocation is not null;
}

/// <summary>
/// Classifies the cold-start change awaiting application restart for an installed mod.
/// </summary>
public enum ModPendingRestartKind
{
    /// <summary>
    /// No restart-pending action is queued for this mod.
    /// </summary>
    None,

    /// <summary>
    /// Enabling this mod will take effect after application restart.
    /// </summary>
    Enable,

    /// <summary>
    /// Disabling this mod will take effect after application restart.
    /// </summary>
    Disable,

    /// <summary>
    /// A staged package update will be applied on the next application restart.
    /// </summary>
    Update,

    /// <summary>
    /// Uninstalling this mod will complete on the next application restart.
    /// </summary>
    Uninstall
}

/// <summary>
/// Describes a configured or built-in mod repository source.
/// </summary>
public sealed record ModSourceInfo
{
    /// <summary>
    /// Gets the unique source identifier.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the index URL, directory path, or built-in URI.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// Gets configured fallback mirror index URLs.
    /// </summary>
    public IReadOnlyList<string> Mirrors { get; init; } = [];

    /// <summary>
    /// Gets whether this source participates in catalog queries and updates.
    /// </summary>
    public bool IsEnabled { get; init; }

    /// <summary>
    /// Gets whether this source is built-in and cannot be removed.
    /// </summary>
    public bool IsBuiltIn { get; init; }

    /// <summary>
    /// Gets whether cryptographic signatures are enforced for indexes and artifacts from this source.
    /// </summary>
    public bool IsSignatureRequired { get; init; }

    /// <summary>
    /// Gets whether the user acknowledged an unsigned custom source warning.
    /// </summary>
    public bool IsUntrustedConfirmed { get; init; }

    /// <summary>
    /// Gets the pinned ECDSA P-256 public key when present.
    /// </summary>
    public string? PublicKey { get; init; }
}

/// <summary>
/// Distinguishes local drag-and-drop or picker import sources.
/// </summary>
public enum ModLocalImportKind
{
    /// <summary>
    /// Packaged <c>.zip</c> archive.
    /// </summary>
    Zip,

    /// <summary>
    /// Unpacked development directory containing <c>mod.json</c>.
    /// </summary>
    Directory
}

/// <summary>
/// Identifies a single local mod archive or directory queued for batch import.
/// </summary>
public sealed record ModLocalImportItem(string Path, ModLocalImportKind Kind);

/// <summary>
/// Captures the fetched catalog index (or load error) for a repository source.
/// </summary>
public sealed record ModSourceCatalogSnapshot(
    ModSourceInfo Source,
    ModIndex? Index,
    string? Error,
    Uri? ActiveIndexUri = null,
    ModRevocationList? Revocations = null);

/// <summary>
/// Classifies the outcome of a high-level <see cref="IModManager"/> operation.
/// </summary>
public enum ModOperationStatus
{
    /// <summary>
    /// The operation completed cleanly without pending restart or unresolved confirmations.
    /// </summary>
    Applied,

    /// <summary>
    /// State was updated, though one or more mods reported diagnostics or initialization failures.
    /// </summary>
    CompletedWithErrors,

    /// <summary>
    /// Active owners could not retire cleanly during hot unload; the change is queued for next startup.
    /// </summary>
    RestartRequired,

    /// <summary>
    /// Explicit user confirmation (EULA/license acceptance or cascading dependents) is required before applying.
    /// </summary>
    ConfirmationRequired,

    /// <summary>
    /// Validation, dependency solving, source lookup, or package import failed before mutation.
    /// </summary>
    Failed
}

/// <summary>
/// Identifies a mod version whose license terms require explicit user acceptance prior to installation or update.
/// </summary>
public sealed record ModLicenseRequirement(
    string ModId,
    string Version,
    string SourceId,
    string Spdx,
    string? LicenseDocumentReference
);

/// <summary>
/// Reports the structured result of a mod installation, update, enablement, uninstall, or source operation.
/// </summary>
public sealed record ModOperationResult
{
    /// <summary>
    /// Gets the overall operation status.
    /// </summary>
    public required ModOperationStatus Status { get; init; }

    /// <summary>
    /// Gets host-owned runtime and validation diagnostics produced by the operation.
    /// </summary>
    public IReadOnlyList<ModDiagnostic> Diagnostics { get; init; } = [];

    /// <summary>
    /// Gets dependent mod IDs that would be impacted when disabling or uninstalling a shared dependency.
    /// </summary>
    public IReadOnlyList<string> AffectedDependents { get; init; } = [];

    /// <summary>
    /// Gets installed-but-disabled dependency mod IDs that would also be enabled when enabling a consumer mod.
    /// </summary>
    public IReadOnlyList<string> AffectedDependencies { get; init; } = [];

    /// <summary>
    /// Gets pending license agreements that must be accepted before proceeding.
    /// </summary>
    public IReadOnlyList<ModLicenseRequirement> PendingLicenses { get; init; } = [];

    /// <summary>
    /// Gets the dependency solver output when planning, installing, updating, or failing on dependency constraints.
    /// </summary>
    public ModSolveResult? SolveResult { get; init; }

    /// <summary>
    /// Gets a human-readable summary message describing the outcome or failure.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// Gets an optional dynamic localization key representing a persistent, language-reactive summary of the outcome.
    /// </summary>
    public IDynamicLocaleKey? MessageKey { get; init; }
}

/// <summary>
/// Captures the result of probing a remote HTTP(S) mod repository index without persisting it locally.
/// </summary>
public sealed record ModRemoteSourceProbeResult
{
    /// <summary>
    /// Gets whether probing and validating the remote index succeeded.
    /// </summary>
    public required bool IsSuccess { get; init; }

    /// <summary>
    /// Gets a diagnostic error message when <see cref="IsSuccess"/> is <see langword="false"/>.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Gets the normalized primary index URL.
    /// </summary>
    public string NormalizedUrl { get; init; } = string.Empty;

    /// <summary>
    /// Gets normalized distinct mirror index URLs.
    /// </summary>
    public string[] NormalizedMirrors { get; init; } = [];

    /// <summary>
    /// Gets the deterministic suggested source ID derived from <see cref="NormalizedUrl"/>.
    /// </summary>
    public string? SuggestedSourceId { get; init; }

    /// <summary>
    /// Gets the validated fetched repository index when <see cref="IsSuccess"/> is <see langword="true"/>.
    /// </summary>
    public ModIndex? Index { get; init; }

    /// <summary>
    /// Gets whether the probed index carries both a public key and verified signature.
    /// </summary>
    public bool IsSigned { get; init; }

    /// <summary>
    /// Gets the ECDSA P-256 public key declared by the probed index, if signed.
    /// </summary>
    public string? PublicKey { get; init; }

    /// <summary>
    /// Gets the active index endpoint URI that answered the probe request.
    /// </summary>
    public Uri? ActiveIndexUri { get; init; }

    /// <summary>
    /// Gets an optional transient document reader backed by the ephemeral probed source for pre-subscription license inspection.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? DocumentReader { get; init; }
}
