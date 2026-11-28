using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Everywhere.Common;
using Everywhere.Interop;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.Modding.Packaging;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Exercises <see cref="ModManager"/> crash quarantine, safe/no-mods launch modes,
/// boot-guard stabilization, runtime fault diagnostics, and <see cref="ModStartupSafety"/> prompting.
/// </summary>
public sealed class ModManagerSafetyTests
{
    [Test]
    public async Task InitializeAsync_WhenPreviousRunRecordedFatalFault_AutoQuarantinesBlamedModAndReverseDependents()
    {
        await using var harness = new SafetyHarness();
        var libDir = Path.Combine(harness.Root, "dev-lib");
        var appDir = Path.Combine(harness.Root, "dev-app");
        WriteFixtureDirectory(libDir, "acme.lib", "1.0.0");
        WriteFixtureDirectory(
            appDir,
            "acme.app",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.lib", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportDirectoryAsync(libDir)).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That((await manager1.ImportDirectoryAsync(appDir)).Status, Is.EqualTo(ModOperationStatus.Applied));
        }

        // Simulate a fatal unhandled exception attributed to acme.lib during crash before exit.
        var guardPath = Path.Combine(harness.StateDirectory, ModBootGuard.DefaultFileName);
        new ModBootGuard(guardPath).RecordFatalFault("crashed-run", "acme.lib", "Simulated fatal crash in acme.lib");

        harness.Trace.Clear();
        await using var manager2 = harness.CreateManager();
        await manager2.InitializeAsync(CancellationToken.None);

        var libSummary = manager2.InstalledMods.Single(m => m.Id == "acme.lib");
        var appSummary = manager2.InstalledMods.Single(m => m.Id == "acme.app");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager2.QuarantinedModIds, Is.EqualTo(new[] { "acme.lib", "acme.app" }));
            Assert.That(libSummary.IsEnabled, Is.False);
            Assert.That(libSummary.State, Is.EqualTo(ModState.Inactive));
            Assert.That(libSummary.Diagnostics.Select(d => d.Code), Does.Contain("CrashQuarantined"));
            Assert.That(appSummary.IsEnabled, Is.False);
            Assert.That(appSummary.State, Is.EqualTo(ModState.Inactive));
            Assert.That(appSummary.Diagnostics.Select(d => d.Code), Does.Contain("DependencyCrashQuarantined"));
            Assert.That(harness.Trace, Is.Empty);
            Assert.That(manager2.GetRecentOperations().Any(e => e.Action == "quarantine" && e.ModId == "acme.lib"), Is.True);
        }
    }

    [Test]
    public async Task InitializeAsync_InSafeMode_ActivatesOnlyBuiltInModsAndAllowsDisablingThirdPartyMods()
    {
        await using var harness = new SafetyHarness();
        var builtinZip = CreateFixtureZipBytes("acme.builtin", "1.0.0");
        var thirdPartyZip = Path.Combine(harness.Root, "acme.thirdparty-1.0.0.zip");
        await File.WriteAllBytesAsync(thirdPartyZip, CreateFixtureZipBytes("acme.thirdparty", "1.0.0"));

        var builtInSource = CreateEmbeddedSource(
            ModManager.BuiltInSourceId,
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["index.json"] = CreateDirectoryIndexBytes(
                    ModManager.BuiltInSourceId,
                    ("acme.builtin", "1.0.0", "packages/acme.builtin-1.0.0.zip", builtinZip, true)),
                ["packages/acme.builtin-1.0.0.zip"] = builtinZip
            });

        await using (var manager1 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportZipAsync(thirdPartyZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        }

        harness.Trace.Clear();
        await using (var safeManager = harness.CreateManager(
                         builtInSources: [builtInSource],
                         launchMode: ModLaunchMode.SafeMode,
                         safeModeReason: ModSafeModeReason.CrashRecovery))
        {
            await safeManager.InitializeAsync(CancellationToken.None);

            var builtInSummary = safeManager.InstalledMods.Single(m => m.Id == "acme.builtin");
            var thirdPartySummary = safeManager.InstalledMods.Single(m => m.Id == "acme.thirdparty");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(safeManager.LaunchMode, Is.EqualTo(ModLaunchMode.SafeMode));
                Assert.That(safeManager.SafeModeReason, Is.EqualTo(ModSafeModeReason.CrashRecovery));
                Assert.That(builtInSummary.State, Is.EqualTo(ModState.Active));
                Assert.That(thirdPartySummary.IsEnabled, Is.True);
                Assert.That(thirdPartySummary.State, Is.EqualTo(ModState.Inactive));
                Assert.That(harness.Trace, Is.EqualTo(new[] { "init:acme.builtin:1.0.0" }));
            }

            // Disabling the broken third-party mod in Safe Mode persists to mods-state.json.
            var disableResult = await safeManager.SetEnabledAsync("acme.thirdparty", isEnabled: false);
            Assert.That(disableResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(safeManager.InstalledMods.Single(m => m.Id == "acme.thirdparty").IsEnabled, Is.False);
        }
    }

    [Test]
    public async Task InitializeAsync_InNoModsMode_SkipsAllActivationsWhilePreservingState()
    {
        await using var harness = new SafetyHarness();
        var modZip = Path.Combine(harness.Root, "acme.user-1.0.0.zip");
        await File.WriteAllBytesAsync(modZip, CreateFixtureZipBytes("acme.user", "1.0.0"));

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportZipAsync(modZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        }

        harness.Trace.Clear();
        await using var noModsManager = harness.CreateManager(
            launchMode: ModLaunchMode.NoMods,
            safeModeReason: ModSafeModeReason.CommandLine);
        await noModsManager.InitializeAsync(CancellationToken.None);

        var summary = noModsManager.InstalledMods.Single(m => m.Id == "acme.user");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(noModsManager.LaunchMode, Is.EqualTo(ModLaunchMode.NoMods));
            Assert.That(summary.IsEnabled, Is.True);
            Assert.That(summary.State, Is.EqualTo(ModState.Inactive));
            Assert.That(harness.Trace, Is.Empty);
        }
    }

    [Test]
    public async Task NotifyApplicationReady_AfterStabilizationDelay_ClearsBootGuard()
    {
        await using var harness = new SafetyHarness();
        var modZip = Path.Combine(harness.Root, "acme.user-1.0.0.zip");
        await File.WriteAllBytesAsync(modZip, CreateFixtureZipBytes("acme.user", "1.0.0"));

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportZipAsync(modZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        }

        var guardPath = Path.Combine(harness.StateDirectory, ModBootGuard.DefaultFileName);
        await using var manager2 = harness.CreateManager(stabilizationDelay: TimeSpan.FromMilliseconds(40));
        await manager2.InitializeAsync(CancellationToken.None);

        var duringBoot = new ModBootGuard(guardPath).TryRead();
        Assert.That(duringBoot, Is.Not.Null);
        Assert.That(duringBoot?.CandidateModIds, Is.EqualTo(new[] { "acme.user" }));

        manager2.NotifyApplicationReady();
        await Task.Delay(150);

        Assert.That(File.Exists(guardPath), Is.False);
    }

    [Test]
    public void ModStartupSafety_Resolve_HandlesCliFlagsBlamedBootAndUncleanBootPrompt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "Everywhere.StartupSafety.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var guardPath = Path.Combine(tempDir, ModBootGuard.DefaultFileName);
            var guard = new ModBootGuard(guardPath);

            // Command-line overrides take precedence without prompting.
            var noMods = ModStartupSafety.Resolve(ModLaunchMode.NoMods, isIsolated: false, guardPath, (_, _, _, _) => throw new InvalidOperationException("No prompt expected"));
            Assert.That(noMods, Is.EqualTo(new ModStartupDecision(ModLaunchMode.NoMods, ModSafeModeReason.CommandLine)));

            var safeMode = ModStartupSafety.Resolve(ModLaunchMode.SafeMode, isIsolated: false, guardPath, (_, _, _, _) => throw new InvalidOperationException("No prompt expected"));
            Assert.That(safeMode, Is.EqualTo(new ModStartupDecision(ModLaunchMode.SafeMode, ModSafeModeReason.CommandLine)));

            var isolated = ModStartupSafety.Resolve(null, isIsolated: true, guardPath, (_, _, _, _) => throw new InvalidOperationException("No prompt expected"));
            Assert.That(isolated, Is.EqualTo(new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None)));

            // Unattributed active boot guard prompts the user.
            guard.BeginBoot("run-1", ["acme.crash"]);

            var prompted = false;
            var recoverSafe = ModStartupSafety.Resolve(null, isIsolated: false, guardPath, (_, _, _, _) =>
            {
                prompted = true;
                return NativeMessageBoxResult.Yes;
            });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(prompted, Is.True);
                Assert.That(recoverSafe, Is.EqualTo(new ModStartupDecision(ModLaunchMode.SafeMode, ModSafeModeReason.CrashRecovery)));
            }

            var retryNormal = ModStartupSafety.Resolve(null, isIsolated: false, guardPath, (_, _, _, _) => NativeMessageBoxResult.No);
            Assert.That(retryNormal, Is.EqualTo(new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None)));

            var exitChoice = ModStartupSafety.Resolve(null, isIsolated: false, guardPath, (_, _, _, _) => NativeMessageBoxResult.Cancel);
            Assert.That(exitChoice, Is.EqualTo(new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None, ShouldExit: true)));

            // Blamed boot guard resolves silently to Normal startup so ModManager auto-quarantines only the offending mod.
            guard.RecordFatalFault("run-1", "acme.crash", "boom");
            var autoQuarantine = ModStartupSafety.Resolve(
                null,
                isIsolated: false,
                guardPath,
                (_, _, _, _) => throw new InvalidOperationException("Blamed crashes auto-quarantine without modal prompt"));
            Assert.That(autoQuarantine, Is.EqualTo(new ModStartupDecision(ModLaunchMode.Normal, ModSafeModeReason.None)));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Test]
    public async Task RecordRuntimeFault_NonTerminating_PersistsAuditLogAndDiagnosticAcrossApply()
    {
        await using var harness = new SafetyHarness();
        var dirA = Path.Combine(harness.Root, "dev-a");
        var zipBPath = Path.Combine(harness.Root, "acme.b-1.0.0.zip");
        WriteFixtureDirectory(dirA, "acme.a", "1.0.0");
        await File.WriteAllBytesAsync(zipBPath, CreateFixtureZipBytes("acme.b", "1.0.0"));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);
        Assert.That((await manager.ImportDirectoryAsync(dirA)).Status, Is.EqualTo(ModOperationStatus.Applied));

        manager.RecordRuntimeFault("acme.a", "ui-fault", new InvalidOperationException("Simulated UI handler error"));

        // Installing another mod invokes RecordApplyResult, which must preserve prior runtime fault diagnostics.
        Assert.That((await manager.ImportZipAsync(zipBPath)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var modASummary = manager.InstalledMods.Single(m => m.Id == "acme.a");
        var recent = manager.GetRecentOperations();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(modASummary.Diagnostics.Any(d => d.Code == "RuntimeUiFault"), Is.True);
            Assert.That(recent.Any(e => e.Action == "ui-fault" && e.ModId == "acme.a" && e.Status == "fault"), Is.True);
        }
    }

    private static EmbeddedModSource CreateEmbeddedSource(string id, Dictionary<string, byte[]> resources) =>
        new(
            id,
            relativePath => resources.TryGetValue(relativePath, out var bytes) ? new MemoryStream(bytes, writable: false) : null,
            isSignatureRequired: false);

    private static byte[] CreateDirectoryIndexBytes(
        string sourceId,
        params (string Id, string Version, string ArtifactUrl, byte[] ZipBytes, bool IsDefaultEnabled)[] packages
    )
    {
        var entries = packages.Select(pkg => new ModIndexEntry
            {
                Id = pkg.Id,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = pkg.Id },
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Safety fixture" },
                IsDefaultEnabled = pkg.IsDefaultEnabled,
                Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = pkg.Version },
                Versions =
                [
                    new ModIndexVersion
                    {
                        Version = pkg.Version,
                        PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        Entry = new UniversalModEntry
                        {
                            Assembly = Path.GetFileName(typeof(ModManagerSafetyTests).Assembly.Location),
                            Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                            Assemblies = [Path.GetFileName(typeof(ModManagerSafetyTests).Assembly.Location)],
                            Framework = "net11.0",
                            ModApiVersion = "[1.0.0,2.0.0)"
                        },
                        Artifact = new ModArtifact
                        {
                            Url = pkg.ArtifactUrl,
                            Size = pkg.ZipBytes.Length,
                            Sha256 = Convert.ToHexStringLower(SHA256.HashData(pkg.ZipBytes))
                        }
                    }
                ]
            })
            .ToArray();

        var index = new ModIndex
        {
            Format = 1,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = sourceId },
            GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Mods = entries
        };

        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(index));
    }

    private static byte[] CreateFixtureZipBytes(string id, string version, ModDependency[]? dependencies = null)
    {
        var staging = Path.Combine(Path.GetTempPath(), "Everywhere.ModSafety.Pkg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            WriteFixtureDirectory(staging, id, version, dependencies);
            using var memory = new MemoryStream();
            ZipFile.CreateFromDirectory(staging, memory);
            return memory.ToArray();
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static void WriteFixtureDirectory(string directory, string id, string version, ModDependency[]? dependencies = null)
    {
        Directory.CreateDirectory(directory);
        var assemblyLocation = typeof(ModManagerSafetyTests).Assembly.Location;
        var assemblyFileName = Path.GetFileName(assemblyLocation);
        File.Copy(assemblyLocation, Path.Combine(directory, assemblyFileName), overwrite: true);

        var manifest = new ModManifest
        {
            Id = id,
            Version = version,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Safety fixture mod" },
            Entry = new UniversalModEntry
            {
                Assembly = assemblyFileName,
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [assemblyFileName],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)",
                Dependencies = dependencies ?? []
            }
        };
        ModManifestFile.Write(directory, manifest);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_packageStore")]
    private static extern ref ModPackageStore GetPackageStore(ModManager manager);

    [Test]
    public async Task ModManager_DefaultPaths_StoresInstalledPackagesOutsideCacheFolder()
    {
        var services = new HostServiceContainer(new ServiceCollection());
        await using var manager = new ModManager(
            services,
            new ModManagerOptions
            {
                OfficialSourceUrl = string.Empty,
                OfficialSourceMirrors = string.Empty,
                OfficialSourcePublicKey = string.Empty
            });

        var store = GetPackageStore(manager);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.RootDirectory, Is.EqualTo(RuntimeConstants.EnsureWritableDataFolderPath("mods")));
            Assert.That(PathUtilities.IsResolvedPathInsideDirectory(store.RootDirectory, RuntimeConstants.CacheFolderPath), Is.False);
            Assert.That(store.DataDirectory, Is.EqualTo(Path.GetFullPath(Path.Combine(RuntimeConstants.UserFolderPath, "mods-data"))));
            Assert.That(store.StagingDirectory, Is.EqualTo(RuntimeConstants.EnsureCacheFolderPath("mods", "staging")));
        }
    }

    private sealed class SafetyHarness : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Everywhere.ModSafety.Tests", Guid.NewGuid().ToString("N"));

        public string StateDirectory => Path.Combine(Root, "state");

        public IList<string> Trace { get; } = new List<string>();

        private readonly HostServiceContainer _services;
        private readonly HostAssemblyCatalog _catalog;
        private readonly ModHostEnvironment _host = new("win-x64", "0.9.0", "1.0.0", "net11.0");

        public SafetyHarness()
        {
            Directory.CreateDirectory(Root);
            _services = new HostServiceContainer(new ServiceCollection().AddSingleton(Trace));

            var selfLocation = typeof(ModManagerSafetyTests).Assembly.Location;
            var hostPaths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                .Append(typeof(Porta.Pty.IPtyConnection).Assembly.Location)
                .Where(path => !string.Equals(path, selfLocation, StringComparison.OrdinalIgnoreCase) && IsManagedAssembly(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            _catalog = new HostAssemblyCatalog(hostPaths);
        }

        public ModManager CreateManager(
            IEnumerable<IModRepositorySource>? builtInSources = null,
            ModLaunchMode launchMode = ModLaunchMode.Normal,
            ModSafeModeReason safeModeReason = ModSafeModeReason.None,
            TimeSpan? stabilizationDelay = null
        ) =>
            new(
                _services,
                new ModManagerOptions
                {
                    StateFilePath = Path.Combine(StateDirectory, ModStateStore.DefaultFileName),
                    PackageStoreDirectory = Path.Combine(Root, "cache", "packages"),
                    DataDirectory = Path.Combine(Root, "data"),
                    StagingDirectory = Path.Combine(Root, "cache", "staging"),
                    HttpCacheDirectory = Path.Combine(Root, "cache", "http"),
                    HostEnvironment = _host,
                    HostAssemblyCatalog = _catalog,
                    OfficialSourceUrl = string.Empty,
                    OfficialSourceMirrors = string.Empty,
                    OfficialSourcePublicKey = string.Empty,
                    LaunchMode = launchMode,
                    SafeModeReason = safeModeReason,
                    BootStabilizationDelay = stabilizationDelay ?? TimeSpan.Zero,
                    EngineOptions = new ModEngineOptions
                    {
                        CollectionAttempts = 20,
                        CollectionDelay = TimeSpan.FromMilliseconds(25)
                    }
                },
                builtInSources);

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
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
    }
}
