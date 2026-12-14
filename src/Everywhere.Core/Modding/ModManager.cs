using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Everywhere.Authentication;
using Everywhere.Chat.Plugins;
using Everywhere.Common;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.Modding.Packaging;
using Everywhere.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Everywhere.Modding;

/// <summary>
/// Manages mod repository sources, offline dependency resolution, immutable package storage, license confirmation,
/// cold-start reconciliation, <c>N=1</c> rollback, and live <see cref="ModEngine"/> activations for the host application.
/// </summary>
public sealed class ModManager : IModManager, IAsyncInitializer, IAsyncDisposable
{
    /// <summary>
    /// Reserved source identifier for mods embedded inside the host distribution.
    /// </summary>
    public const string BuiltInSourceId = "builtin";

    /// <summary>
    /// Reserved source identifier for the build-configured official remote repository.
    /// </summary>
    public const string OfficialSourceId = "official";

    /// <summary>
    /// Named <see cref="HttpClient"/> registered in host DI for mod catalog and artifact downloads.
    /// </summary>
    public const string HttpClientName = "Everywhere.Modding";

    /// <summary>
    /// Maximum number of local mod archives or directories accepted in a single <see cref="ImportLocalBatchAsync"/> call.
    /// </summary>
    public const int MaxLocalBatchImportCount = 100;

    /// <summary>
    /// Returns whether <paramref name="modId"/> from <paramref name="sourceId"/> represents a first-party
    /// Sylinko/Everywhere mod backed by built-in packaging or a signed official repository entry.
    /// </summary>
    public static bool IsOfficialFirstPartyMod(string modId, string sourceId, bool isSigned) =>
        string.Equals(sourceId, BuiltInSourceId, StringComparison.Ordinal) ||
        (string.Equals(sourceId, OfficialSourceId, StringComparison.Ordinal) && isSigned && IsReservedSourceId(modId));

    /// <summary>
    /// Returns whether <paramref name="sourceId"/> matches a system-reserved slot identifier,
    /// the reserved <c>everywhere</c> prefix namespace, or contains <c>sylinko</c> in any position.
    /// </summary>
    internal static bool IsReservedSourceId(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return false;

        var normalized = sourceId.Trim();
        if (string.Equals(normalized, BuiltInSourceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, OfficialSourceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, ModStateRecord.LocalZipSourceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, ModStateRecord.LocalDirectorySourceId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalized.Contains("sylinko", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(normalized, "everywhere", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("everywhere.", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("everywhere-", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("everywhere_", StringComparison.OrdinalIgnoreCase);
    }

    private const int MaxRuntimeFaultDiagnosticsPerMod = 10;
    private static readonly AsyncLocal<ProtectedActivationFrame?> ProtectedActivationFrames = new();

    /// <inheritdoc />
    public ModLaunchMode LaunchMode => _options.LaunchMode;

    /// <inheritdoc />
    public ModSafeModeReason SafeModeReason => _options.SafeModeReason;

    /// <inheritdoc />
    public IReadOnlyList<string> QuarantinedModIds => Volatile.Read(ref _quarantinedModIds);

    /// <inheritdoc />
    public IReadOnlyList<string> RevokedModIds => Volatile.Read(ref _revokedModIds);

    /// <summary>
    /// Gets the latest verified official revocation list persisted by this manager, if any.
    /// </summary>
    public ModRevocationList? OfficialRevocations => Volatile.Read(ref _officialRevocations);

    /// <inheritdoc />
    public ModHostEnvironment? HostEnvironment { get; private set; }

    /// <inheritdoc />
    public bool IsRestartRequired => _isPersistenceReconciliationRequired || (_engine?.IsRestartRequired ?? false);

    /// <inheritdoc />
    public bool IsPersistenceReconciliationRequired => _isPersistenceReconciliationRequired;

    /// <inheritdoc />
    public IReadOnlyList<ModDiagnostic> RestartDiagnostics => Volatile.Read(ref _restartDiagnostics);

    /// <inheritdoc />
    public IReadOnlyList<ModDiagnostic> StartupDiagnostics => Volatile.Read(ref _startupDiagnostics);

    /// <inheritdoc />
    public IReadOnlyList<ModSummary> InstalledMods => Volatile.Read(ref _installedMods);

    /// <inheritdoc />
    public IReadOnlyList<ModSourceInfo> Sources => Volatile.Read(ref _sources);

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Startup;

    /// <inheritdoc />
    public event EventHandler? StateChanged;

    private readonly string _runId = Guid.CreateVersion7().ToString("N");
    private readonly IServiceProvider _services;
    private readonly ModManagerOptions _options;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ModPackageStore _packageStore;
    private readonly ModStateStore _stateStore;
    private readonly ModBootGuard _bootGuard;
    private readonly ModOperationLog _operationLog;
    private readonly Dictionary<string, EmbeddedModSource> _embeddedSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IModRepositorySource> _runtimeSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ModDiagnostic>> _modDiagnostics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ModDiagnostic>> _quarantineDiagnostics = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModRevocationEntry> _activeRevocationsByModId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ModDiagnostic> _revocationDiagnostics = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string SourceId, string Reference), string> _resolvedIconDataUris = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<ModDiagnostic>> _runtimeFaultDiagnostics = new(StringComparer.Ordinal);
    private readonly HashSet<string> _hotDisablePendingRestartIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Lock _stabilizationGate = new();
    private readonly EventHandler<UnhandledExceptionEventArgs> _unhandledExceptionHandler;
    private readonly EventHandler<UnobservedTaskExceptionEventArgs> _unobservedTaskExceptionHandler;

    private ModEngine? _engine;
    private IReadOnlyList<ModSummary> _installedMods = [];
    private IReadOnlyList<InstalledModSnapshot> _installedSnapshots = [];
    private IReadOnlyList<ModSourceInfo> _sources = [];
    private IReadOnlyList<ModDiagnostic> _restartDiagnostics = [];
    private IReadOnlyList<ModDiagnostic> _startupDiagnostics = [];
    private IReadOnlyList<string> _quarantinedModIds = [];
    private IReadOnlyList<string> _revokedModIds = [];
    private ModRevocationList? _officialRevocations;
    private CancellationTokenSource? _stabilizationCts;
    private bool _isFaultHooksSubscribed;
    private bool _isApplicationReady;
    private bool _isInitialized;
    private bool _isPersistenceReconciliationRequired;
    private int _disposeState;

    /// <summary>
    /// Initializes a <see cref="ModManager"/> bound to host services, optional built-in embedded sources, and path/environment overrides.
    /// </summary>
    public ModManager(
        IServiceProvider services,
        ModManagerOptions? options = null,
        IEnumerable<IModRepositorySource>? builtInSources = null,
        HttpClient? httpClient = null)
    {
        _services = services;
        _options = options ?? new ModManagerOptions();

        if (httpClient is not null)
        {
            _httpClient = httpClient;
        }
        else if (services.GetService<IHttpClientFactory>() is { } factory)
        {
            _httpClient = factory.CreateClient(HttpClientName);
        }
        else
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttpClient = true;
        }

        var packageRoot = _options.PackageStoreDirectory ?? RuntimeConstants.EnsureWritableDataFolderPath("mods");
        var dataRoot = _options.DataDirectory ?? Path.Combine(RuntimeConstants.UserFolderPath, "mods-data");
        var stagingRoot = _options.StagingDirectory ?? RuntimeConstants.EnsureCacheFolderPath("mods", "staging");
        var statePath = _options.StateFilePath ?? Path.Combine(RuntimeConstants.UserFolderPath, ModStateStore.DefaultFileName);
        var stateDirectory = _options.StateFilePath is { Length: > 0 } explicitStatePath
            ? Path.GetDirectoryName(Path.GetFullPath(explicitStatePath)) ?? RuntimeConstants.UserFolderPath
            : RuntimeConstants.UserFolderPath;

        _packageStore = new ModPackageStore(packageRoot, dataRoot, stagingRoot);
        _stateStore = new ModStateStore(statePath, _packageStore, ModProtectedStorageCleanup.DeleteKeysForMod);
        _bootGuard = new ModBootGuard(_options.BootGuardFilePath ?? Path.Combine(stateDirectory, ModBootGuard.DefaultFileName));
        _operationLog = new ModOperationLog(_options.OperationLogPath ?? Path.Combine(stateDirectory, ModOperationLog.DefaultFileName));

        _unhandledExceptionHandler = (_, e) =>
        {
            if (e.ExceptionObject is Exception exception && TryAttributeException(exception, out var modId))
            {
                RecordRuntimeFault(modId, "fatal-fault", exception, isTerminating: true);
            }
        };
        _unobservedTaskExceptionHandler = (_, e) =>
        {
            if (TryAttributeException(e.Exception, out var modId))
            {
                RecordRuntimeFault(modId, "unobserved-fault", e.Exception, isTerminating: false);
            }
        };

        if (builtInSources is not null)
        {
            foreach (var source in builtInSources)
            {
                if (source is EmbeddedModSource embedded)
                {
                    _embeddedSources[embedded.Id] = embedded;
                }
                else
                {
                    _runtimeSources[source.Id] = source;
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var shouldRaiseChanged = false;
        var collectedStartupDiagnostics = new List<ModDiagnostic>();
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_isInitialized) return;

            SubscribeFaultHooks();
            TryLoadStateStore();
            var reconcileDiagnostics = await _stateStore.ReconcileStartupAsync(cancellationToken).ConfigureAwait(false);
            RecordDiagnostics(reconcileDiagnostics);

            if (TryResolveHostCatalog(out var hostEnvironment, out var hostCatalog))
            {
                PrepareHostRuntimeBeforeModActivation();
                HostEnvironment = hostEnvironment;
                _engine = new ModEngine(hostCatalog, _services, _options.EngineOptions);
            }

            RebuildSourcesLocked();

            var previousBoot = _bootGuard.TryRead();
            if (LaunchMode == ModLaunchMode.Normal && previousBoot is { IsActive: true, BlamedModId: { Length: > 0 } blamedModId })
            {
                QuarantineBlamedModLocked(blamedModId, previousBoot.BlamedErrorSummary);
                _bootGuard.Clear();
                previousBoot = null;
            }
            else if (LaunchMode != ModLaunchMode.Normal)
            {
                _bootGuard.Clear();
                _operationLog.Append(_runId, "safe-mode", "safe-mode", detail: $"LaunchMode={LaunchMode}; Reason={SafeModeReason}");
            }

            Volatile.Write(ref _officialRevocations, _stateStore.State.OfficialRevocations);
            EnforceOfficialRevocationsLocked(shouldSaveState: true);

            if (_engine is not null)
            {
                if (LaunchMode != ModLaunchMode.NoMods && !_options.OnlyDevMods)
                {
                    await ReconcileEmbeddedSourcesLockedAsync(cancellationToken).ConfigureAwait(false);
                }

                var desired = BuildDesiredDefinitionsLocked();
                if (LaunchMode == ModLaunchMode.Normal)
                {
                    var candidateModIds = desired
                        .AsValueEnumerable()
                        .Where(def => !_stateStore.State.Mods.TryGetValue(def.Id, out var r) ||
                            !string.Equals(r.SourceId, BuiltInSourceId, StringComparison.Ordinal))
                        .Select(static def => def.Id)
                        .ToArray();

                    if (candidateModIds.Length > 0)
                    {
                        var previousUnclean = previousBoot is { IsActive: true } ? previousBoot.ConsecutiveUncleanBoots : 0;
                        _bootGuard.BeginBoot(_runId, candidateModIds, previousUnclean);
                    }
                    else
                    {
                        _bootGuard.MarkBootSucceeded();
                    }
                }

                var applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                RecordApplyResult("startup", applyResult, desired);
                _operationLog.Append(
                    _runId,
                    "startup",
                    ToOperationLogStatus(applyResult.Status),
                    detail: $"Active={applyResult.ActiveModIds.Length}; Mode={LaunchMode}");
            }

            _isInitialized = true;
            RefreshSnapshotsLocked();
            shouldRaiseChanged = true;

            if (Volatile.Read(ref _isApplicationReady) && LaunchMode == ModLaunchMode.Normal)
            {
                ScheduleBootStabilization();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.ForContext<ModManager>().Error("Mod startup failed: {Detail}", exception.ToString());
            collectedStartupDiagnostics.Add(
                new ModDiagnostic
                {
                    ModId = "mod-manager",
                    Code = "ModStartupFailed",
                    Detail = exception.Message
                });
        }
        finally
        {
            _operation.Release();
        }

        if (shouldRaiseChanged)
        {
            OnStateChanged();
        }

        if (LaunchMode != ModLaunchMode.NoMods && _options.InitialDevModPaths.Count > 0)
        {
            var devItems = BuildInitialDevImportItems(_options.InitialDevModPaths, collectedStartupDiagnostics);
            if (devItems.Count > 0)
            {
                var importResult = await ImportLocalBatchAsync(devItems, cancellationToken).ConfigureAwait(false);
                if (importResult.Diagnostics.Count > 0)
                {
                    collectedStartupDiagnostics.AddRange(importResult.Diagnostics);
                }

                if (importResult.Status != ModOperationStatus.Applied && importResult.Diagnostics.Count == 0)
                {
                    collectedStartupDiagnostics.Add(
                        new ModDiagnostic
                        {
                            ModId = "dev-mod",
                            Code = "DevModImportFailed",
                            Detail = importResult.Message ?? "Failed to import one or more dev mods."
                        });
                }
            }
        }

        Volatile.Write(ref _startupDiagnostics, [.. collectedStartupDiagnostics]);
    }

    private List<ModLocalImportItem> BuildInitialDevImportItems(
        IReadOnlyList<string> paths,
        List<ModDiagnostic> startupDiagnostics)
    {
        var items = new List<ModLocalImportItem>(paths.Count);
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;

            var fullPath = Path.GetFullPath(rawPath.Trim().Trim('"'));
            if (Directory.Exists(fullPath))
            {
                items.Add(new ModLocalImportItem(fullPath, ModLocalImportKind.Directory));
            }
            else if (File.Exists(fullPath))
            {
                items.Add(new ModLocalImportItem(fullPath, ModLocalImportKind.Zip));
            }
            else
            {
                var diagnostic = new ModDiagnostic
                {
                    ModId = Path.GetFileName(fullPath),
                    Code = "DevModNotFound",
                    Detail = $"Requested dev mod path '{fullPath}' does not exist.",
                    Arguments = [fullPath]
                };
                startupDiagnostics.Add(diagnostic);
                RecordDiagnostics([diagnostic]);
            }
        }

        return items;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ModSourceCatalogSnapshot>> FetchCatalogsAsync(
        bool shouldForceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        KeyValuePair<ModSourceInfo, IModRepositorySource>[] targets;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            targets = _sources
                .AsValueEnumerable()
                .Where(info => info.IsEnabled && _runtimeSources.ContainsKey(info.Id))
                .Select(info => new KeyValuePair<ModSourceInfo, IModRepositorySource>(info, _runtimeSources[info.Id]))
                .ToArray();
        }
        finally
        {
            _operation.Release();
        }

        var results = new ModSourceCatalogSnapshot[targets.Length];
        await Task.WhenAll(
                targets.Select(async (pair, index) =>
                {
                    try
                    {
                        var indexDocument = await pair.Value.FetchIndexAsync(shouldForceRefresh, cancellationToken).ConfigureAwait(false);
                        var revocations = await pair.Value
                            .FetchRevocationsAsync(indexDocument, shouldForceRefresh, cancellationToken)
                            .ConfigureAwait(false);
                        results[index] = new ModSourceCatalogSnapshot(
                            pair.Key,
                            indexDocument,
                            null,
                            pair.Value.ActiveIndexUri,
                            revocations);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        results[index] = new ModSourceCatalogSnapshot(pair.Key, null, exception.Message);
                    }
                }))
            .ConfigureAwait(false);

        var officialRevocations = results
            .FirstOrDefault(static snapshot => string.Equals(snapshot.Source.Id, OfficialSourceId, StringComparison.Ordinal))
            ?.Revocations;
        if (officialRevocations is not null)
        {
            var shouldRaiseChanged = false;
            await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var current = _stateStore.State.OfficialRevocations;
                if (current is null || officialRevocations.GeneratedAt >= current.GeneratedAt)
                {
                    var isNewerSnapshot = current is null || officialRevocations.GeneratedAt > current.GeneratedAt;
                    _stateStore.State.OfficialRevocations = officialRevocations;
                    Volatile.Write(ref _officialRevocations, officialRevocations);
                    var disabledAny = EnforceOfficialRevocationsLocked(shouldSaveState: true);
                    if (!disabledAny && isNewerSnapshot)
                    {
                        _stateStore.Save();
                    }

                    if (disabledAny && _engine is not null && !_engine.IsRestartRequired)
                    {
                        var desired = BuildDesiredDefinitionsLocked();
                        var applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                        RecordApplyResult("revocation-enforce", applyResult, desired);
                    }

                    if (disabledAny || isNewerSnapshot)
                    {
                        RefreshSnapshotsLocked();
                        shouldRaiseChanged = true;
                    }
                }
            }
            finally
            {
                _operation.Release();
            }

            if (shouldRaiseChanged)
            {
                OnStateChanged();
            }
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<string?> ResolveIconDataUriAsync(
        string sourceId,
        string iconReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(iconReference))
        {
            return null;
        }

        var cacheKey = (sourceId, iconReference);
        if (_resolvedIconDataUris.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        IModRepositorySource? source;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (!_runtimeSources.TryGetValue(sourceId, out source))
            {
                _embeddedSources.TryGetValue(sourceId, out var embedded);
                source = embedded;
            }
        }
        finally
        {
            _operation.Release();
        }

        if (source is null)
        {
            return null;
        }

        var bytes = await source
            .ReadAssetBytesAsync(iconReference, ModIndexFile.MaxExternalIconBytes, cancellationToken)
            .ConfigureAwait(false);
        if (bytes is null or { Length: 0 })
        {
            return null;
        }

        if (!ModIndexFile.TryGetIconMimeType(iconReference, out var mimeType))
        {
            return null;
        }

        var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(bytes)}";
        _resolvedIconDataUris[cacheKey] = dataUri;
        return dataUri;
    }

    /// <inheritdoc />
    public async Task<ModIndexVersion[]?> FetchAllVersionsAsync(
        string sourceId,
        string modId,
        CancellationToken cancellationToken = default)
    {
        IModRepositorySource? source;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            _runtimeSources.TryGetValue(sourceId, out source);
        }
        finally
        {
            _operation.Release();
        }

        if (source is null)
        {
            return null;
        }

        var index = await source.FetchIndexAsync(shouldForceRefresh: false, cancellationToken).ConfigureAwait(false);
        var entry = Array.Find(index.Mods, item => string.Equals(item.Id, modId, StringComparison.Ordinal));
        if (entry is null)
        {
            return null;
        }

        var versions = entry.Versions;
        if (entry.VersionsUrl is not null)
        {
            var catalog = await source.FetchVersionsAsync(entry, cancellationToken).ConfigureAwait(false);
            if (catalog is not null)
            {
                versions = catalog.Versions;
            }
        }

        if (string.Equals(sourceId, OfficialSourceId, StringComparison.Ordinal) &&
            Volatile.Read(ref _officialRevocations) is { Revocations.Length: > 0 } revocations)
        {
            versions = versions
                .Where(version => revocations.FindMatching(modId, version.Version, version.Artifact.Sha256, "disable") is null)
                .ToArray();
        }

        return versions;
    }

    /// <inheritdoc />
    public async Task<string?> ReadDocumentAsync(string sourceId, string documentReference, CancellationToken cancellationToken = default)
    {
        IModRepositorySource? source;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            _runtimeSources.TryGetValue(sourceId, out source);
        }
        finally
        {
            _operation.Release();
        }

        return source is null
            ? null
            : await source.ReadTextDocumentAsync(documentReference, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> ReadInstalledDocumentAsync(string modId, string relativePath, CancellationToken cancellationToken = default)
    {
        string? resolvedPath = null;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_stateStore.TryOpenActiveInstallation(modId, out var installation))
            {
                resolvedPath = PackagePath.Resolve(installation.Directory, relativePath);
            }
        }
        finally
        {
            _operation.Release();
        }

        if (resolvedPath is null || !File.Exists(resolvedPath))
        {
            return null;
        }

        const long maxDocumentBytes = 1024 * 1024;
        await using var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, useAsync: true);
        if (stream.Length > maxDocumentBytes)
        {
            throw new ModValidationException("DocumentTooLarge", $"Installed document '{relativePath}' exceeds {maxDocumentBytes} bytes.");
        }

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> PlanInstallAsync(
        string modId,
        string? preferredSourceId = null,
        string? versionRange = null,
        string? channel = null,
        CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            var plan = await PlanTargetAsync(
                    modId,
                    preferredSourceId,
                    versionRange,
                    channel,
                    acceptedLicenses: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return plan.ImmediateFailure ?? CreatePlanResult(plan);
        }
        finally
        {
            _operation.Release();
        }
    }

    /// <inheritdoc />
    public Task<ModOperationResult> InstallAsync(
        string modId,
        string? preferredSourceId = null,
        string? versionRange = null,
        string? channel = null,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return InstallOrUpdateCoreAsync(
            modId,
            preferredSourceId,
            versionRange,
            channel,
            acceptedLicenses,
            progress,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> UpdateAsync(
        string modId,
        string? versionRange = null,
        string? channel = null,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string? preferredSourceId;
        string? savedChannel;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (!_stateStore.State.Mods.TryGetValue(modId, out var existing))
            {
                return Failed($"Mod '{modId}' is not installed.");
            }

            if (existing.SourceId is ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId)
            {
                return Failed($"Mod '{modId}' is locally imported and cannot be updated from a repository source.");
            }

            preferredSourceId = existing.SourceId;
            savedChannel = channel ?? existing.PreferredChannel ?? "stable";
            versionRange ??= existing.PinnedVersion is not null ? $"[{existing.PinnedVersion}]" : null;
        }
        finally
        {
            _operation.Release();
        }

        return await InstallOrUpdateCoreAsync(
                modId,
                preferredSourceId,
                versionRange,
                savedChannel,
                acceptedLicenses,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> ImportZipAsync(string zipPath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(zipPath);
        if (!File.Exists(fullPath))
        {
            return Failed($"Mod archive '{fullPath}' does not exist.");
        }

        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            await using var stream = File.OpenRead(fullPath);
            var installation = await _packageStore.ImportAsync(stream, cancellationToken).ConfigureAwait(false);
            if (FindActiveDisableRevocationLocked(installation.Manifest.Id, installation.Manifest.Version, installation.PackageSha256) is { } revocation)
            {
                _packageStore.TryRemove(installation);
                return Failed(
                    $"Mod '{installation.Manifest.Id}@{installation.Manifest.Version}' has been revoked ({revocation.Id}).",
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Revoked_CannotInstall,
                        new DirectLocaleKey(installation.Manifest.Id),
                        new DirectLocaleKey(installation.Manifest.Version),
                        new DirectLocaleKey(revocation.Id)));
            }

            result = await CommitLocalInstallationLockedAsync(
                    installation,
                    ModStateRecord.LocalZipSourceId,
                    localDirectoryPath: null,
                    localDirectoryFingerprint: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ModValidationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Failed(exception.Message);
        }
        finally
        {
            _operation.Release();
        }

        if (result.Status is ModOperationStatus.Applied or ModOperationStatus.CompletedWithErrors or ModOperationStatus.RestartRequired)
        {
            _operationLog.Append(_runId, "import-zip", ToOperationLogStatus(result.Status), detail: Path.GetFileName(fullPath));
            OnStateChanged();
        }
        else if (result.Status == ModOperationStatus.Failed)
        {
            _operationLog.Append(_runId, "import-zip", "failed", detail: result.Message);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> ImportDirectoryAsync(string directoryPath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullPath))
        {
            return Failed($"Mod directory '{fullPath}' does not exist.");
        }

        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            var fingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(fullPath, cancellationToken).ConfigureAwait(false);
            var installation = await _packageStore.ImportDirectoryAsync(fullPath, cancellationToken).ConfigureAwait(false);
            result = await CommitLocalInstallationLockedAsync(
                    installation,
                    ModStateRecord.LocalDirectorySourceId,
                    fullPath,
                    fingerprint,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ModValidationException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Failed(exception.Message);
        }
        finally
        {
            _operation.Release();
        }

        if (result.Status is ModOperationStatus.Applied or ModOperationStatus.CompletedWithErrors or ModOperationStatus.RestartRequired)
        {
            _operationLog.Append(_runId, "import-dir", ToOperationLogStatus(result.Status), detail: fullPath);
            OnStateChanged();
        }
        else if (result.Status == ModOperationStatus.Failed)
        {
            _operationLog.Append(_runId, "import-dir", "failed", detail: result.Message);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> ReloadLocalDirectoryAsync(string modId, CancellationToken cancellationToken = default)
    {
        string? trackedDirectory;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (!_stateStore.State.Mods.TryGetValue(modId, out var record) ||
                record.SourceId != ModStateRecord.LocalDirectorySourceId ||
                string.IsNullOrWhiteSpace(record.LocalDirectoryPath))
            {
                return Failed($"Mod '{modId}' is not tracked as an unpacked local development directory.");
            }

            trackedDirectory = record.LocalDirectoryPath;
        }
        finally
        {
            _operation.Release();
        }

        return await ImportDirectoryAsync(trackedDirectory, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> ImportLocalBatchAsync(
        IReadOnlyList<ModLocalImportItem> items,
        CancellationToken cancellationToken = default)
    {
        if (items.Count == 0)
        {
            return new ModOperationResult { Status = ModOperationStatus.Applied };
        }

        if (items.Count > MaxLocalBatchImportCount)
        {
            return Failed($"Cannot import more than {MaxLocalBatchImportCount} mod packages in a single batch.");
        }

        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (HostEnvironment is null || _engine is null)
            {
                return Failed("Mod runtime host descriptor could not be resolved.");
            }

            var stagedById = new Dictionary<string, StagedBatchImport>(StringComparer.Ordinal);
            var batchDiagnostics = new List<ModDiagnostic>();

            try
            {
                await StageBatchItemsAsync(items, stagedById, batchDiagnostics, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CleanupStagedBatch(stagedById.Values);
                throw;
            }

            if (stagedById.Count == 0)
            {
                result = new ModOperationResult
                {
                    Status = ModOperationStatus.Failed,
                    Diagnostics = [.. batchDiagnostics],
                    Message = batchDiagnostics.FirstOrDefault()?.Detail ?? "No valid mod packages were found to import."
                };
                _operationLog.Append(_runId, "import-batch", "failed", detail: result.Message);
                return result;
            }

            result = await CommitStagedLocalImportsLockedAsync(
                    stagedById,
                    batchDiagnostics,
                    "import-batch",
                    cancellationToken)
                .ConfigureAwait(false);

            if (result.Status == ModOperationStatus.Failed)
            {
                _operationLog.Append(_runId, "import-batch", "failed", detail: result.Message);
                return result;
            }

            _operationLog.Append(
                _runId,
                "import-batch",
                ToOperationLogStatus(result.Status),
                detail: $"Imported={stagedById.Count}; Diagnostics={result.Diagnostics.Count}");
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();

        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> SetEnabledAsync(
        string modId,
        bool isEnabled,
        bool shouldCascadeDependents = false,
        bool shouldCascadeDependencies = false,
        CancellationToken cancellationToken = default)
    {
        if (isEnabled)
        {
            return await EnableModAsync(modId, shouldCascadeDependencies, cancellationToken).ConfigureAwait(false);
        }

        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (!_stateStore.State.Mods.TryGetValue(modId, out var record))
            {
                return Failed($"Mod '{modId}' is not installed.");
            }

            if (!record.IsEnabled)
            {
                return new ModOperationResult { Status = ModOperationStatus.Applied };
            }

            var snapshots = BuildInstalledSnapshotsLocked();
            var dependents = ModDependencySolver.GetReverseDependents(modId, snapshots, shouldIncludeDisabled: false);
            if (dependents.Count > 0 && !shouldCascadeDependents)
            {
                return new ModOperationResult
                {
                    Status = ModOperationStatus.ConfirmationRequired,
                    AffectedDependents = dependents,
                    Message = $"Disabling '{modId}' also requires disabling dependent mod(s): {string.Join(", ", dependents)}."
                };
            }

            var excludedIds = new HashSet<string>(dependents, StringComparer.Ordinal) { modId };
            var isEngineRestartRequired = _engine?.IsRestartRequired ?? false;
            if (!isEngineRestartRequired &&
                await TryRejectProtectedSelfRetirementLockedAsync(
                        BuildDesiredDefinitionsLocked(excludedModIds: excludedIds),
                        cancellationToken)
                    .ConfigureAwait(false) is { } selfRetirementFailure)
            {
                return selfRetirementFailure;
            }

            record.IsEnabled = false;
            foreach (var dependentId in dependents)
            {
                if (_stateStore.State.Mods.TryGetValue(dependentId, out var depRecord))
                {
                    depRecord.IsEnabled = false;
                }
            }

            try
            {
                _stateStore.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod state: {exception.Message}");
            }

            if (_engine is not null && !isEngineRestartRequired)
            {
                var preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(excludedIds);
                var desired = BuildDesiredDefinitionsLocked();
                var applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                applyResult = RecordApplyResult("disable", applyResult, desired);
                if (applyResult.Status == ModApplyStatus.RestartRequired)
                {
                    _hotDisablePendingRestartIds.Add(modId);
                    _hotDisablePendingRestartIds.UnionWith(dependents);
                }

                RefreshSnapshotsLocked();
                result = FromApplyResult(applyResult, ignoredPreExistingUnhealthyIds: preExistingUnhealthyIds);
            }
            else
            {
                RefreshSnapshotsLocked();
                result = isEngineRestartRequired
                    ? new ModOperationResult
                    {
                        Status = ModOperationStatus.RestartRequired,
                        Message = $"Disabled '{modId}'; changes will take effect after restarting Everywhere."
                    }
                    : new ModOperationResult { Status = ModOperationStatus.Applied };
            }
        }
        finally
        {
            _operation.Release();
        }

        _operationLog.Append(_runId, "disable", ToOperationLogStatus(result.Status), modId, result.Message);
        OnStateChanged();
        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> UninstallAsync(
        string modId,
        bool shouldDeleteData = false,
        bool shouldCascadeDependents = false,
        bool shouldRemoveOrphanDependencies = false,
        CancellationToken cancellationToken = default)
    {
        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (!_stateStore.State.Mods.TryGetValue(modId, out var existingUninstallRecord))
            {
                return Failed($"Mod '{modId}' is not installed.");
            }

            if (existingUninstallRecord.PendingOperation?.Kind == ModPendingOperationKind.Uninstall)
            {
                return new ModOperationResult
                {
                    Status = ModOperationStatus.RestartRequired,
                    Message = $"Mod '{modId}' is already scheduled for removal on next restart."
                };
            }

            var snapshots = BuildInstalledSnapshotsLocked();
            var dependents = ModDependencySolver.GetReverseDependents(modId, snapshots, shouldIncludeDisabled: true);
            if (dependents.Count > 0 && !shouldCascadeDependents)
            {
                return new ModOperationResult
                {
                    Status = ModOperationStatus.ConfirmationRequired,
                    AffectedDependents = dependents,
                    Message = $"Uninstalling '{modId}' also requires uninstalling dependent mod(s): {string.Join(", ", dependents)}."
                };
            }

            var uninstallIds = new List<string> { modId };
            foreach (var dependentId in dependents)
            {
                if (!uninstallIds.Contains(dependentId, StringComparer.Ordinal))
                {
                    uninstallIds.Add(dependentId);
                }
            }

            if (shouldRemoveOrphanDependencies)
            {
                var orphans = ModDependencySolver.GetOrphanAutoDependencies(uninstallIds.ToHashSet(StringComparer.Ordinal), snapshots);
                foreach (var orphanId in orphans)
                {
                    if (!uninstallIds.Contains(orphanId, StringComparer.Ordinal))
                    {
                        uninstallIds.Add(orphanId);
                    }
                }
            }

            var wasAnyActive = uninstallIds.AsValueEnumerable().Any(id => _stateStore.State.Mods.TryGetValue(id, out var record) && record.IsEnabled);
            var uninstallSet = uninstallIds.ToHashSet(StringComparer.Ordinal);

            ModApplyResult? applyResult = null;
            HashSet<string>? preExistingUnhealthyIds = null;
            var isRestartRequired = _engine?.IsRestartRequired ?? false;
            if (wasAnyActive && _engine is not null && !isRestartRequired)
            {
                var desired = BuildDesiredDefinitionsLocked(excludedModIds: uninstallSet);
                if (await TryRejectProtectedSelfRetirementLockedAsync(desired, cancellationToken).ConfigureAwait(false) is { } selfRetirementFailure)
                {
                    return selfRetirementFailure;
                }

                preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(uninstallSet);
                applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                applyResult = RecordApplyResult("uninstall", applyResult, desired, uninstallSet);
                isRestartRequired = applyResult.Status == ModApplyStatus.RestartRequired || _engine.IsRestartRequired;
            }

            ModOperationResult? persistenceFailure = null;
            try
            {
                foreach (var targetId in uninstallIds)
                {
                    var deleteThisData = shouldDeleteData &&
                        (string.Equals(targetId, modId, StringComparison.Ordinal) ||
                            _stateStore.State.Mods.TryGetValue(targetId, out var r) && r.Intent == ModInstallIntent.AutoDependency);
                    _stateStore.RecordUninstall(targetId, isRestartRequired: isRestartRequired, shouldDeleteData: deleteThisData, shouldSave: false);
                }

                _stateStore.CommitPendingChanges();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (applyResult is not null)
                {
                    persistenceFailure = HandlePostApplyPersistenceFailureLocked("uninstall", exception, applyResult);
                }
                else
                {
                    RefreshSnapshotsLocked();
                    return Failed($"Failed to persist mod state: {exception.Message}");
                }
            }

            if (persistenceFailure is not null)
            {
                result = persistenceFailure;
            }
            else
            {
                RefreshSnapshotsLocked();

                if (isRestartRequired)
                {
                    result = new ModOperationResult
                    {
                        Status = ModOperationStatus.RestartRequired,
                        Diagnostics = applyResult?.Diagnostics ?? [],
                        Message = $"Mod '{modId}' could not be unloaded while active and has been scheduled for removal on next restart."
                    };
                }
                else
                {
                    result = applyResult is null
                        ? new ModOperationResult { Status = ModOperationStatus.Applied }
                        : FromApplyResult(applyResult, ignoredPreExistingUnhealthyIds: preExistingUnhealthyIds);
                }
            }
        }
        finally
        {
            _operation.Release();
        }

        _operationLog.Append(_runId, "uninstall", ToOperationLogStatus(result.Status), modId, result.Message);
        OnStateChanged();
        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> RollbackAsync(string modId, CancellationToken cancellationToken = default)
    {
        ModOperationResult result;
        bool shouldRaiseChanged;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (!_stateStore.State.Mods.TryGetValue(modId, out var record) || record.PreviousInstallation is not { } previousSlot)
            {
                return Failed($"Mod '{modId}' has no retained previous installation to roll back to.");
            }

            var previousDirectory = _stateStore.ResolveSlotDirectory(previousSlot);
            if (FindActiveDisableRevocationLocked(modId, previousSlot.Version, previousSlot.Sha256) is { } revocation)
            {
                return Failed(
                    $"Previous version '{modId}@{previousSlot.Version}' has been revoked ({revocation.Id}) and cannot be restored.",
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Revoked_CannotInstall,
                        new DirectLocaleKey(modId),
                        new DirectLocaleKey(previousSlot.Version),
                        new DirectLocaleKey(revocation.Id)));
            }

            if (!_packageStore.TryOpen(previousDirectory, out var previousInstallation))
            {
                try
                {
                    _stateStore.TryRollback(modId, isRestartRequired: false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    RefreshSnapshotsLocked();
                    return Failed($"Failed to persist mod state: {exception.Message}");
                }

                RefreshSnapshotsLocked();
                shouldRaiseChanged = true;
                result = Failed($"Rollback slot for '{modId}' is missing or corrupted and was cleared.");
            }
            else
            {
                ModApplyResult? applyResult = null;
                HashSet<string>? preExistingUnhealthyIds = null;
                var isRestartRequired = _engine?.IsRestartRequired ?? false;
                if (record.IsEnabled && _engine is not null && !isRestartRequired)
                {
                    var desired = BuildDesiredDefinitionsLocked(
                        overrides: new Dictionary<string, ModInstallation>(StringComparer.Ordinal) { [modId] = previousInstallation });
                    if (await TryRejectProtectedSelfRetirementLockedAsync(desired, cancellationToken).ConfigureAwait(false) is
                        { } selfRetirementFailure)
                    {
                        return selfRetirementFailure;
                    }

                    preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(new HashSet<string>(StringComparer.Ordinal) { modId });
                    applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                    applyResult = RecordApplyResult("rollback", applyResult, desired);
                    isRestartRequired = applyResult.Status == ModApplyStatus.RestartRequired || _engine.IsRestartRequired;
                }

                try
                {
                    var isRolledBack = _stateStore.TryRollback(modId, isRestartRequired);
                    if (!isRolledBack)
                    {
                        shouldRaiseChanged = applyResult is not null;
                        if (shouldRaiseChanged) RefreshSnapshotsLocked();
                        result = Failed($"Failed to roll back '{modId}'.");
                    }
                    else
                    {
                        RefreshSnapshotsLocked();
                        shouldRaiseChanged = true;

                        result = isRestartRequired
                            ? new ModOperationResult
                            {
                                Status = ModOperationStatus.RestartRequired,
                                Diagnostics = applyResult is null
                                    ? []
                                    : FilterOperationDiagnostics(applyResult.Diagnostics, preExistingUnhealthyIds),
                                Message = $"Rollback for '{modId}' requires a restart and has been queued for the next launch."
                            }
                            : applyResult is null
                                ? new ModOperationResult { Status = ModOperationStatus.Applied }
                                : FromApplyResult(applyResult, ignoredPreExistingUnhealthyIds: preExistingUnhealthyIds);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    if (applyResult is not null)
                    {
                        shouldRaiseChanged = true;
                        result = HandlePostApplyPersistenceFailureLocked("rollback", exception, applyResult);
                    }
                    else
                    {
                        RefreshSnapshotsLocked();
                        return Failed($"Failed to persist mod state: {exception.Message}");
                    }
                }
            }
        }
        finally
        {
            _operation.Release();
        }

        if (shouldRaiseChanged)
        {
            _operationLog.Append(_runId, "rollback", ToOperationLogStatus(result.Status), modId, result.Message);
            OnStateChanged();
        }
        return result;
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> CancelPendingOperationAsync(string modId, CancellationToken cancellationToken = default)
    {
        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (!_stateStore.State.Mods.ContainsKey(modId))
            {
                return Failed($"Mod '{modId}' is not installed.");
            }

            try
            {
                if (!_stateStore.TryCancelPendingOperation(modId))
                {
                    return new ModOperationResult { Status = ModOperationStatus.Applied };
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod state: {exception.Message}");
            }

            RefreshSnapshotsLocked();
            result = new ModOperationResult { Status = ModOperationStatus.Applied };
        }
        finally
        {
            _operation.Release();
        }

        _operationLog.Append(_runId, "cancel-pending", ToOperationLogStatus(result.Status), modId, result.Message);
        OnStateChanged();
        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetReverseDependents(string modId, bool shouldIncludeDisabled = false) =>
        ModDependencySolver.GetReverseDependents(modId, Volatile.Read(ref _installedSnapshots), shouldIncludeDisabled);

    /// <inheritdoc />
    public IReadOnlyList<string> GetOrphanAutoDependencies(IReadOnlySet<string> removingModIds) =>
        ModDependencySolver.GetOrphanAutoDependencies(removingModIds, Volatile.Read(ref _installedSnapshots));

    /// <inheritdoc />
    public async Task<ModRemoteSourceProbeResult> ProbeRemoteSourceAsync(
        string url,
        string[]? mirrors = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new ModRemoteSourceProbeResult { IsSuccess = false, ErrorMessage = "Source URL is required." };
        }

        string normalizedUrl;
        string[] normalizedMirrors;
        string suggestedSourceId;
        HttpModSource probeSource;

        try
        {
            (normalizedUrl, normalizedMirrors, suggestedSourceId) = ValidateHttpSourceInputs(url, mirrors, customId: null);
            probeSource = CreateHttpSource(suggestedSourceId, normalizedUrl, normalizedMirrors, isSignatureRequired: false, trustedPublicKey: null);
        }
        catch (ModValidationException exception)
        {
            return new ModRemoteSourceProbeResult { IsSuccess = false, ErrorMessage = exception.Message };
        }

        ModIndex fetchedIndex;
        try
        {
            fetchedIndex = await probeSource.FetchIndexAsync(shouldForceRefresh: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new ModRemoteSourceProbeResult
            {
                IsSuccess = false,
                ErrorMessage = $"Failed to validate repository source '{normalizedUrl}': {exception.Message}"
            };
        }

        var isSigned = !string.IsNullOrWhiteSpace(fetchedIndex.PublicKey) && !string.IsNullOrWhiteSpace(fetchedIndex.Signature);
        return new ModRemoteSourceProbeResult
        {
            IsSuccess = true,
            NormalizedUrl = normalizedUrl,
            NormalizedMirrors = normalizedMirrors,
            SuggestedSourceId = suggestedSourceId,
            Index = fetchedIndex,
            IsSigned = isSigned,
            PublicKey = isSigned ? fetchedIndex.PublicKey : null,
            ActiveIndexUri = probeSource.ActiveIndexUri,
            DocumentReader = probeSource.ReadTextDocumentAsync
        };
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> AddCustomSourceAsync(
        string urlOrPath,
        string? id = null,
        string[]? mirrors = null,
        bool isUntrustedConfirmed = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(urlOrPath))
        {
            return Failed("Source URL or directory path is required.");
        }

        var trimmed = urlOrPath.Trim();
        var isHttp = trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

        string normalizedUrl;
        string[] normalizedMirrors;
        string sourceId;
        IModRepositorySource probeSource;

        try
        {
            if (isHttp)
            {
                (normalizedUrl, normalizedMirrors, sourceId) = ValidateHttpSourceInputs(trimmed, mirrors, id);
                probeSource = CreateHttpSource(sourceId, normalizedUrl, normalizedMirrors, isSignatureRequired: false, trustedPublicKey: null);
            }
            else
            {
                var directoryPath = Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) && fileUri.IsFile
                    ? Path.GetFullPath(fileUri.LocalPath)
                    : Path.GetFullPath(trimmed);
                if (!Directory.Exists(directoryPath))
                {
                    return Failed($"Repository directory '{directoryPath}' does not exist.");
                }

                normalizedUrl = directoryPath;
                normalizedMirrors = [];
                sourceId = string.IsNullOrWhiteSpace(id) ? GenerateSourceId("local", directoryPath) : id.Trim().ToLowerInvariant();
                if (IsReservedSourceId(sourceId) || !ModValidationRules.IsValidIdentifier(sourceId))
                {
                    return Failed($"Source identifier '{sourceId}' is invalid or reserved.");
                }

                probeSource = new LocalDirectoryModSource(sourceId, directoryPath, isSignatureRequired: false, trustedPublicKey: null);
            }
        }
        catch (ModValidationException exception)
        {
            return Failed(exception.Message);
        }

        ModIndex fetchedIndex;
        try
        {
            fetchedIndex = await probeSource.FetchIndexAsync(shouldForceRefresh: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Failed($"Failed to validate repository source '{normalizedUrl}': {exception.Message}");
        }

        var isSigned = !string.IsNullOrWhiteSpace(fetchedIndex.PublicKey) && !string.IsNullOrWhiteSpace(fetchedIndex.Signature);
        if (!isSigned && !isUntrustedConfirmed)
        {
            return new ModOperationResult
            {
                Status = ModOperationStatus.ConfirmationRequired,
                Message = $"Repository '{normalizedUrl}' is unsigned. Confirm adding an untrusted source to continue."
            };
        }

        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_embeddedSources.ContainsKey(sourceId) ||
                string.Equals(sourceId, OfficialSourceId, StringComparison.Ordinal) ||
                _stateStore.State.Sources.AsValueEnumerable().Any(existing =>
                    string.Equals(existing.Id, sourceId, StringComparison.Ordinal) &&
                    existing.IsBuiltIn))
            {
                return Failed($"Built-in source '{sourceId}' cannot be overwritten.");
            }

            var existingIndex = _stateStore.State.Sources.FindIndex(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal));
            var record = new ModSourceRecord
            {
                Id = sourceId,
                Url = normalizedUrl,
                Mirrors = normalizedMirrors,
                IsEnabled = true,
                IsBuiltIn = false,
                IsUntrustedConfirmed = !isSigned && isUntrustedConfirmed,
                PublicKey = isSigned ? fetchedIndex.PublicKey : null
            };

            if (existingIndex >= 0)
            {
                _stateStore.State.Sources[existingIndex] = record;
            }
            else
            {
                _stateStore.State.Sources.Add(record);
            }

            try
            {
                _stateStore.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RebuildSourcesLocked();
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod source configuration: {exception.Message}");
            }

            RebuildSourcesLocked();
            RefreshSnapshotsLocked();
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();
        return new ModOperationResult { Status = ModOperationStatus.Applied };
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> RemoveCustomSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_embeddedSources.ContainsKey(sourceId) || string.Equals(sourceId, OfficialSourceId, StringComparison.Ordinal))
            {
                return Failed($"Built-in source '{sourceId}' cannot be removed.");
            }

            var index = _stateStore.State.Sources.FindIndex(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal));
            if (index < 0)
            {
                return Failed($"Repository source '{sourceId}' was not found.");
            }

            if (_stateStore.State.Sources[index].IsBuiltIn)
            {
                return Failed($"Built-in source '{sourceId}' cannot be removed.");
            }

            _stateStore.State.Sources.RemoveAt(index);
            _runtimeSources.Remove(sourceId);
            try
            {
                _stateStore.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RebuildSourcesLocked();
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod source configuration: {exception.Message}");
            }

            RebuildSourcesLocked();
            RefreshSnapshotsLocked();
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();
        return new ModOperationResult { Status = ModOperationStatus.Applied };
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> SetSourceEnabledAsync(string sourceId, bool isEnabled, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_embeddedSources.ContainsKey(sourceId))
            {
                return Failed($"Built-in source '{sourceId}' is always enabled.");
            }

            var record = _stateStore.State.Sources.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.Ordinal));
            if (record is null)
            {
                return Failed($"Repository source '{sourceId}' was not found.");
            }

            if (record.IsEnabled == isEnabled)
            {
                return new ModOperationResult { Status = ModOperationStatus.Applied };
            }

            record.IsEnabled = isEnabled;
            try
            {
                _stateStore.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RebuildSourcesLocked();
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod source configuration: {exception.Message}");
            }

            RebuildSourcesLocked();
            RefreshSnapshotsLocked();
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();
        return new ModOperationResult { Status = ModOperationStatus.Applied };
    }

    /// <inheritdoc />
    public async Task<ModOperationResult> ReorderSourcesAsync(IReadOnlyList<string> orderedSourceIds, CancellationToken cancellationToken = default)
    {
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
            var existingById = _stateStore.State.Sources.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var reordered = new List<ModSourceRecord>(_stateStore.State.Sources.Count);
            var added = new HashSet<string>(StringComparer.Ordinal);

            foreach (var id in orderedSourceIds)
            {
                if (existingById.TryGetValue(id, out var record) && added.Add(id))
                {
                    reordered.Add(record);
                }
            }

            foreach (var remaining in _stateStore.State.Sources)
            {
                if (added.Add(remaining.Id))
                {
                    reordered.Add(remaining);
                }
            }

            _stateStore.State.Sources = reordered;
            try
            {
                _stateStore.Save();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RebuildSourcesLocked();
                RefreshSnapshotsLocked();
                return Failed($"Failed to persist mod source configuration: {exception.Message}");
            }

            RebuildSourcesLocked();
            RefreshSnapshotsLocked();
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();
        return new ModOperationResult { Status = ModOperationStatus.Applied };
    }

    /// <inheritdoc />
    public IReadOnlyList<ModOperationLogEntry> GetRecentOperations(int maxEntries = 100) =>
        _operationLog.ReadRecent(maxEntries);

    /// <inheritdoc />
    public bool TryAttributeException(Exception exception, [NotNullWhen(true)] out string? modId)
    {
        if (_engine is { } engine)
        {
            return engine.TryAttributeException(exception, out modId);
        }

        modId = null;
        return false;
    }

    /// <inheritdoc />
    public void RecordRuntimeFault(string modId, string kind, Exception exception, bool isTerminating = false)
    {
        var summary = ModBootGuard.FormatErrorSummary(exception);
        _operationLog.Append(_runId, kind, "fault", modId, summary);

        if (isTerminating)
        {
            _bootGuard.RecordFatalFault(_runId, modId, summary);
            return;
        }

        var code = string.Equals(kind, "ui-fault", StringComparison.Ordinal) ? "RuntimeUIFault" : "RuntimeTaskFault";
        var queue = _runtimeFaultDiagnostics.GetOrAdd(modId, static _ => new ConcurrentQueue<ModDiagnostic>());
        queue.Enqueue(new ModDiagnostic { ModId = modId, Code = code, Detail = summary });
        while (queue.Count > MaxRuntimeFaultDiagnosticsPerMod && queue.TryDequeue(out _))
        {
        }

        // Only refresh immediately when the operation lock is uncontended so exception handlers can never deadlock.
        if (_operation.Wait(0))
        {
            try
            {
                RefreshSnapshotsLocked();
            }
            finally
            {
                _operation.Release();
            }

            OnStateChanged();
        }
    }

    /// <inheritdoc />
    public void NotifyApplicationReady()
    {
        Volatile.Write(ref _isApplicationReady, true);
        if (_isInitialized && LaunchMode == ModLaunchMode.Normal)
        {
            ScheduleBootStabilization();
        }
    }

    /// <summary>
    /// Stops and unloads all currently active mods via <see cref="ModStopReason.Unload"/>
    /// without mutating persisted installation state.
    /// </summary>
    public async Task<ModApplyResult> UnloadAllAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);

        ModApplyResult applyResult;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposeState) != 0, this);
            if (_engine is null)
            {
                return new ModApplyResult
                {
                    Status = ModApplyStatus.Applied,
                    ActiveModIds = [],
                    ResidentAssemblyNames = [],
                    Diagnostics = []
                };
            }

            applyResult = await _engine.UnloadAllAsync(cancellationToken).ConfigureAwait(false);
            if (applyResult.Diagnostics.Length > 0 || !IsRestartRequired)
            {
                applyResult = RecordApplyResult("unload-all", applyResult);
            }

            RefreshSnapshotsLocked();
        }
        finally
        {
            _operation.Release();
        }

        OnStateChanged();
        return applyResult;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        CancelBootStabilization();
        UnsubscribeFaultHooks();

        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_engine is not null)
            {
                try
                {
                    await _engine.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    // Failure in an extension must not prevent DI from disposing remaining host services.
                    Log.ForContext<ModManager>().Error("Mod disposal failed: {Detail}", exception.ToString());
                }
            }

            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
        finally
        {
            _operation.Release();
            _bootGuard.MarkBootSucceeded();
        }
    }

    private async Task<ModOperationResult> InstallOrUpdateCoreAsync(
        string modId,
        string? preferredSourceId,
        string? versionRange,
        string? channel,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        ModOperationResult result;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            var plan = await PlanTargetAsync(
                    modId,
                    preferredSourceId,
                    versionRange,
                    channel,
                    acceptedLicenses,
                    cancellationToken)
                .ConfigureAwait(false);

            if (plan.ImmediateFailure is not null)
            {
                return plan.ImmediateFailure;
            }

            if (plan.PendingLicenses.Count > 0)
            {
                return CreatePlanResult(plan);
            }

            result = await ExecuteSolvedPlanLockedAsync(
                    plan,
                    preferredChannel: channel,
                    pinnedVersion: null,
                    acceptedLicenses,
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }

        switch (result.Status)
        {
            case ModOperationStatus.Applied or ModOperationStatus.CompletedWithErrors or ModOperationStatus.RestartRequired:
                _operationLog.Append(_runId, "install", ToOperationLogStatus(result.Status), modId, result.Message);
                OnStateChanged();
                break;
            case ModOperationStatus.Failed:
                _operationLog.Append(_runId, "install", "failed", modId, result.Message);
                break;
        }

        return result;
    }

    private async Task<ModOperationResult> EnableModAsync(
        string modId,
        bool shouldCascadeDependencies,
        CancellationToken cancellationToken)
    {
        ModOperationResult result;
        bool shouldRaiseChanged;
        await _operation.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureEngineInitializedLockedAsync(cancellationToken).ConfigureAwait(false);
            if (_isPersistenceReconciliationRequired)
            {
                return RestartRequiredResult();
            }

            if (!_stateStore.State.Mods.TryGetValue(modId, out var record))
            {
                return Failed($"Mod '{modId}' is not installed.");
            }

            if (_activeRevocationsByModId.TryGetValue(modId, out var activeRevocation) &&
                string.Equals(activeRevocation.Action, "disable", StringComparison.Ordinal))
            {
                return Failed(
                    $"Mod '{modId}' is disabled by security revocation '{activeRevocation.Id}' and cannot be re-enabled.",
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Revoked_CannotEnable,
                        new DirectLocaleKey(modId),
                        new DirectLocaleKey(activeRevocation.Id)));
            }

            if (record.IsEnabled)
            {
                return new ModOperationResult { Status = ModOperationStatus.Applied };
            }

            if (HostEnvironment is not { } hostEnvironment || _engine is not { } engine)
            {
                return Failed("Mod runtime host descriptor could not be resolved.");
            }

            var target = new ModTargetRequirement(
                modId,
                VersionRange: null,
                PreferredChannel: null,
                PreferredSourceId: record.SourceId,
                Intent: record.Intent);

            // Attempt offline resolution first using already-installed dependencies before querying network sources.
            var installed = BuildSolverInstalledSnapshotsLocked(hostEnvironment);
            var offlineSolve = ModDependencySolver.Solve(
                new ModSolveRequest
                {
                    Host = hostEnvironment,
                    Sources = [],
                    Installed = installed,
                    Targets = [target],
                    ShouldKeepInstalledVersions = true
                });

            if (offlineSolve.IsSuccess)
            {
                var disabledDependencies = CollectDisabledDependenciesLocked(offlineSolve, modId);
                if (disabledDependencies.Length > 0 && !shouldCascadeDependencies)
                {
                    return new ModOperationResult
                    {
                        Status = ModOperationStatus.ConfirmationRequired,
                        AffectedDependencies = disabledDependencies,
                        SolveResult = offlineSolve,
                        Message = $"Enabling '{modId}' also requires enabling dependency mod(s): {string.Join(", ", disabledDependencies)}."
                    };
                }

                var additionalEnabledIds = offlineSolve.Packages
                    .AsValueEnumerable()
                    .Select(static pkg => pkg.Id)
                    .ToHashSet(StringComparer.Ordinal);
                var isEngineRestartRequired = engine.IsRestartRequired;
                if (!isEngineRestartRequired &&
                    await TryRejectProtectedSelfRetirementLockedAsync(
                            BuildDesiredDefinitionsLocked(additionalEnabledIds: additionalEnabledIds),
                            cancellationToken)
                        .ConfigureAwait(false) is { } selfRetirementFailure)
                {
                    return selfRetirementFailure;
                }

                foreach (var pkg in offlineSolve.Packages)
                {
                    if (_stateStore.State.Mods.TryGetValue(pkg.Id, out var pkgRecord))
                    {
                        pkgRecord.IsEnabled = true;
                        if (pkgRecord.PendingOperation?.Kind == ModPendingOperationKind.Uninstall)
                        {
                            pkgRecord.PendingOperation = null;
                        }
                    }
                }

                try
                {
                    _stateStore.Save();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    RefreshSnapshotsLocked();
                    return Failed($"Failed to persist mod state: {exception.Message}");
                }

                if (isEngineRestartRequired)
                {
                    RefreshSnapshotsLocked();
                    shouldRaiseChanged = true;
                    result = new ModOperationResult
                    {
                        Status = ModOperationStatus.RestartRequired,
                        Message = $"Enabled '{modId}'; changes will take effect after restarting Everywhere."
                    };
                }
                else
                {
                    var preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(additionalEnabledIds);
                    var desired = BuildDesiredDefinitionsLocked();
                    var applyResult = await engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
                    applyResult = RecordApplyResult("enable", applyResult, desired);
                    RefreshSnapshotsLocked();
                    shouldRaiseChanged = true;
                    result = FromApplyResult(applyResult, ignoredPreExistingUnhealthyIds: preExistingUnhealthyIds);
                }
            }
            else
            {
                var plan = await PlanTargetAsync(
                        modId,
                        preferredSourceId: record.SourceId,
                        versionRange: null,
                        channel: null,
                        acceptedLicenses: null,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (plan.ImmediateFailure is not null)
                {
                    return plan.ImmediateFailure;
                }

                var solve = plan.SolveResult;
                var disabledDependencies = solve is null ? [] : CollectDisabledDependenciesLocked(solve, modId);
                var hasDownloads = solve?.Packages.AsValueEnumerable().Any(static pkg => !pkg.IsAlreadyInstalledVersion) == true;
                if (hasDownloads || plan.PendingLicenses.Count > 0 || disabledDependencies.Length > 0 && !shouldCascadeDependencies)
                {
                    return new ModOperationResult
                    {
                        Status = ModOperationStatus.ConfirmationRequired,
                        AffectedDependencies = disabledDependencies,
                        PendingLicenses = plan.PendingLicenses,
                        SolveResult = solve,
                        Message = hasDownloads
                            ? $"Enabling '{modId}' requires downloading missing dependencies."
                            : plan.PendingLicenses.Count > 0
                                ? "One or more required mods need license acceptance before enabling."
                                : $"Enabling '{modId}' also requires enabling dependency mod(s): {string.Join(", ", disabledDependencies)}."
                    };
                }

                result = await ExecuteSolvedPlanLockedAsync(
                        plan,
                        preferredChannel: record.PreferredChannel,
                        pinnedVersion: record.PinnedVersion,
                        acceptedLicenses: null,
                        progress: null,
                        cancellationToken)
                    .ConfigureAwait(false);
                shouldRaiseChanged =
                    result.Status is ModOperationStatus.Applied or ModOperationStatus.CompletedWithErrors or ModOperationStatus.RestartRequired;
            }
        }
        finally
        {
            _operation.Release();
        }

        if (shouldRaiseChanged)
        {
            _operationLog.Append(_runId, "enable", ToOperationLogStatus(result.Status), modId, result.Message);
            OnStateChanged();
        }
        return result;
    }

    private string[] CollectDisabledDependenciesLocked(ModSolveResult solve, string targetModId) =>
        solve.Packages
            .AsValueEnumerable()
            .Select(static pkg => pkg.Id)
            .Where(id =>
                !string.Equals(id, targetModId, StringComparison.Ordinal) &&
                _stateStore.State.Mods.TryGetValue(id, out var depRecord) &&
                !depRecord.IsEnabled)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private async Task<PlannedOperation> PlanTargetAsync(
        string modId,
        string? preferredSourceId,
        string? versionRange,
        string? channel,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses,
        CancellationToken cancellationToken)
    {
        if (HostEnvironment is null)
        {
            return new PlannedOperation(null, [], [], Failed("Mod runtime host metadata is unavailable."));
        }

        var catalogs = await FetchEnabledCatalogsLockedAsync(shouldForceRefresh: false, cancellationToken).ConfigureAwait(false);
        var installed = BuildSolverInstalledSnapshotsLocked(HostEnvironment);
        var targetRequirements = new ModTargetRequirement[] { new(modId, versionRange, channel, preferredSourceId) };
        var keepInstalled = versionRange is null && channel is null;
        var solveResult = ModDependencySolver.Solve(
            new ModSolveRequest
            {
                Host = HostEnvironment,
                Sources = catalogs,
                Installed = installed,
                Targets = targetRequirements,
                ShouldKeepInstalledVersions = keepInstalled
            });

        if (!solveResult.IsSuccess)
        {
            var hydratedCatalogs = await HydrateColdVersionsForFailureLockedAsync(
                    catalogs,
                    solveResult,
                    modId,
                    cancellationToken)
                .ConfigureAwait(false);
            if (hydratedCatalogs is not null)
            {
                solveResult = ModDependencySolver.Solve(
                    new ModSolveRequest
                    {
                        Host = HostEnvironment,
                        Sources = hydratedCatalogs,
                        Installed = installed,
                        Targets = targetRequirements,
                        ShouldKeepInstalledVersions = keepInstalled
                    });
            }
        }

        if (!solveResult.IsSuccess)
        {
            return new PlannedOperation(
                solveResult,
                [],
                [],
                new ModOperationResult
                {
                    Status = ModOperationStatus.Failed,
                    SolveResult = solveResult,
                    Message = solveResult.FailureSummary ?? $"Dependency resolution failed for '{modId}'."
                });
        }

        var pendingLicenses = CollectPendingLicenses(solveResult.Packages, acceptedLicenses);
        var affectedDependencies = CollectDisabledDependenciesLocked(solveResult, modId);
        return new PlannedOperation(solveResult, pendingLicenses, affectedDependencies, null);
    }

    private IReadOnlyList<ModLicenseRequirement> CollectPendingLicenses(
        IReadOnlyList<ResolvedModPackage> packages,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses)
    {
        var pending = new List<ModLicenseRequirement>();
        foreach (var package in packages)
        {
            var license = package.IndexEntry?.License;
            if (license is null || !license.IsAcceptanceRequired)
            {
                continue;
            }

            if (acceptedLicenses is not null &&
                acceptedLicenses.TryGetValue(package.Id, out var supplied) &&
                string.Equals(supplied.Spdx, license.Spdx, StringComparison.Ordinal))
            {
                continue;
            }

            _stateStore.State.Mods.TryGetValue(package.Id, out var existingRecord);
            if (!ModStateStore.RequiresLicenseAcceptance(existingRecord, license.Spdx, license.IsAcceptanceRequired))
            {
                continue;
            }

            pending.Add(
                new ModLicenseRequirement(
                    package.Id,
                    package.Version,
                    package.SourceId,
                    license.Spdx,
                    package.IndexVersion?.LicenseUrl));
        }

        return pending;
    }

    private async Task<ModOperationResult> ExecuteSolvedPlanLockedAsync(
        PlannedOperation plan,
        string? preferredChannel,
        string? pinnedVersion,
        IReadOnlyDictionary<string, ModAcceptedLicense>? acceptedLicenses,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (plan.SolveResult is not { } solve)
        {
            return Failed("Missing dependency resolution plan.");
        }

        var packagesToInstall = solve.Packages.Where(pkg => !pkg.IsAlreadyInstalledVersion).ToArray();
        var imported = new Dictionary<string, ModInstallation>(StringComparer.Ordinal);
        var overrides = new Dictionary<string, ModInstallation>(StringComparer.Ordinal);

        try
        {
            for (var i = 0; i < packagesToInstall.Length; i++)
            {
                var pkg = packagesToInstall[i];
                if (!_runtimeSources.TryGetValue(pkg.SourceId, out var source) || pkg.IndexVersion is null)
                {
                    CleanupImported(imported.Values);
                    return Failed($"Source '{pkg.SourceId}' is unavailable for '{pkg.Id}@{pkg.Version}'.");
                }

                var packageIndex = i;
                var stepProgress = progress is null
                    ? null
                    : new Progress<double>(fraction =>
                    {
                        var scaled = (packageIndex + Math.Clamp(fraction, 0d, 1d)) / Math.Max(packagesToInstall.Length, 1);
                        progress.Report(scaled);
                    });

                await using var artifactStream = await source.OpenArtifactAsync(pkg.Id, pkg.IndexVersion, stepProgress, cancellationToken).ConfigureAwait(false);
                var installation = await _packageStore.ImportAsync(artifactStream, cancellationToken).ConfigureAwait(false);
                imported[pkg.Id] = installation;
                ModPackagePlanValidator.ValidateImportedPackage(
                    installation,
                    pkg.Id,
                    pkg.Version,
                    pkg.SelectedEntry,
                    pkg.IndexEntry?.License,
                    HostEnvironment!.RuntimeIdentifier);
                overrides[pkg.Id] = installation;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            CleanupImported(imported.Values);
            throw;
        }
        catch (Exception exception)
        {
            CleanupImported(imported.Values);
            return Failed($"Failed to install package: {exception.Message}");
        }

        var extraEnabled = solve.Packages.Select(pkg => pkg.Id).ToHashSet(StringComparer.Ordinal);
        ModApplyResult? applyResult = null;
        HashSet<string>? preExistingUnhealthyIds = null;
        var isRestartRequired = _engine?.IsRestartRequired ?? false;

        if (_engine is not null && !isRestartRequired)
        {
            var desired = BuildDesiredDefinitionsLocked(overrides: overrides, additionalEnabledIds: extraEnabled);
            if (await TryRejectProtectedSelfRetirementLockedAsync(desired, cancellationToken).ConfigureAwait(false) is { } selfRetirementFailure)
            {
                CleanupImported(imported.Values);
                return selfRetirementFailure;
            }

            var targetIds = solve.Packages.AsValueEnumerable().Select(static pkg => pkg.Id).ToHashSet(StringComparer.Ordinal);
            preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(targetIds);
            applyResult = await _engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
            applyResult = RecordApplyResult("install", applyResult, desired);
            isRestartRequired = applyResult.Status == ModApplyStatus.RestartRequired || _engine.IsRestartRequired;
        }

        try
        {
            foreach (var pkg in solve.Packages)
            {
                if (imported.TryGetValue(pkg.Id, out var installation))
                {
                    var wasAlreadyActive = _stateStore.State.Mods.TryGetValue(pkg.Id, out var prevRecord)
                        && prevRecord.ActiveInstallation is not null;
                    _stateStore.RecordInstallOrUpdate(
                        pkg.Id,
                        installation,
                        pkg.SourceId,
                        pkg.Intent,
                        isRestartRequired: isRestartRequired && wasAlreadyActive,
                        channel: pkg.Intent == ModInstallIntent.Explicit ? preferredChannel : null,
                        pinnedVersion: pkg.Intent == ModInstallIntent.Explicit ? pinnedVersion : null,
                        shouldSave: false);
                }
                else if (_stateStore.State.Mods.TryGetValue(pkg.Id, out var existing))
                {
                    existing.IsEnabled = true;
                    if (existing.PendingOperation?.Kind == ModPendingOperationKind.Uninstall)
                    {
                        existing.PendingOperation = null;
                    }

                    if (pkg.Intent == ModInstallIntent.Explicit)
                    {
                        existing.Intent = ModInstallIntent.Explicit;
                    }
                }

                if (acceptedLicenses is not null && acceptedLicenses.TryGetValue(pkg.Id, out var license))
                {
                    _stateStore.RecordLicenseAcceptance(
                        pkg.Id,
                        license.Spdx,
                        license.TextSha256,
                        license.AcceptedAtUnixSeconds > 0 ? license.AcceptedAtUnixSeconds : null,
                        shouldSave: false);
                }
            }

            _stateStore.CommitPendingChanges();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (applyResult is not null)
            {
                return HandlePostApplyPersistenceFailureLocked("install", exception, applyResult, solve);
            }

            CleanupImported(imported.Values);
            RefreshSnapshotsLocked();
            return Failed($"Failed to persist mod state: {exception.Message}");
        }

        RefreshSnapshotsLocked();

        if (isRestartRequired)
        {
            return new ModOperationResult
            {
                Status = ModOperationStatus.RestartRequired,
                Diagnostics = applyResult is null ? [] : FilterOperationDiagnostics(applyResult.Diagnostics, preExistingUnhealthyIds),
                SolveResult = solve,
                Message = "Changes were staged and require a restart to finish unloading replaced mods."
            };
        }

        return applyResult is null
            ? new ModOperationResult { Status = ModOperationStatus.Applied, SolveResult = solve }
            : FromApplyResult(applyResult, solve, preExistingUnhealthyIds);
    }

    private Task<ModOperationResult> CommitLocalInstallationLockedAsync(
        ModInstallation installation,
        string sourceId,
        string? localDirectoryPath,
        string? localDirectoryFingerprint,
        CancellationToken cancellationToken)
    {
        if (HostEnvironment is null)
        {
            _packageStore.TryRemove(installation);
            return Task.FromResult(Failed("Mod runtime host descriptor could not be resolved."));
        }

        var stagedById = new Dictionary<string, StagedBatchImport>(1, StringComparer.Ordinal)
        {
            [installation.Manifest.Id] = new(
                installation,
                sourceId,
                localDirectoryPath,
                localDirectoryFingerprint)
        };

        return CommitStagedLocalImportsLockedAsync(stagedById, [], "import", cancellationToken);
    }

    private async Task<ModOperationResult> CommitStagedLocalImportsLockedAsync(
        Dictionary<string, StagedBatchImport> stagedById,
        List<ModDiagnostic> batchDiagnostics,
        string operationName,
        CancellationToken cancellationToken)
    {
        if (HostEnvironment is null || _engine is not { } engine)
        {
            CleanupStagedBatch(stagedById.Values);
            return Failed("Mod runtime host descriptor could not be resolved.");
        }

        var overrides = new Dictionary<string, ModInstallation>(stagedById.Count, StringComparer.Ordinal);
        var enabledSet = new HashSet<string>(stagedById.Keys, StringComparer.Ordinal);
        foreach (var (modId, staged) in stagedById)
        {
            overrides[modId] = staged.Installation;
        }

        ModApplyResult? applyResult = null;
        HashSet<string>? preExistingUnhealthyIds = null;
        var isRestartRequired = engine.IsRestartRequired;
        if (!isRestartRequired)
        {
            var desired = BuildDesiredDefinitionsLocked(overrides: overrides, additionalEnabledIds: enabledSet);
            if (await TryRejectProtectedSelfRetirementLockedAsync(desired, cancellationToken).ConfigureAwait(false) is { } selfRetirementFailure)
            {
                CleanupStagedBatch(stagedById.Values);
                return selfRetirementFailure;
            }

            preExistingUnhealthyIds = CapturePreExistingUnhealthyIdsLocked(enabledSet);
            applyResult = await engine.ApplyAsync(desired, cancellationToken).ConfigureAwait(false);
            applyResult = RecordApplyResult(operationName, applyResult, desired);
            isRestartRequired = applyResult.Status == ModApplyStatus.RestartRequired || engine.IsRestartRequired;
        }

        try
        {
            foreach (var (modId, staged) in stagedById)
            {
                var wasAlreadyActive = _stateStore.State.Mods.TryGetValue(modId, out var existingRecord) && existingRecord.ActiveInstallation is not null;
                _stateStore.RecordInstallOrUpdate(
                    modId,
                    staged.Installation,
                    staged.SourceId,
                    ModInstallIntent.Explicit,
                    isRestartRequired: isRestartRequired && wasAlreadyActive,
                    localDirectoryPath: staged.LocalDirectoryPath,
                    localDirectoryFingerprint: staged.LocalDirectoryFingerprint,
                    shouldSave: false);
            }

            _stateStore.CommitPendingChanges();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return HandlePostApplyPersistenceFailureLocked(operationName, exception, applyResult);
        }

        RefreshSnapshotsLocked();

        var restartMessage = string.Equals(operationName, "import", StringComparison.Ordinal) && stagedById.Count == 1
            ? $"Updated local package for '{stagedById.Keys.First()}' will activate on next launch."
            : "Imported packages were staged and require a restart to finish updating active mods.";

        if (applyResult is null)
        {
            return new ModOperationResult
            {
                Status = ModOperationStatus.RestartRequired,
                Diagnostics = [.. batchDiagnostics],
                Message = restartMessage
            };
        }

        return FromApplyResult(
            applyResult,
            ignoredPreExistingUnhealthyIds: preExistingUnhealthyIds,
            leadingDiagnostics: batchDiagnostics,
            isRestartRequired: isRestartRequired,
            restartMessage: restartMessage,
            shouldPopulateErrorMessage: true);
    }

    private async Task EnsureStateLoadedLockedAsync(CancellationToken cancellationToken)
    {
        if (_isInitialized) return;

        TryLoadStateStore();
        var diagnostics = await _stateStore.ReconcileStartupAsync(cancellationToken).ConfigureAwait(false);
        RecordDiagnostics(diagnostics);

        if (_engine is null && TryResolveHostCatalog(out var hostEnvironment, out var hostCatalog))
        {
            PrepareHostRuntimeBeforeModActivation();
            HostEnvironment = hostEnvironment;
            _engine = new ModEngine(hostCatalog, _services, _options.EngineOptions);
        }

        RebuildSourcesLocked();
        _isInitialized = true;
        RefreshSnapshotsLocked();
    }

    private async Task EnsureEngineInitializedLockedAsync(CancellationToken cancellationToken)
    {
        await EnsureStateLoadedLockedAsync(cancellationToken).ConfigureAwait(false);
        if (_engine is null || HostEnvironment is null)
        {
            throw new InvalidOperationException("Mod runtime host descriptor could not be resolved.");
        }
    }

    private void TryLoadStateStore()
    {
        try
        {
            _stateStore.Load();
        }
        catch (Exception exception) when (exception is IOException or JsonException or ModValidationException)
        {
            Log.ForContext<ModManager>().Warning("Failed to load mods-state.json; starting with empty state: {Detail}", exception.Message);
        }
    }

    private bool TryResolveHostCatalog([NotNullWhen(true)] out ModHostEnvironment? environment, [NotNullWhen(true)] out HostAssemblyCatalog? catalog)
    {
        if (_options is { HostEnvironment: { } explicitEnv, HostAssemblyCatalog: { } explicitCatalog })
        {
            environment = explicitEnv;
            catalog = explicitCatalog;
            return true;
        }

        try
        {
            var references = new HostReferenceSet(AppContext.BaseDirectory);
            var descriptor = references.Descriptor;
            environment = new ModHostEnvironment(
                descriptor.RuntimeIdentifier,
                descriptor.HostVersion,
                descriptor.ModApiVersion,
                descriptor.Framework);
            catalog = new HostAssemblyCatalog(references.RuntimeAssemblies.Values);
            return true;
        }
        catch (Exception exception) when (exception is ModValidationException or IOException)
        {
            Log.ForContext<ModManager>().Warning("Mod host descriptor is unavailable; mod loading disabled: {Detail}", exception.Message);
            environment = null;
            catalog = null;
            return false;
        }
    }

    private void RebuildSourcesLocked()
    {
        _runtimeSources.Clear();

        var builtInRecords = new Dictionary<string, ModSourceRecord>(StringComparer.Ordinal);
        foreach (var (id, embedded) in _embeddedSources)
        {
            _runtimeSources[id] = embedded;
            builtInRecords[id] = new ModSourceRecord
            {
                Id = id,
                Url = $"embedded://{id}",
                IsEnabled = true,
                IsBuiltIn = true,
                IsUntrustedConfirmed = false,
                PublicKey = embedded.TrustedPublicKey
            };
        }

        var officialSource = TryCreateOfficialHttpSource(out var officialRecord);
        if (officialSource is not null && officialRecord is not null)
        {
            var existingOfficial = _stateStore.State.Sources.FirstOrDefault(s => string.Equals(s.Id, OfficialSourceId, StringComparison.Ordinal));
            if (existingOfficial is not null)
            {
                officialRecord.IsEnabled = existingOfficial.IsEnabled;
            }

            _runtimeSources[OfficialSourceId] = officialSource;
            builtInRecords[OfficialSourceId] = officialRecord;
        }

        var reconciled = new List<ModSourceRecord>(_stateStore.State.Sources.Count + builtInRecords.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // Preserve user-saved priority order for active built-in and custom sources.
        foreach (var stored in _stateStore.State.Sources)
        {
            if (builtInRecords.TryGetValue(stored.Id, out var refreshedBuiltIn))
            {
                if (seenIds.Add(stored.Id))
                {
                    reconciled.Add(refreshedBuiltIn);
                }

                continue;
            }

            if (stored.IsBuiltIn || !seenIds.Add(stored.Id))
            {
                // Built-in source that is currently absent/disabled by build config (e.g. unconfigured official URL/key) is hidden cleanly.
                continue;
            }

            if (TryCreateCustomSource(stored, out var customSource))
            {
                _runtimeSources[stored.Id] = customSource;
                reconciled.Add(stored);
            }
        }

        // Prepend newly discovered built-in sources that were not yet present in mods-state.json.
        var insertIndex = 0;
        foreach (var id in _embeddedSources.Keys.Order(StringComparer.Ordinal))
        {
            if (seenIds.Add(id))
            {
                reconciled.Insert(insertIndex++, builtInRecords[id]);
            }
        }

        if (builtInRecords.TryGetValue(OfficialSourceId, out var newOfficial) && seenIds.Add(OfficialSourceId))
        {
            reconciled.Insert(insertIndex, newOfficial);
        }

        _stateStore.State.Sources = reconciled;

        _sources = reconciled
            .AsValueEnumerable()
            .Where(record => _runtimeSources.ContainsKey(record.Id))
            .Select(record => new ModSourceInfo
            {
                Id = record.Id,
                Url = record.Url,
                Mirrors = record.Mirrors,
                IsEnabled = record.IsEnabled,
                IsBuiltIn = record.IsBuiltIn,
                IsSignatureRequired = _runtimeSources[record.Id].IsSignatureRequired,
                IsUntrustedConfirmed = record.IsUntrustedConfirmed,
                PublicKey = record.PublicKey
            })
            .ToArray();
    }

    private HttpModSource? TryCreateOfficialHttpSource(out ModSourceRecord? record)
    {
        record = null;
        var url = (_options.OfficialSourceUrl ?? ModdingConstants.OfficialSourceUrl).Trim();
        var publicKey = (_options.OfficialSourcePublicKey ?? ModdingConstants.OfficialSourcePublicKey).Trim();
        var mirrorsRaw = _options.OfficialSourceMirrors ?? ModdingConstants.OfficialSourceMirrors;

        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(publicKey))
        {
            return null;
        }

        var mirrors = mirrorsRaw
            .Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .AsValueEnumerable()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        try
        {
            var source = CreateHttpSource(OfficialSourceId, url, mirrors, isSignatureRequired: true, trustedPublicKey: publicKey);
            record = new ModSourceRecord
            {
                Id = OfficialSourceId,
                Url = url,
                Mirrors = mirrors,
                IsEnabled = true,
                IsBuiltIn = true,
                IsUntrustedConfirmed = false,
                PublicKey = publicKey
            };
            return source;
        }
        catch (Exception exception) when (exception is ModValidationException or UriFormatException)
        {
            Log.ForContext<ModManager>().Warning("Official remote mod source configuration is invalid and was disabled: {Detail}", exception.Message);
            return null;
        }
    }

    private bool TryCreateCustomSource(ModSourceRecord record, [NotNullWhen(true)] out IModRepositorySource? source)
    {
        try
        {
            var isSignatureRequired = record.PublicKey is not null || !record.IsUntrustedConfirmed;
            var isHttp = record.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                record.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (isHttp)
            {
                source = CreateHttpSource(record.Id, record.Url, record.Mirrors, isSignatureRequired, record.PublicKey);
                return true;
            }

            source = new LocalDirectoryModSource(record.Id, record.Url, isSignatureRequired, record.PublicKey);
            return true;
        }
        catch (Exception exception) when (exception is ModValidationException or UriFormatException)
        {
            Log.ForContext<ModManager>().Warning("Ignoring invalid custom mod source '{SourceId}': {Detail}", record.Id, exception.Message);
            source = null;
            return false;
        }
    }

    private HttpModSource CreateHttpSource(
        string id,
        string primaryUrl,
        IReadOnlyList<string> mirrors,
        bool isSignatureRequired,
        string? trustedPublicKey)
    {
        var mirrorUris = mirrors.AsValueEnumerable().Select(static mirror => new Uri(mirror, UriKind.Absolute)).ToArray();
        var cacheDirectory = _options.HttpCacheDirectory ?? RuntimeConstants.EnsureCacheFolderPath("mods", "http-cache");
        return new HttpModSource(
            _httpClient,
            new HttpModSourceOptions
            {
                Id = id,
                PrimaryIndexUri = new Uri(primaryUrl, UriKind.Absolute),
                MirrorIndexUris = mirrorUris,
                CacheDirectory = cacheDirectory,
                IsSignatureRequired = isSignatureRequired,
                TrustedPublicKey = trustedPublicKey
            });
    }

    private async Task ReconcileEmbeddedSourcesLockedAsync(CancellationToken cancellationToken)
    {
        if (HostEnvironment is null) return;

        foreach (var (_, source) in _embeddedSources.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            ModIndex index;
            try
            {
                index = await source.FetchIndexAsync(shouldForceRefresh: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is ModValidationException or IOException)
            {
                Log.ForContext<ModManager>().Warning("Failed to read built-in mod index '{SourceId}': {Detail}", source.Id, exception.Message);
                continue;
            }

            var indexById = index.Mods.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var newlyClaimed = _stateStore.ClaimDefaultEnabledMods(index);
            foreach (var modId in newlyClaimed)
            {
                if (_stateStore.State.Mods.ContainsKey(modId) || !indexById.TryGetValue(modId, out var entry))
                {
                    continue;
                }

                if (SelectBestCompatibleVersion(entry, HostEnvironment) is not { } version)
                {
                    continue;
                }

                if (ModStateStore.RequiresLicenseAcceptance(null, entry.License?.Spdx, entry.License?.IsAcceptanceRequired ?? false))
                {
                    continue;
                }

                await using var stream = await source.OpenArtifactAsync(modId, version, progress: null, cancellationToken).ConfigureAwait(false);
                var installation = await _packageStore.ImportAsync(stream, cancellationToken).ConfigureAwait(false);
                try
                {
                    var expectedEntry = ModPlatformSelector.Select(version.Entry, HostEnvironment.RuntimeIdentifier)
                        ?? throw new ModValidationException(
                            "ArtifactManifestMismatch",
                            $"Built-in '{modId}@{version.Version}' has no compatible entry.");
                    ModPackagePlanValidator.ValidateImportedPackage(
                        installation,
                        modId,
                        version.Version,
                        expectedEntry,
                        entry.License,
                        HostEnvironment.RuntimeIdentifier);
                }
                catch (ModValidationException exception)
                {
                    _packageStore.TryRemove(installation);
                    Log.ForContext<ModManager>().Warning("Built-in mod '{ModId}' failed plan verification: {Detail}", modId, exception.Message);
                    continue;
                }

                _stateStore.RecordInstallOrUpdate(
                    modId,
                    installation,
                    source.Id,
                    ModInstallIntent.Explicit,
                    isRestartRequired: false,
                    channel: "stable");
            }

            foreach (var (modId, record) in _stateStore.State.Mods.ToArray())
            {
                if (!string.Equals(record.SourceId, source.Id, StringComparison.Ordinal) ||
                    record.PendingOperation is not null ||
                    !indexById.TryGetValue(modId, out var entry))
                {
                    continue;
                }

                if (SelectBestCompatibleVersion(entry, HostEnvironment, record.PinnedVersion) is not { } targetVersion)
                {
                    continue;
                }

                var shouldUpgrade = !_stateStore.TryOpenActiveInstallation(modId, out var currentInstall) ||
                    ModCompatibility.ParseVersion(targetVersion.Version) > ModCompatibility.ParseVersion(currentInstall.Manifest.Version);

                if (!shouldUpgrade)
                {
                    continue;
                }

                var wasEnabled = record.IsEnabled;
                var intent = record.Intent;
                await using var stream =
                    await source.OpenArtifactAsync(modId, targetVersion, progress: null, cancellationToken).ConfigureAwait(false);
                var upgradedInstall = await _packageStore.ImportAsync(stream, cancellationToken).ConfigureAwait(false);
                try
                {
                    var expectedEntry = ModPlatformSelector.Select(targetVersion.Entry, HostEnvironment.RuntimeIdentifier)
                        ?? throw new ModValidationException(
                            "ArtifactManifestMismatch",
                            $"Built-in '{modId}@{targetVersion.Version}' has no compatible entry.");
                    ModPackagePlanValidator.ValidateImportedPackage(
                        upgradedInstall,
                        modId,
                        targetVersion.Version,
                        expectedEntry,
                        entry.License,
                        HostEnvironment.RuntimeIdentifier);
                }
                catch (ModValidationException exception)
                {
                    _packageStore.TryRemove(upgradedInstall);
                    Log.ForContext<ModManager>()
                        .Warning("Built-in mod '{ModId}' upgrade failed plan verification: {Detail}", modId, exception.Message);
                    continue;
                }

                _stateStore.RecordInstallOrUpdate(
                    modId,
                    upgradedInstall,
                    source.Id,
                    intent,
                    isRestartRequired: false,
                    channel: record.PreferredChannel,
                    shouldSave: false);

                if (!wasEnabled && _stateStore.State.Mods.TryGetValue(modId, out var updatedRecord))
                {
                    // Preserve explicit user disablement across automatic built-in upgrades and cache repairs.
                    updatedRecord.IsEnabled = false;
                }

                _stateStore.CommitPendingChanges();
            }
        }
    }

    private static ModIndexVersion? SelectBestCompatibleVersion(ModIndexEntry entry, ModHostEnvironment host, string? pinnedVersion = null)
    {
        var hostVersion = ModCompatibility.ParseVersion(host.HostVersion);
        var modApiVersion = ModCompatibility.ParseVersion(host.ModApiVersion);
        entry.Channels.TryGetValue("stable", out var stableVersion);

        return entry.Versions
            .AsValueEnumerable()
            .Where(version => pinnedVersion is null || string.Equals(version.Version, pinnedVersion, StringComparison.Ordinal))
            .Where(version => IsVersionHostCompatible(version, host.RuntimeIdentifier, hostVersion, modApiVersion, host.HostFramework))
            .OrderByDescending(version => stableVersion is not null && string.Equals(version.Version, stableVersion, StringComparison.Ordinal))
            .ThenByDescending(version => ModCompatibility.ParseVersion(version.Version))
            .FirstOrDefault();
    }

    private static bool IsVersionHostCompatible(
        ModIndexVersion version,
        string runtimeIdentifier,
        SemanticVersion hostVersion,
        SemanticVersion modApiVersion,
        string hostFramework)
    {
        var selected = ModPlatformSelector.Select(version.Entry, runtimeIdentifier);
        return selected is not null && IsEntryHostCompatible(selected, hostVersion, modApiVersion, hostFramework);
    }

    private static bool IsEntryHostCompatible(
        UniversalModEntry selected,
        SemanticVersion hostVersion,
        SemanticVersion modApiVersion,
        string hostFramework)
    {
        if (!SemanticVersionRange.TryParse(selected.ModApiVersion, out var apiRange) || !apiRange.Contains(modApiVersion))
        {
            return false;
        }

        if (selected.HostVersion is not null &&
            (!SemanticVersionRange.TryParse(selected.HostVersion, out var hostRange) || !hostRange.Contains(hostVersion)))
        {
            return false;
        }

        return ModCompatibility.IsFrameworkCompatible(hostFramework, selected.Framework);
    }

    private async Task<IReadOnlyList<ModSourceCatalogEntry>> FetchEnabledCatalogsLockedAsync(
        bool shouldForceRefresh,
        CancellationToken cancellationToken)
    {
        var active = _stateStore.State.Sources
            .AsValueEnumerable()
            .Where(record => record.IsEnabled && _runtimeSources.ContainsKey(record.Id))
            .Select(record => (record.Id, Source: _runtimeSources[record.Id]))
            .ToArray();

        var entries = new ModSourceCatalogEntry?[active.Length];
        var revocations = _stateStore.State.OfficialRevocations;
        await Task.WhenAll(
                active.Select(async (item, index) =>
                {
                    try
                    {
                        var fetched = await item.Source.FetchIndexAsync(shouldForceRefresh, cancellationToken).ConfigureAwait(false);
                        entries[index] = new ModSourceCatalogEntry(
                            item.Id,
                            FilterRevokedCatalogEntries(item.Id, fetched, revocations));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        Log.ForContext<ModManager>().Warning("Failed to fetch index from source '{SourceId}': {Detail}", item.Id, exception.Message);
                    }
                }))
            .ConfigureAwait(false);

        return entries.OfType<ModSourceCatalogEntry>().ToArray();
    }

    private async Task<IReadOnlyList<ModSourceCatalogEntry>?> HydrateColdVersionsForFailureLockedAsync(
        IReadOnlyList<ModSourceCatalogEntry> catalogs,
        ModSolveResult failedSolve,
        string targetModId,
        CancellationToken cancellationToken)
    {
        var candidateModIds = new HashSet<string>(StringComparer.Ordinal) { targetModId };
        foreach (var conflict in failedSolve.Conflicts)
        {
            if (!string.IsNullOrWhiteSpace(conflict.DependencyId))
            {
                candidateModIds.Add(conflict.DependencyId);
            }

            if (!string.IsNullOrWhiteSpace(conflict.ConsumerId))
            {
                candidateModIds.Add(conflict.ConsumerId);
            }
        }

        var updatedAny = false;
        var nextCatalogs = new List<ModSourceCatalogEntry>(catalogs.Count);
        var revocations = _stateStore.State.OfficialRevocations;

        foreach (var catalog in catalogs)
        {
            if (!_runtimeSources.TryGetValue(catalog.SourceId, out var source))
            {
                nextCatalogs.Add(catalog);
                continue;
            }

            var modifiedEntries = false;
            var nextMods = new ModIndexEntry[catalog.Index.Mods.Length];
            for (var i = 0; i < catalog.Index.Mods.Length; i++)
            {
                var modEntry = catalog.Index.Mods[i];
                if (candidateModIds.Contains(modEntry.Id) && modEntry.VersionsUrl is not null)
                {
                    try
                    {
                        var coldCatalog = await source.FetchVersionsAsync(modEntry, cancellationToken).ConfigureAwait(false);
                        if (coldCatalog is { Versions.Length: > 0 })
                        {
                            var mergedVersions = string.Equals(catalog.SourceId, OfficialSourceId, StringComparison.Ordinal) && revocations is not null
                                ? coldCatalog.Versions
                                    .AsValueEnumerable()
                                    // ReSharper disable once AccessToModifiedClosure
                                    .Where(v => revocations.FindMatching(modEntry.Id, v.Version, v.Artifact.Sha256, "disable") is null)
                                    .ToArray()
                                : coldCatalog.Versions;
                            if (mergedVersions.Length > 0)
                            {
                                modEntry = modEntry with { Versions = mergedVersions };
                                modifiedEntries = true;
                                updatedAny = true;
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        Log.ForContext<ModManager>().Warning(
                            "Failed hydrating cold versions for '{ModId}' from '{SourceId}': {Detail}",
                            modEntry.Id,
                            catalog.SourceId,
                            exception.Message);
                    }
                }

                nextMods[i] = modEntry;
            }

            nextCatalogs.Add(modifiedEntries ? catalog with { Index = catalog.Index with { Mods = nextMods } } : catalog);
        }

        return updatedAny ? nextCatalogs : null;
    }

    private static ModIndex FilterRevokedCatalogEntries(
        string sourceId,
        ModIndex index,
        ModRevocationList? officialRevocations)
    {
        if (!string.Equals(sourceId, OfficialSourceId, StringComparison.Ordinal) ||
            officialRevocations is not { Revocations.Length: > 0 })
        {
            return index;
        }

        var changed = false;
        var nextMods = new List<ModIndexEntry>(index.Mods.Length);
        foreach (var entry in index.Mods)
        {
            var keptVersions = entry.Versions
                .AsValueEnumerable()
                .Where(version => officialRevocations.FindMatching(entry.Id, version.Version, version.Artifact.Sha256, "disable") is null)
                .ToArray();

            if (keptVersions.Length == entry.Versions.Length)
            {
                nextMods.Add(entry);
                continue;
            }

            changed = true;
            if (keptVersions.Length == 0 && entry.VersionsUrl is null)
            {
                continue;
            }

            var keptSet = keptVersions.AsValueEnumerable().Select(static v => v.Version).ToHashSet(StringComparer.Ordinal);
            var nextChannels = entry.Channels
                .AsValueEnumerable()
                .Where(pair => keptSet.Contains(pair.Value))
                .ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
            nextMods.Add(entry with { Versions = keptVersions, Channels = nextChannels });
        }

        return changed ? index with { Mods = [.. nextMods] } : index;
    }

    private IReadOnlyList<ModDefinition> BuildDesiredDefinitionsLocked(
        IReadOnlyDictionary<string, ModInstallation>? overrides = null,
        IReadOnlySet<string>? additionalEnabledIds = null,
        IReadOnlySet<string>? excludedModIds = null
    )
    {
        if (LaunchMode == ModLaunchMode.NoMods)
        {
            return [];
        }

        var host = HostEnvironment;
        if (host is null) return [];

        var definitions = new List<ModDefinition>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (modId, record) in _stateStore.State.Mods.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (excludedModIds is not null && excludedModIds.Contains(modId))
            {
                continue;
            }

            if (LaunchMode == ModLaunchMode.SafeMode &&
                !string.Equals(record.SourceId, BuiltInSourceId, StringComparison.Ordinal))
            {
                continue;
            }

            var isEnabled = record.IsEnabled || additionalEnabledIds is not null && additionalEnabledIds.Contains(modId);
            if (!isEnabled)
            {
                continue;
            }

            ModInstallation? installation;
            if (overrides is not null && overrides.TryGetValue(modId, out var overrideInstall))
            {
                installation = overrideInstall;
            }
            else if (!_stateStore.TryOpenActiveInstallation(modId, out installation))
            {
                continue;
            }

            definitions.Add(
                new ModDefinition(
                    installation,
                    _packageStore.GetDataDirectory(installation),
                    host.RuntimeIdentifier,
                    host.HostVersion,
                    host.ModApiVersion,
                    host.HostFramework));
            emitted.Add(modId);
        }

        if (overrides is not null)
        {
            foreach (var (modId, overrideInstall) in overrides)
            {
                if (excludedModIds is not null && excludedModIds.Contains(modId) || !emitted.Add(modId))
                {
                    continue;
                }

                if (LaunchMode == ModLaunchMode.SafeMode &&
                    (!_stateStore.State.Mods.TryGetValue(modId, out var overrideRecord) ||
                        !string.Equals(overrideRecord.SourceId, BuiltInSourceId, StringComparison.Ordinal)))
                {
                    continue;
                }

                definitions.Add(
                    new ModDefinition(
                        overrideInstall,
                        _packageStore.GetDataDirectory(overrideInstall),
                        host.RuntimeIdentifier,
                        host.HostVersion,
                        host.ModApiVersion,
                        host.HostFramework));
            }
        }

        return definitions;
    }

    private IReadOnlyList<InstalledModSnapshot> BuildInstalledSnapshotsLocked()
    {
        var host = HostEnvironment;
        var snapshots = new List<InstalledModSnapshot>(_stateStore.State.Mods.Count);
        foreach (var (modId, record) in _stateStore.State.Mods)
        {
            var version = record.ActiveInstallation?.Version ?? "0.0.0";
            UniversalModEntry? selected = null;

            if (_stateStore.TryOpenActiveInstallation(modId, out var installation))
            {
                version = installation.Manifest.Version;
                if (host is not null)
                {
                    selected = ModPlatformSelector.Select(installation.Manifest, host.RuntimeIdentifier);
                }
            }

            snapshots.Add(
                new InstalledModSnapshot(
                    modId,
                    version,
                    record.SourceId,
                    record.IsEnabled,
                    record.Intent,
                    selected));
        }

        return snapshots;
    }

    /// <summary>
    /// Builds solver candidate snapshots while treating already-blocked, host-incompatible, or platform-skipped
    /// mods as isolated entries rather than mandatory solver roots that would block unrelated operations.
    /// </summary>
    private IReadOnlyList<InstalledModSnapshot> BuildSolverInstalledSnapshotsLocked(ModHostEnvironment hostEnvironment)
    {
        var hostVersion = ModCompatibility.ParseVersion(hostEnvironment.HostVersion);
        var modApiVersion = ModCompatibility.ParseVersion(hostEnvironment.ModApiVersion);
        var runtimeById = _engine?.Mods.ToDictionary(info => info.Id, StringComparer.Ordinal);
        var snapshots = BuildInstalledSnapshotsLocked();
        var result = new List<InstalledModSnapshot>(snapshots.Count);

        foreach (var snapshot in snapshots)
        {
            var isEligibleByLaunchMode = LaunchMode switch
            {
                ModLaunchMode.NoMods => false,
                ModLaunchMode.SafeMode => string.Equals(snapshot.SourceId, BuiltInSourceId, StringComparison.Ordinal),
                _ => true
            };
            var isAlreadyUnhealthy = runtimeById is not null &&
                runtimeById.TryGetValue(snapshot.Id, out var runtimeInfo) &&
                runtimeInfo.State is ModState.Blocked or ModState.Failed;
            var isSolverRoot =
                snapshot.IsEnabled &&
                isEligibleByLaunchMode &&
                snapshot.Entry is not null &&
                IsEntryHostCompatible(snapshot.Entry, hostVersion, modApiVersion, hostEnvironment.HostFramework) &&
                !isAlreadyUnhealthy;

            result.Add(snapshot with { IsEnabled = isSolverRoot });
        }

        return result;
    }

    private void RefreshSnapshotsLocked()
    {
        var runtimeById = _engine?.Mods.ToDictionary(info => info.Id, StringComparer.Ordinal)
            ?? new Dictionary<string, ModInfo>(StringComparer.Ordinal);

        var isEngineRestartRequired = _engine?.IsRestartRequired ?? false;
        var summaries = new List<ModSummary>(_stateStore.State.Mods.Count);
        foreach (var (modId, record) in _stateStore.State.Mods.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var hasInstall = _stateStore.TryOpenActiveInstallation(modId, out var installation);
            var isInstallationMissing = !hasInstall;
            var runtime = runtimeById.GetValueOrDefault(modId);
            var version = installation?.Manifest.Version ?? record.ActiveInstallation?.Version ?? "0.0.0";
            var manifest = installation?.Manifest;

            string? iconPath = null;
            if (hasInstall && installation is not null && manifest?.Icon is not null)
            {
                var candidate = PackagePath.Resolve(installation.Directory, manifest.Icon);
                if (File.Exists(candidate))
                {
                    iconPath = candidate;
                }
            }

            var hasRollback = record.PreviousInstallation is { } previousSlot &&
                _packageStore.TryOpen(_stateStore.ResolveSlotDirectory(previousSlot), out _);

            summaries.Add(
                new ModSummary
                {
                    Id = modId,
                    Version = version,
                    SourceId = record.SourceId,
                    IsEnabled = record.IsEnabled,
                    Intent = record.Intent,
                    State = isInstallationMissing && record.IsEnabled ? ModState.Failed : runtime?.State ?? ModState.Inactive,
                    SkipReason = runtime?.SkipReason,
                    Name = manifest?.Name ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Description = manifest?.Description ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Readme = manifest?.Readme ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Author = manifest?.Author,
                    IconPath = iconPath,
                    Homepage = manifest?.Homepage,
                    Repository = manifest?.Repository,
                    License = manifest?.License,
                    Entry = manifest?.Entry,
                    HasRollback = hasRollback,
                    PreviousVersion = hasRollback ? record.PreviousInstallation?.Version : null,
                    PendingOperation = record.PendingOperation,
                    PendingRestartKind = ResolvePendingRestartKind(
                        record,
                        runtime,
                        isEngineRestartRequired,
                        _hotDisablePendingRestartIds.Contains(modId)),
                    LocalDirectoryPath = record.LocalDirectoryPath,
                    PreferredChannel = record.PreferredChannel,
                    PinnedVersion = record.PinnedVersion,
                    Diagnostics = MergeDiagnosticsLocked(modId, isInstallationMissing),
                    ActiveRevocation = _activeRevocationsByModId.GetValueOrDefault(modId)
                });
        }

        Volatile.Write(ref _installedSnapshots, BuildInstalledSnapshotsLocked());
        Volatile.Write(ref _installedMods, summaries.ToArray());
    }

    private static ModPendingRestartKind ResolvePendingRestartKind(
        ModStateRecord record,
        ModInfo? runtime,
        bool isEngineRestartRequired,
        bool isHotDisablePending)
    {
        if (record.PendingOperation is { } pending)
        {
            return pending.Kind switch
            {
                ModPendingOperationKind.Uninstall => ModPendingRestartKind.Uninstall,
                ModPendingOperationKind.Update => ModPendingRestartKind.Update,
                _ => ModPendingRestartKind.None
            };
        }

        if (!isEngineRestartRequired)
        {
            return ModPendingRestartKind.None;
        }

        if (record.IsEnabled)
        {
            return runtime is null || !runtime.IsEnabled
                ? ModPendingRestartKind.Enable
                : ModPendingRestartKind.None;
        }

        return runtime?.IsEnabled == true || isHotDisablePending
            ? ModPendingRestartKind.Disable
            : ModPendingRestartKind.None;
    }

    private ModDiagnostic[] MergeDiagnosticsLocked(string modId, bool isInstallationMissing)
    {
        var list = new List<ModDiagnostic>();
        if (_revocationDiagnostics.TryGetValue(modId, out var revoked))
        {
            list.Add(revoked);
        }

        if (_quarantineDiagnostics.TryGetValue(modId, out var quarantined))
        {
            list.AddRange(quarantined);
        }

        if (_modDiagnostics.TryGetValue(modId, out var runtime))
        {
            list.AddRange(runtime);
        }

        if (_runtimeFaultDiagnostics.TryGetValue(modId, out var faults))
        {
            list.AddRange(faults);
        }

        if (isInstallationMissing && !list.Any(static d => string.Equals(d.Code, "InstallationMissing", StringComparison.Ordinal)))
        {
            list.Add(
                new ModDiagnostic
                {
                    ModId = modId,
                    Code = "InstallationMissing",
                    Detail = $"Cached installation for mod '{modId}' could not be opened.",
                    Arguments = [modId]
                });
        }

        return list.Count == 0 ? [] : [.. list];
    }

    private void SubscribeFaultHooks()
    {
        if (_isFaultHooksSubscribed)
        {
            return;
        }

        Entrance.UnhandledExceptionFilter += _unhandledExceptionHandler;
        Entrance.UnobservedTaskExceptionFilter += _unobservedTaskExceptionHandler;
        _isFaultHooksSubscribed = true;
    }

    private void UnsubscribeFaultHooks()
    {
        if (!_isFaultHooksSubscribed)
        {
            return;
        }

        Entrance.UnhandledExceptionFilter -= _unhandledExceptionHandler;
        Entrance.UnobservedTaskExceptionFilter -= _unobservedTaskExceptionHandler;
        _isFaultHooksSubscribed = false;
    }

    private void QuarantineBlamedModLocked(string blamedModId, string? errorSummary)
    {
        if (!_stateStore.State.Mods.TryGetValue(blamedModId, out var blamedRecord) || !blamedRecord.IsEnabled)
        {
            return;
        }

        var snapshots = BuildInstalledSnapshotsLocked();
        var dependents = ModDependencySolver.GetReverseDependents(blamedModId, snapshots, shouldIncludeDisabled: false);
        var quarantined = new List<string> { blamedModId };

        blamedRecord.IsEnabled = false;
        RecordQuarantineDiagnostic(
            blamedModId,
            "CrashQuarantined",
            errorSummary ?? "Disabled automatically after causing an unhandled crash during the previous session.");

        foreach (var dependentId in dependents)
        {
            if (_stateStore.State.Mods.TryGetValue(dependentId, out var dependentRecord) && dependentRecord.IsEnabled)
            {
                dependentRecord.IsEnabled = false;
                quarantined.Add(dependentId);
                RecordQuarantineDiagnostic(
                    dependentId,
                    "DependencyCrashQuarantined",
                    $"Disabled automatically because required dependency '{blamedModId}' was quarantined after crashing.");
            }
        }

        _stateStore.Save();
        Volatile.Write(ref _quarantinedModIds, [.. quarantined]);
        _operationLog.Append(_runId, "quarantine", "quarantined", blamedModId, errorSummary);
        Log.ForContext<ModManager>()
            .Warning(
                "Automatically quarantined mod '{ModId}' (cascaded: {Cascaded}) after fatal fault in previous session.",
                blamedModId,
                dependents);
    }

    private void RecordQuarantineDiagnostic(string modId, string code, string detail)
    {
        if (!_quarantineDiagnostics.TryGetValue(modId, out var list))
        {
            list = [];
            _quarantineDiagnostics.Add(modId, list);
        }

        list.Add(new ModDiagnostic { ModId = modId, Code = code, Detail = detail });
    }

    private ModRevocationEntry? FindActiveDisableRevocationLocked(string modId, string? version, string? sha256) =>
        _stateStore.State.OfficialRevocations?.FindMatching(modId, version, sha256, "disable");

    private bool EnforceOfficialRevocationsLocked(bool shouldSaveState)
    {
        _activeRevocationsByModId.Clear();
        _revocationDiagnostics.Clear();

        var revocations = _stateStore.State.OfficialRevocations;
        if (revocations is not { Revocations.Length: > 0 })
        {
            Volatile.Write(ref _revokedModIds, []);
            return false;
        }

        var disabledAny = false;
        var revokedIds = new List<string>();
        foreach (var (modId, record) in _stateStore.State.Mods.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (string.Equals(record.SourceId, BuiltInSourceId, StringComparison.Ordinal))
            {
                continue;
            }

            var activeVersion = record.ActiveInstallation?.Version;
            var activeSha = record.ActiveInstallation?.Sha256;
            var match = revocations.FindMatching(modId, activeVersion, activeSha, "disable");
            if (match is null) continue;

            _activeRevocationsByModId[modId] = match;
            revokedIds.Add(modId);

            var reason = ModLocalizedText.Resolve(match.Reason, match.Id);
            _revocationDiagnostics[modId] = new ModDiagnostic
            {
                ModId = modId,
                Code = "ModRevoked",
                Detail = reason,
                Arguments = [modId, match.Id]
            };

            if (record.IsEnabled)
            {
                record.IsEnabled = false;
                disabledAny = true;
                _operationLog.Append(_runId, "revoke", "disabled", modId, $"{match.Id}: {reason}");
                Log.ForContext<ModManager>().Warning("Disabled revoked mod '{ModId}' ({RevocationId}): {Reason}", modId, match.Id, reason);
            }
        }

        if (disabledAny && shouldSaveState)
        {
            _stateStore.Save();
        }

        Volatile.Write(ref _revokedModIds, [.. revokedIds]);
        return disabledAny;
    }

    private void ScheduleBootStabilization()
    {
        CancellationTokenSource? cts = null;
        var shouldMarkImmediately = false;

        lock (_stabilizationGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                return;
            }

            DisposeHelper.CancelAndDisposeToDefault(ref _stabilizationCts);

            if (_options.BootStabilizationDelay <= TimeSpan.Zero)
            {
                shouldMarkImmediately = true;
            }
            else
            {
                cts = new CancellationTokenSource();
                _stabilizationCts = cts;
            }
        }

        if (shouldMarkImmediately)
        {
            _bootGuard.MarkBootSucceeded();
            return;
        }

        if (cts is not null)
        {
            MarkBootSucceededAfterDelayAsync(_options.BootStabilizationDelay, cts.Token).Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        }
    }

    private async Task MarkBootSucceededAfterDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            if (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposeState) == 0)
            {
                _bootGuard.MarkBootSucceeded();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelBootStabilization()
    {
        lock (_stabilizationGate)
        {
            DisposeHelper.CancelAndDisposeToDefault(ref _stabilizationCts);
        }
    }

    private static string ToOperationLogStatus(ModOperationStatus status) => status switch
    {
        ModOperationStatus.Applied => "applied",
        ModOperationStatus.CompletedWithErrors => "completed-with-errors",
        ModOperationStatus.RestartRequired => "restart-required",
        ModOperationStatus.ConfirmationRequired => "confirmation-required",
        _ => "failed"
    };

    private static string ToOperationLogStatus(ModApplyStatus status) => status switch
    {
        ModApplyStatus.Applied => "applied",
        ModApplyStatus.RestartRequired => "restart-required",
        _ => "completed-with-errors"
    };

    private ModApplyResult RecordApplyResult(
        string operation,
        ModApplyResult result,
        IReadOnlyList<ModDefinition>? appliedDesired = null,
        IReadOnlySet<string>? removedModIds = null)
    {
        var logger = Log.ForContext<ModManager>();
        logger.Information("Mod {Operation}: {Status}; active mods: {Mods}", operation, result.Status, result.ActiveModIds);

        var diagnostics = EnrichApplyDiagnosticsLocked(result.Diagnostics, appliedDesired, removedModIds);
        _modDiagnostics.Clear();
        RecordDiagnostics(diagnostics);
        if (result.Status == ModApplyStatus.RestartRequired)
        {
            Volatile.Write(ref _restartDiagnostics, [.. diagnostics]);
        }

        foreach (var diagnostic in diagnostics)
        {
            logger.Warning("Mod {ModId} {Code}: {Detail}", diagnostic.ModId, diagnostic.Code, diagnostic.Detail);
        }

        if (_engine is not null)
        {
            foreach (var mod in _engine.Mods.Where(mod => mod.SkipReason is not null))
            {
                logger.Information("Mod {ModId} skipped: {Reason}.", mod.Id, mod.SkipReason);
            }
        }

        return result with { Diagnostics = diagnostics };
    }

    private void RecordDiagnostics(IReadOnlyList<ModDiagnostic> diagnostics)
    {
        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.ModId is not { Length: > 0 } modId)
            {
                continue;
            }

            if (!_modDiagnostics.TryGetValue(modId, out var list))
            {
                list = [];
                _modDiagnostics.Add(modId, list);
            }

            list.Add(diagnostic);
        }
    }

    private void CleanupImported(IEnumerable<ModInstallation> installations)
    {
        foreach (var installation in installations)
        {
            _packageStore.TryRemove(installation);
        }
    }

    private void OnStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private static (string NormalizedUrl, string[] NormalizedMirrors, string SourceId) ValidateHttpSourceInputs(
        string url,
        IReadOnlyList<string>? mirrors,
        string? customId)
    {
        var normalizedUrl = url.Trim();
        ModValidationRules.ValidateHttpUri(normalizedUrl);
        var normalizedMirrors = (mirrors ?? [])
            .AsValueEnumerable()
            .Where(static m => !string.IsNullOrWhiteSpace(m))
            .Select(static m =>
            {
                var candidate = m.Trim();
                ModValidationRules.ValidateHttpUri(candidate);
                return candidate;
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var sourceId = string.IsNullOrWhiteSpace(customId) ? GenerateSourceId("http", normalizedUrl) : customId.Trim().ToLowerInvariant();
        if (IsReservedSourceId(sourceId) || !ModValidationRules.IsValidIdentifier(sourceId))
        {
            throw new ModValidationException("InvalidSourceId", $"Source identifier '{sourceId}' is invalid or reserved.");
        }

        return (normalizedUrl, normalizedMirrors, sourceId);
    }

    private static string GenerateSourceId(string prefix, string value)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..8];
        return $"{prefix}.{hash}";
    }

    private static ModOperationResult CreatePlanResult(PlannedOperation plan)
    {
        if (plan.PendingLicenses.Count > 0 || plan.AffectedDependencies.Count > 0)
        {
            return new ModOperationResult
            {
                Status = ModOperationStatus.ConfirmationRequired,
                AffectedDependencies = plan.AffectedDependencies,
                PendingLicenses = plan.PendingLicenses,
                SolveResult = plan.SolveResult,
                Message = plan.PendingLicenses.Count > 0
                    ? "One or more selected mods require explicit license acceptance before installation."
                    : $"Proceeding requires enabling dependency mod(s): {string.Join(", ", plan.AffectedDependencies)}."
            };
        }

        return new ModOperationResult
        {
            Status = ModOperationStatus.Applied,
            SolveResult = plan.SolveResult
        };
    }

    private HashSet<string> CapturePreExistingUnhealthyIdsLocked(IReadOnlySet<string>? targetModIds = null)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (_engine is null)
        {
            return result;
        }

        foreach (var info in _engine.Mods)
        {
            if (info.State is ModState.Failed or ModState.Blocked &&
                (targetModIds is null || !targetModIds.Contains(info.Id)))
            {
                result.Add(info.Id);
            }
        }

        return result;
    }

    private ModDiagnostic[] EnrichApplyDiagnosticsLocked(
        IReadOnlyList<ModDiagnostic> diagnostics,
        IReadOnlyList<ModDefinition>? appliedDesired = null,
        IReadOnlySet<string>? removedModIds = null)
    {
        if (diagnostics.Count == 0)
        {
            return [];
        }

        var appliedIds = appliedDesired is { Count: > 0 }
            ? appliedDesired.AsValueEnumerable().Select(static d => d.Id).ToHashSet(StringComparer.Ordinal)
            : null;
        var enriched = new List<ModDiagnostic>(diagnostics.Count);
        foreach (var diagnostic in diagnostics)
        {
            if (string.Equals(diagnostic.Code, "MissingDependency", StringComparison.Ordinal) &&
                diagnostic.Arguments.Count >= 1)
            {
                var dependencyId = diagnostic.Arguments[0];
                if ((appliedIds is null || !appliedIds.Contains(dependencyId)) &&
                    (removedModIds is null || !removedModIds.Contains(dependencyId)) &&
                    _stateStore.State.Mods.TryGetValue(dependencyId, out var dependencyRecord) &&
                    dependencyRecord is { IsEnabled: false, ActiveInstallation: { } activeSlot } &&
                    (diagnostic.Arguments.Count < 2 || ModCompatibility.IsSatisfied(diagnostic.Arguments[1], activeSlot.Version)))
                {
                    enriched.Add(
                        new ModDiagnostic
                        {
                            ModId = diagnostic.ModId,
                            Code = "DependencyDisabled",
                            Detail = $"Mod '{diagnostic.ModId}' requires disabled dependency '{dependencyId}'.",
                            Arguments = [dependencyId]
                        });
                    continue;
                }
            }

            enriched.Add(diagnostic);
        }

        return [.. enriched];
    }

    private static ModDiagnostic[] FilterOperationDiagnostics(
        IReadOnlyList<ModDiagnostic> diagnostics,
        IReadOnlySet<string>? ignoredPreExistingUnhealthyIds)
    {
        if (diagnostics.Count == 0 || ignoredPreExistingUnhealthyIds is null || ignoredPreExistingUnhealthyIds.Count == 0)
        {
            return [.. diagnostics];
        }

        return diagnostics
            .AsValueEnumerable()
            .Where(d => d.ModId is null ||
                !ignoredPreExistingUnhealthyIds.Contains(d.ModId) ||
                d.Code is not ("IncompatibleHost" or "DependencyFailed" or "MissingDependency" or "DependencyDisabled"))
            .ToArray();
    }

    private static ModOperationResult FromApplyResult(
        ModApplyResult applyResult,
        ModSolveResult? solveResult = null,
        IReadOnlySet<string>? ignoredPreExistingUnhealthyIds = null,
        IReadOnlyList<ModDiagnostic>? leadingDiagnostics = null,
        bool isRestartRequired = false,
        string? restartMessage = null,
        bool shouldPopulateErrorMessage = false)
    {
        var filteredApplyDiagnostics = FilterOperationDiagnostics(applyResult.Diagnostics, ignoredPreExistingUnhealthyIds);
        var mergedDiagnostics = leadingDiagnostics is { Count: > 0 }
            ? [.. leadingDiagnostics, .. filteredApplyDiagnostics]
            : filteredApplyDiagnostics;
        var isEffectiveRestartRequired = isRestartRequired || applyResult.Status == ModApplyStatus.RestartRequired;
        var status = isEffectiveRestartRequired
            ? ModOperationStatus.RestartRequired
            : mergedDiagnostics.Length > 0 || applyResult.Diagnostics.Length == 0 && applyResult.Status != ModApplyStatus.Applied
                ? ModOperationStatus.CompletedWithErrors
                : ModOperationStatus.Applied;

        return new ModOperationResult
        {
            Status = status,
            Diagnostics = mergedDiagnostics,
            SolveResult = solveResult,
            Message = isEffectiveRestartRequired
                ? restartMessage
                : shouldPopulateErrorMessage && status == ModOperationStatus.CompletedWithErrors
                    ? mergedDiagnostics.FirstOrDefault()?.Detail
                    : null
        };
    }

    private static ModOperationResult Failed(string message, IDynamicLocaleKey? messageKey = null) =>
        new()
        {
            Status = ModOperationStatus.Failed,
            Message = message,
            MessageKey = messageKey
        };

    private ModOperationResult RestartRequiredResult() =>
        new()
        {
            Status = ModOperationStatus.RestartRequired,
            Diagnostics = RestartDiagnostics,
            Message = "A restart is required before further mod activations or removals can take effect.",
            MessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_PendingUnload_Summary)
        };

    private ModOperationResult HandlePostApplyPersistenceFailureLocked(
        string operation,
        Exception exception,
        ModApplyResult? applyResult,
        ModSolveResult? solve = null)
    {
        _isPersistenceReconciliationRequired = true;
        var persistenceDiagnostic = new ModDiagnostic
        {
            Code = "StatePersistenceFailed",
            Detail =
                $"Failed to persist mod state after applying '{operation}': {exception.Message}. Restart the application to reconcile installed mods.",
            Arguments = [operation]
        };

        List<ModDiagnostic> mergedDiagnostics =
        [
            with((applyResult?.Diagnostics.Length ?? 0) + 1),
            .. RestartDiagnostics,
        ];
        if (applyResult is not null)
        {
            foreach (var diagnostic in applyResult.Diagnostics)
            {
                if (!mergedDiagnostics.Contains(diagnostic))
                {
                    mergedDiagnostics.Add(diagnostic);
                }
            }
        }

        mergedDiagnostics.Add(persistenceDiagnostic);
        Volatile.Write(ref _restartDiagnostics, [.. mergedDiagnostics]);

        Log.ForContext<ModManager>()
            .Error(
                exception,
                "Mod {Operation} applied runtime changes before mods-state.json persistence failed; requiring restart.",
                operation);

        RefreshSnapshotsLocked();
        return new ModOperationResult
        {
            Status = ModOperationStatus.RestartRequired,
            Diagnostics = [.. mergedDiagnostics],
            SolveResult = solve,
            Message = persistenceDiagnostic.Detail,
            MessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_StatePersistenceFailed_Summary)
        };
    }

    private async Task StageBatchItemsAsync(
        IReadOnlyList<ModLocalImportItem> items,
        Dictionary<string, StagedBatchImport> stagedById,
        List<ModDiagnostic> diagnostics,
        CancellationToken cancellationToken)
    {
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fullPath = Path.GetFullPath(item.Path);
            var displayName = Path.GetFileName(fullPath);
            try
            {
                ModInstallation installation;
                string sourceId;
                string? localDirPath = null;
                string? localDirFingerprint = null;

                if (item.Kind == ModLocalImportKind.Zip)
                {
                    if (!File.Exists(fullPath))
                    {
                        diagnostics.Add(
                            new ModDiagnostic
                            {
                                Code = "LocalImportFailed",
                                Detail = $"{displayName}: File does not exist.",
                                Arguments = [displayName]
                            });
                        continue;
                    }

                    await using var stream = File.OpenRead(fullPath);
                    installation = await _packageStore.ImportAsync(stream, cancellationToken).ConfigureAwait(false);
                    sourceId = ModStateRecord.LocalZipSourceId;
                }
                else
                {
                    if (!Directory.Exists(fullPath))
                    {
                        diagnostics.Add(
                            new ModDiagnostic
                            {
                                Code = "LocalImportFailed",
                                Detail = $"{displayName}: Directory does not exist.",
                                Arguments = [displayName]
                            });
                        continue;
                    }

                    localDirFingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    installation = await _packageStore.ImportDirectoryAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    sourceId = ModStateRecord.LocalDirectorySourceId;
                    localDirPath = fullPath;
                }

                var modId = installation.Manifest.Id;
                if (FindActiveDisableRevocationLocked(modId, installation.Manifest.Version, installation.PackageSha256) is { } revocation)
                {
                    _packageStore.TryRemove(installation);
                    diagnostics.Add(
                        new ModDiagnostic
                        {
                            ModId = modId,
                            Code = "ModRevoked",
                            Detail = $"{displayName}: Revoked ({revocation.Id}).",
                            Arguments = [modId, revocation.Id]
                        });
                    continue;
                }

                var candidate = new StagedBatchImport(
                    installation,
                    sourceId,
                    localDirPath,
                    localDirFingerprint);

                if (stagedById.TryGetValue(modId, out var existing))
                {
                    if (ModCompatibility.ParseVersion(installation.Manifest.Version) >=
                        ModCompatibility.ParseVersion(existing.Installation.Manifest.Version))
                    {
                        _packageStore.TryRemove(existing.Installation);
                        stagedById[modId] = candidate;
                    }
                    else
                    {
                        _packageStore.TryRemove(installation);
                    }
                }
                else
                {
                    stagedById[modId] = candidate;
                }
            }
            catch (Exception exception) when (exception is ModValidationException or InvalidDataException or IOException or UnauthorizedAccessException)
            {
                diagnostics.Add(
                    new ModDiagnostic
                    {
                        Code = "LocalImportFailed",
                        Detail = $"{displayName}: {exception.Message}",
                        Arguments = [displayName]
                    });
            }
        }
    }

    private void PrepareHostRuntimeBeforeModActivation()
    {
        // Initialize System.Reactive/DynamicData statics and built-in chat plugins outside any collectible
        // mod's contextual reflection scope so the first mod activating on startup cannot have its
        // AssemblyLoadContext pinned by lazy host service or Rx static initialization.
        AvaloniaSchedulerExtension.EnsureReactiveRuntimeInitialized();
        _ = _services.GetService<IChatPluginManager>();
    }

    private void CleanupStagedBatch(IEnumerable<StagedBatchImport> stagedItems)
    {
        foreach (var item in stagedItems)
        {
            _packageStore.TryRemove(item.Installation);
        }
    }

    /// <summary>
    /// Marks <paramref name="modId"/> as protected for the current asynchronous call flow so mod management
    /// operations reject retiring or replacing that active mod while the call itself is executing.
    /// </summary>
    public static IDisposable EnterProtectedActivationScope(string modId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        var previous = ProtectedActivationFrames.Value;
        ProtectedActivationFrames.Value = new ProtectedActivationFrame(modId.Trim(), previous);
        return new ProtectedActivationScope(previous);
    }

    private static HashSet<string> GetProtectedActivationModIds()
    {
        var frame = ProtectedActivationFrames.Value;
        if (frame is null)
        {
            return [];
        }

        var result = new HashSet<string>(StringComparer.Ordinal);
        for (var current = frame; current is not null; current = current.Previous)
        {
            result.Add(current.ModId);
        }

        return result;
    }

    private async Task<ModOperationResult?> TryRejectProtectedSelfRetirementLockedAsync(
        IReadOnlyList<ModDefinition> desired,
        CancellationToken cancellationToken)
    {
        var protectedModIds = GetProtectedActivationModIds();
        if (protectedModIds.Count == 0 || _engine is not { } engine)
        {
            return null;
        }

        var retiredModIds = await engine.PreviewRetirementAsync(desired, cancellationToken).ConfigureAwait(false);
        var blockedModIds = retiredModIds
            .Where(protectedModIds.Contains)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (blockedModIds.Length == 0)
        {
            return null;
        }

        var detail = $"Cannot retire active mod(s) [{string.Join(", ", blockedModIds)}] from within an active call into those mod(s).";
        return new ModOperationResult
        {
            Status = ModOperationStatus.Failed,
            Message = detail,
            MessageKey = ModDiagnosticFormatter.CreateSelfRetirementBlockedMessageKey(blockedModIds),
            Diagnostics =
            [
                new ModDiagnostic
                {
                    ModId = blockedModIds[0],
                    Code = "SelfRetirementBlocked",
                    Detail = detail,
                    Arguments = blockedModIds
                }
            ]
        };
    }

    private sealed record ProtectedActivationFrame(string ModId, ProtectedActivationFrame? Previous);

    private sealed class ProtectedActivationScope(ProtectedActivationFrame? previous) : IDisposable
    {
        private int _isDisposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _isDisposed, 1) == 0)
            {
                ProtectedActivationFrames.Value = previous;
            }
        }
    }

    private sealed record StagedBatchImport(
        ModInstallation Installation,
        string SourceId,
        string? LocalDirectoryPath,
        string? LocalDirectoryFingerprint
    );

    private sealed record PlannedOperation(
        ModSolveResult? SolveResult,
        IReadOnlyList<ModLicenseRequirement> PendingLicenses,
        IReadOnlyList<string> AffectedDependencies,
        ModOperationResult? ImmediateFailure
    );
}
