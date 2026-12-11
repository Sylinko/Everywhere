using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Extensions;
using Everywhere.Initialization;
using Everywhere.Interop;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ShadUI.Themes;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Hosts an isolated in-process headless Everywhere runtime and <see cref="IModManager"/> for mod tests.
/// </summary>
public sealed class ModTestHost : IModTestContext, IAsyncDisposable
{
    private static readonly AsyncLocal<IModTestContext?> CurrentContext = new();
    private static readonly Lock SecretStoreBootstrapGate = new();

    /// <summary>
    /// Gets the active <see cref="IModTestContext"/> for the current <c>[EverywhereModTest]</c> execution scope.
    /// </summary>
    public static IModTestContext Current =>
        CurrentContext.Value ?? throw new InvalidOperationException(
            $"No active {nameof(IModTestContext)} is bound to the current test execution context.");

    private readonly HeadlessUnitTestSession _avaloniaSession;
    private readonly HostServiceContainer _services;
    private readonly ModManager _modManager;
    private readonly string _profileRoot;
    private readonly Func<AssemblyLoadContext, AssemblyName, Assembly?>? _whiteBoxResolver;
    private readonly ThemeStateSnapshot _themeSnapshot;
    private readonly AsyncLocal<bool> _isInsideSessionDispatch = new();
    private int _disposeState;

    private ModTestHost(
        HeadlessUnitTestSession avaloniaSession,
        HostServiceContainer services,
        ModManager modManager,
        string profileRoot,
        string dataDirectory,
        IReadOnlyList<string> stagedModPaths,
        ThemeStateSnapshot themeSnapshot,
        Func<AssemblyLoadContext, AssemblyName, Assembly?>? whiteBoxResolver
    )
    {
        _avaloniaSession = avaloniaSession;
        _services = services;
        _modManager = modManager;
        _profileRoot = profileRoot;
        _themeSnapshot = themeSnapshot;
        _whiteBoxResolver = whiteBoxResolver;
        Services = services;
        Mods = new HostModCatalog(modManager);
        ModManager = modManager;
        DataDirectory = dataDirectory;
        StagedModPaths = stagedModPaths;
    }

    /// <inheritdoc />
    public IServiceProvider Services { get; }

    /// <inheritdoc />
    public IModCatalog Mods { get; }

    /// <inheritdoc />
    public IModManager ModManager { get; }

    /// <inheritdoc />
    public bool IsHeadless => true;

    /// <inheritdoc />
    public string DataDirectory { get; }

    /// <inheritdoc />
    public IReadOnlyList<string> StagedModPaths { get; }

    /// <summary>
    /// Gets the <see cref="ModEngine"/> unload result captured during host disposal, if teardown ran.
    /// </summary>
    public ModApplyResult? TeardownResult { get; private set; }

    /// <inheritdoc />
    public string GetModDataDirectory(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId) || !ModValidationRules.IsValidIdentifier(modId))
        {
            throw new ModValidationException("InvalidModId", $"Invalid mod identifier '{modId}'.");
        }

        var path = Path.Combine(DataDirectory, modId);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Creates and initializes an isolated headless <see cref="ModTestHost"/> using explicit options
    /// or assembly metadata emitted by <c>Everywhere.Modding.Sdk</c>.
    /// </summary>
    public static Task<ModTestHost> CreateAsync(
        ModTestHostOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var effectiveOptions = options ?? new ModTestHostOptions();
        var testAssembly = effectiveOptions.TestAssembly ?? Assembly.GetCallingAssembly();
        var hostDirectory = string.IsNullOrWhiteSpace(effectiveOptions.HostDirectory)
            ? HostAssemblyBootstrap.GetHostDirectoryFromAssembly(testAssembly)
            : effectiveOptions.HostDirectory.Trim();

        // Must execute before JIT compiles CreateCoreAsync so installed-host assembly/native resolution
        // is active before Everywhere.Core or Avalonia types are loaded.
        HostAssemblyBootstrap.Initialize(hostDirectory);
        return CreateCoreAsync(effectiveOptions, testAssembly, hostDirectory, cancellationToken);
    }

    /// <summary>
    /// Creates an isolated headless <see cref="ModTestHost"/>, executes <paramref name="body"/> on the Avalonia UI
    /// dispatcher thread within <see cref="Current"/> scope, drains pending UI work, and disposes the host.
    /// </summary>
    public static Task RunAsync(
        Func<ModTestHost, Task> body,
        ModTestHostOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(body);
        var effectiveOptions = options ?? new ModTestHostOptions();
        var testAssembly = effectiveOptions.TestAssembly ?? Assembly.GetCallingAssembly();
        var resolvedOptions = effectiveOptions.TestAssembly is null
            ? effectiveOptions with { TestAssembly = testAssembly }
            : effectiveOptions;
        return RunCoreAsync(body, resolvedOptions, cancellationToken);
    }

    private static async Task RunCoreAsync(
        Func<ModTestHost, Task> body,
        ModTestHostOptions options,
        CancellationToken cancellationToken
    )
    {
        var host = await CreateAsync(options, cancellationToken).ConfigureAwait(false);
        Exception? unhandledUiException = null;
        Exception? bodyException = null;
        Exception? disposeException = null;
        DispatcherUnhandledExceptionEventHandler unhandledHandler = (_, e) =>
        {
            e.Handled = true;
            unhandledUiException ??= e.Exception;
        };

        Dispatcher.UIThread.UnhandledException += unhandledHandler;
        try
        {
            if (options.ShouldRunOnUIThread)
            {
                await host.InvokeOnUIThreadAsync(
                        async () =>
                        {
                            using (EnterScope(host))
                            {
                                await body(host);
                            }
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                using (EnterScope(host))
                {
                    await body(host).ConfigureAwait(false);
                }
            }

            await host.DrainUIAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bodyException = ex;
        }
        finally
        {
            Dispatcher.UIThread.UnhandledException -= unhandledHandler;
            try
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                disposeException = ex;
            }
        }

        if (bodyException is not null && disposeException is not null)
        {
            throw new AggregateException("Test execution and mod host teardown both failed.", bodyException, disposeException);
        }

        if (bodyException is not null)
        {
            ExceptionDispatchInfo.Capture(bodyException).Throw();
        }

        if (disposeException is not null)
        {
            ExceptionDispatchInfo.Capture(disposeException).Throw();
        }

        if (unhandledUiException is not null)
        {
            ExceptionDispatchInfo.Capture(unhandledUiException).Throw();
        }
    }

    /// <summary>
    /// Sets <see cref="Current"/> for the lifetime of the returned scope.
    /// </summary>
    public static IDisposable EnterScope(IModTestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = CurrentContext.Value;
        CurrentContext.Value = context;
        return new ContextScope(previous);
    }

    /// <inheritdoc />
    public Task InvokeOnUIThreadAsync(Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return InvokeOnUIThreadCoreAsync(
            () =>
            {
                action();
                return Task.FromResult(true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<T> InvokeOnUIThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        return InvokeOnUIThreadCoreAsync(() => Task.FromResult(func()), cancellationToken);
    }

    /// <inheritdoc />
    public Task InvokeOnUIThreadAsync(Func<Task> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        return InvokeOnUIThreadCoreAsync(
            async () =>
            {
                await func().ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<T> InvokeOnUIThreadAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(func);
        return InvokeOnUIThreadCoreAsync(func, cancellationToken);
    }

    private Task<T> InvokeOnUIThreadCoreAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken)
    {
        if (_isInsideSessionDispatch.Value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                return func();
            }

            return Dispatcher.UIThread.InvokeAsync(func, DispatcherPriority.Normal, cancellationToken).GetTask().Unwrap();
        }

        return DispatchWithScopeAsync(func, cancellationToken);
    }

    private async Task<T> DispatchWithScopeAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken)
    {
        var previous = _isInsideSessionDispatch.Value;
        _isInsideSessionDispatch.Value = true;
        try
        {
            return await _avaloniaSession.Dispatch(func, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _isInsideSessionDispatch.Value = previous;
        }
    }

    /// <inheritdoc />
    public Task DrainUIAsync(CancellationToken cancellationToken = default) =>
        InvokeOnUIThreadCoreAsync(
            static async () =>
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        if (_whiteBoxResolver is not null)
        {
            AssemblyLoadContext.Default.Resolving -= _whiteBoxResolver;
        }

        Exception? teardownFailure = null;
        try
        {
            await InvokeOnUIThreadCoreAsync(
                    async () =>
                    {
                        try
                        {
                            try
                            {
                                // Run unload inside the headless Avalonia dispatch loop so its UI message pump
                                // processes Dispatcher.UIThread callbacks during registration cleanup and sweep.
                                var teardownResult = await _modManager.UnloadAllAsync(CancellationToken.None);
                                TeardownResult = teardownResult;
                                teardownFailure = CreateTeardownFailureException(teardownResult);
                            }
                            catch (Exception ex)
                            {
                                teardownFailure = ex;
                            }

                            await _services.DisposeAsync();
                        }
                        finally
                        {
                            await Dispatcher.UIThread.InvokeAsync(_themeSnapshot.Restore);
                        }

                        return true;
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(_profileRoot);
        }

        if (teardownFailure is not null)
        {
            ExceptionDispatchInfo.Capture(teardownFailure).Throw();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ModTestHost> CreateCoreAsync(
        ModTestHostOptions options,
        Assembly testAssembly,
        string? hostDirectory,
        CancellationToken cancellationToken
    )
    {
        EnsureSecretStoreInitialized();

        var avaloniaSession = ModTestAvaloniaSession.GetOrStart(testAssembly);
        var discoveredStagedModPaths = options.DevModPaths.Count > 0
            ? options.DevModPaths
            : HostAssemblyBootstrap.GetStagedModPathsFromAssembly(testAssembly);
        var initialDevModPaths = options.DevModPaths.Count > 0
            ? options.ShouldAutoLoadDevModPaths
                ? options.DevModPaths
                : []
            : options.ShouldAutoLoadStagedMods
                ? discoveredStagedModPaths
                : [];

        var profileRoot = Path.Combine(Path.GetTempPath(), "Everywhere.ModTestHost", Guid.NewGuid().ToString("N"));
        var packageStoreDirectory = Path.Combine(profileRoot, "store");
        var modDataDirectory = Path.Combine(profileRoot, "mods-data");
        Directory.CreateDirectory(modDataDirectory);

        var (hostEnvironment, hostCatalog) = ResolveHostEnvironmentAndCatalog(hostDirectory, testAssembly, discoveredStagedModPaths);

        var modManagerOptions = new ModManagerOptions
        {
            LaunchMode = ModLaunchMode.Normal,
            OnlyDevMods = options.IsOnlyDevMods,
            InitialDevModPaths = initialDevModPaths,
            StateFilePath = Path.Combine(profileRoot, "mods-state.json"),
            BootGuardFilePath = Path.Combine(profileRoot, "mods-boot.json"),
            OperationLogPath = Path.Combine(profileRoot, "mods-operations.jsonl"),
            PackageStoreDirectory = packageStoreDirectory,
            DataDirectory = modDataDirectory,
            StagingDirectory = Path.Combine(profileRoot, "staging"),
            HttpCacheDirectory = Path.Combine(profileRoot, "http-cache"),
            OfficialSourceUrl = string.Empty,
            OfficialSourceMirrors = string.Empty,
            OfficialSourcePublicKey = string.Empty,
            HostEnvironment = hostEnvironment,
            HostAssemblyCatalog = hostCatalog,
            EngineOptions = options.EngineOptions ?? new ModEngineOptions
            {
                CollectionAttempts = 20,
                CollectionDelay = TimeSpan.FromMilliseconds(25)
            }
        };

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information));

        services.TryAddSingleton<INamedPipePeerVerifier, HeadlessNamedPipePeerVerifier>();
        services.TryAddSingleton<IWindowHelper, HeadlessWindowHelper>();
        services.TryAddSingleton<INativeHelper, HeadlessNativeHelper>();
        services.TryAddSingleton<IScreenSelectionService, HeadlessScreenSelectionService>();
        services.TryAddSingleton<IOverlayInputWatcher, HeadlessOverlayInputWatcher>();
        services.TryAddSingleton<ILinkFileOperations, HeadlessLinkFileOperations>();
        services.TryAddSingleton<IUpdateReleaseSource, HeadlessUpdateReleaseSource>();
        services.TryAddSingleton<IPlatformUpdateHandler, HeadlessPlatformUpdateHandler>();
        services.TryAddSingleton<ICloudClient, HeadlessCloudClient>();
        services.TryAddSingleton<IOfficialModelProvider, HeadlessOfficialModelProvider>();
        services.TryAddSingleton<IChatSyncService, HeadlessChatSyncService>();
        services.TryAddSingleton<IChatPluginDisplaySink, HeadlessChatPluginDisplaySink>();

        if (options.ShouldRegisterCoreServices)
        {
            services
                .AddIsolatedProcessIsolation()
                .AddSettings()
                .ConfigureNetwork()
                .AddViewsAndViewModels()
                .AddDatabaseAndStorage()
                .AddChatEssentials()
                .AddModding(modManagerOptions)
                .AddStrategyEngine()
                .AddTextSelection();
            services.TryAddSingleton<ISoftwareUpdater, SoftwareUpdater>();
        }
        else
        {
            services.AddModding(modManagerOptions);
        }

        options.ConfigureServices?.Invoke(services);

        var container = new HostServiceContainer(services);
        ModManager? resolvedModManager = null;
        ThemeStateSnapshot themeSnapshot = default;
        Func<AssemblyLoadContext, AssemblyName, Assembly?>? whiteBoxResolver = null;
        try
        {
            var modManager = await avaloniaSession.Dispatch(
                async () =>
                {
                    themeSnapshot = ThemeStateSnapshot.Capture();
                    await InitializeCoreServicesOfflineAsync(container, cancellationToken).ConfigureAwait(false);

                    resolvedModManager = container.GetRequiredService<ModManager>();
                    await resolvedModManager.InitializeAsync(cancellationToken).ConfigureAwait(false);
                    resolvedModManager.NotifyApplicationReady();
                    return resolvedModManager;
                },
                cancellationToken).ConfigureAwait(false);

            ValidateLoadedMods(modManager, options, initialDevModPaths);

            var modOwnedAssemblyNames = CollectModAssemblySimpleNames(packageStoreDirectory, discoveredStagedModPaths);
            if (modOwnedAssemblyNames.Count > 0)
            {
                whiteBoxResolver = CreateWhiteBoxResolver(modOwnedAssemblyNames);
                AssemblyLoadContext.Default.Resolving += whiteBoxResolver;
            }

            return new ModTestHost(
                avaloniaSession,
                container,
                modManager,
                profileRoot,
                modDataDirectory,
                discoveredStagedModPaths,
                themeSnapshot,
                whiteBoxResolver);
        }
        catch
        {
            if (whiteBoxResolver is not null)
            {
                AssemblyLoadContext.Default.Resolving -= whiteBoxResolver;
            }

            await avaloniaSession.Dispatch(
                    async () =>
                    {
                        try
                        {
                            if (resolvedModManager is not null)
                            {
                                try
                                {
                                    await resolvedModManager.UnloadAllAsync(CancellationToken.None);
                                }
                                catch
                                {
                                    // Preserve the original startup failure while still stopping any partially activated mods.
                                }
                            }

                            await container.DisposeAsync();
                        }
                        finally
                        {
                            await Dispatcher.UIThread.InvokeAsync(themeSnapshot.Restore);
                        }

                        return true;
                    },
                    CancellationToken.None)
                .ConfigureAwait(false);
            TryDeleteDirectory(profileRoot);
            throw;
        }
    }

    private static void EnsureSecretStoreInitialized()
    {
        lock (SecretStoreBootstrapGate)
        {
            try
            {
                _ = NativeSecretStore.Instance;
            }
            catch (InvalidOperationException)
            {
                NativeSecretStore.Initialize(new HeadlessSecretStore());
            }
        }
    }

    private static Exception? CreateTeardownFailureException(ModApplyResult result)
    {
        var blockingDiagnostics = result.Diagnostics
            .Where(static diagnostic => !string.Equals(diagnostic.Code, "CollectionUnconfirmed", StringComparison.Ordinal))
            .Select(static diagnostic => diagnostic.ModId is { Length: > 0 } modId
                ? $"{modId} ({diagnostic.Code}): {diagnostic.Detail}"
                : $"{diagnostic.Code}: {diagnostic.Detail}")
            .ToList();

        if (result.ActiveModIds.Length > 0)
        {
            blockingDiagnostics.Add($"Mods remained active after teardown: {string.Join(", ", result.ActiveModIds)}.");
        }

        return blockingDiagnostics.Count > 0
            ? new InvalidOperationException(
                $"Mod test host teardown failed:{Environment.NewLine}{string.Join(Environment.NewLine, blockingDiagnostics)}")
            : null;
    }

    private static async Task InitializeCoreServicesOfflineAsync(
        HostServiceContainer container,
        CancellationToken cancellationToken
    )
    {
        foreach (var group in container
            .GetServices<AsyncInitializerRegistration>()
            .Where(static r => r.Index < AsyncInitializerIndex.Network)
            .GroupBy(static r => r.Index)
            .OrderBy(static g => g.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.WhenAll(group.Select(registration => registration.InitializeAsync(container, cancellationToken))).ConfigureAwait(false);
        }
    }

    private static (ModHostEnvironment Environment, HostAssemblyCatalog Catalog) ResolveHostEnvironmentAndCatalog(
        string? hostDirectory,
        Assembly testAssembly,
        IReadOnlyList<string> devModPaths
    )
    {
        if (!string.IsNullOrWhiteSpace(hostDirectory))
        {
            var referenceSet = new HostReferenceSet(hostDirectory);
            var environment = new ModHostEnvironment(
                RuntimeIdentifier: referenceSet.Descriptor.RuntimeIdentifier,
                HostVersion: referenceSet.Descriptor.HostVersion,
                ModApiVersion: referenceSet.Descriptor.ModApiVersion,
                HostFramework: referenceSet.Descriptor.Framework);
            return (environment, new HostAssemblyCatalog(referenceSet.RuntimeAssemblies.Values));
        }

        var excludedPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(testAssembly.Location))
        {
            excludedPaths.Add(Path.GetFullPath(testAssembly.Location));
        }

        var excludedSimpleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFileNameWithoutExtension(typeof(ModTestHost).Assembly.Location),
            "Everywhere.Modding.Testing.NUnit"
        };

        foreach (var devModPath in devModPaths)
        {
            TryAddManifestAssemblySimpleNames(devModPath, excludedSimpleNames);
        }

        var hostAssemblyDirectory = Path.GetDirectoryName(typeof(ModTestHost).Assembly.Location);
        if (string.IsNullOrWhiteSpace(hostAssemblyDirectory) || !Directory.Exists(hostAssemblyDirectory))
        {
            hostAssemblyDirectory = AppContext.BaseDirectory;
        }

        var hostFiles = Directory.GetFiles(hostAssemblyDirectory, "*.dll")
            .Where(path =>
                !excludedPaths.Contains(Path.GetFullPath(path)) &&
                !excludedSimpleNames.Contains(Path.GetFileNameWithoutExtension(path)) &&
                IsManagedAssembly(path))
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        var hostFramework = OperatingSystem.IsWindows()
            ? "net11.0-windows10.0.19041.0"
            : OperatingSystem.IsMacOS()
                ? "net11.0-macos"
                : "net11.0";

        var sourceEnvironment = new ModHostEnvironment(
            RuntimeIdentifier: RuntimeInformation.RuntimeIdentifier,
            HostVersion: RuntimeConstants.Version.ToString(),
            ModApiVersion: "1.0.0",
            HostFramework: hostFramework);
        return (sourceEnvironment, new HostAssemblyCatalog(hostFiles));
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static void ValidateLoadedMods(
        ModManager modManager,
        ModTestHostOptions options,
        IReadOnlyList<string> devModPaths
    )
    {
        if (options.ShouldAllowModLoadFailure)
        {
            return;
        }

        var messages = new List<string>();
        messages.AddRange(
            modManager.StartupDiagnostics.Select(static d => $"Mod startup diagnostic [{d.ModId}]: {d.Code}: {d.Detail}"));
        messages.AddRange(
            modManager.RestartDiagnostics.Select(static d => $"Mod restart diagnostic [{d.ModId}]: {d.Code}: {d.Detail}"));

        foreach (var installedMod in modManager.InstalledMods)
        {
            var isFailure = installedMod.State == ModState.Failed ||
                installedMod.Diagnostics.Count > 0 ||
                (options.IsOnlyDevMods && installedMod.State == ModState.Skipped);
            if (!isFailure)
            {
                continue;
            }

            var detail = installedMod.Diagnostics.Count > 0
                ? string.Join("; ", installedMod.Diagnostics.Select(static d => $"{d.Code}: {d.Detail}"))
                : installedMod.SkipReason?.ToString() ?? installedMod.State.ToString();
            messages.Add($"Mod diagnostic [{installedMod.Id} ({installedMod.State})]: {detail}");
        }

        var activeCount = modManager.InstalledMods.Count(static m => m.State == ModState.Active);
        if (devModPaths.Count > 0 && activeCount == 0 && messages.Count == 0)
        {
            messages.Add("None of the requested dev mods activated.");
        }

        if (messages.Count > 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, messages));
        }
    }

    private static HashSet<string> CollectModAssemblySimpleNames(
        string packageStoreDirectory,
        IReadOnlyList<string> devModPaths
    )
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in devModPaths)
        {
            TryAddManifestAssemblySimpleNames(path, names);
        }

        if (Directory.Exists(packageStoreDirectory))
        {
            foreach (var dllPath in Directory.EnumerateFiles(packageStoreDirectory, "*.dll", SearchOption.AllDirectories))
            {
                names.Add(Path.GetFileNameWithoutExtension(dllPath));
            }
        }

        return names;
    }

    private static void TryAddManifestAssemblySimpleNames(string directoryPath, HashSet<string> names)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) ||
            !Directory.Exists(directoryPath) ||
            !File.Exists(Path.Combine(directoryPath, ModManifestFile.FileName)))
        {
            return;
        }

        try
        {
            var manifest = ModManifestFile.Read(directoryPath);
            if (manifest.Entry is UniversalModEntry universal)
            {
                names.Add(Path.GetFileNameWithoutExtension(universal.Assembly));
                foreach (var assembly in universal.Assemblies)
                {
                    names.Add(Path.GetFileNameWithoutExtension(assembly));
                }
            }
            else if (manifest.Entry is PlatformModEntry platform)
            {
                foreach (var variant in platform.Variants)
                {
                    names.Add(Path.GetFileNameWithoutExtension(variant.Assembly));
                    foreach (var assembly in variant.Assemblies)
                    {
                        names.Add(Path.GetFileNameWithoutExtension(assembly));
                    }
                }
            }
        }
        catch
        {
            // Manifest errors are surfaced properly during ModManager initialization.
        }
    }

    private static Func<AssemblyLoadContext, AssemblyName, Assembly?> CreateWhiteBoxResolver(HashSet<string> modAssemblyNames)
    {
        return (_, assemblyName) =>
        {
            if (string.IsNullOrWhiteSpace(assemblyName.Name) || !modAssemblyNames.Contains(assemblyName.Name))
            {
                return null;
            }

            foreach (var alc in AssemblyLoadContext.All)
            {
                if (!alc.IsCollectible)
                {
                    continue;
                }

                foreach (var loadedAssembly in alc.Assemblies)
                {
                    if (string.Equals(loadedAssembly.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return loadedAssembly;
                    }
                }
            }

            return null;
        };
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct ThemeStateSnapshot(
        ThemeVariant? RequestedThemeVariant,
        Color? ColorOverride,
        bool HasCapture
    )
    {
        public static ThemeStateSnapshot Capture() =>
            new(
                Application.Current?.RequestedThemeVariant,
                SystemAccentColors.ColorOverride,
                HasCapture: true);

        public void Restore()
        {
            if (!HasCapture)
            {
                return;
            }

            SystemAccentColors.ColorOverride = ColorOverride;
            try
            {
                AppearanceManager.Shared.UpdateAccentColor(ColorOverride);
            }
            catch (InvalidOperationException)
            {
                // Assemblies using a custom [AvaloniaTestApplication] may not initialize AppearanceManager.
            }

            if (Application.Current is { } app)
            {
                app.RequestedThemeVariant = RequestedThemeVariant;
            }
        }
    }

    private sealed class ContextScope(IModTestContext? previous) : IDisposable
    {
        public void Dispose() => CurrentContext.Value = previous;
    }

    private sealed class HostModCatalog(IModManager modManager) : IModCatalog
    {
        public bool IsAvailable(string modId) => TryGetInfo(modId, out var info) && info.State == ModState.Active;

        public bool TryGetInfo(string modId, [NotNullWhen(true)] out ModInfo? info)
        {
            foreach (var summary in modManager.InstalledMods)
            {
                if (!string.Equals(summary.Id, modId, StringComparison.Ordinal))
                {
                    continue;
                }

                info = new ModInfo
                {
                    Id = summary.Id,
                    Version = summary.Version,
                    IsEnabled = summary.IsEnabled,
                    State = summary.State,
                    SkipReason = summary.SkipReason
                };
                return true;
            }

            info = null;
            return false;
        }
    }
}
