using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// Exercises <see cref="ModManager"/> lifecycle reconciliation, built-in embedded sources,
/// official source gating, local imports, rollback, and dependency confirmation guards.
/// </summary>
public sealed class ModManagerTests
{
    [Test]
    public async Task InitializeAsync_BuiltInDefaultEnabledMod_RespectsDisableAndUninstallAcrossRestarts()
    {
        await using var harness = new Harness();
        var zip100 = CreateFixtureZipBytes("acme.builtin", "1.0.0");
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateDirectoryIndexBytes("builtin", ("acme.builtin", "1.0.0", "packages/acme.builtin-1.0.0.zip", zip100, true)),
            ["packages/acme.builtin-1.0.0.zip"] = zip100
        };
        var builtInSource = CreateEmbeddedSource("builtin", resources);

        await using (var manager1 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager1.InitializeAsync(CancellationToken.None);

            Assert.That(manager1.InstalledMods, Has.Count.EqualTo(1));
            var mod = manager1.InstalledMods.Single();
            Assert.That(mod.Id, Is.EqualTo("acme.builtin"));
            Assert.That(mod.Version, Is.EqualTo("1.0.0"));
            Assert.That(mod.SourceId, Is.EqualTo("builtin"));
            Assert.That(mod.IsEnabled, Is.True);
            Assert.That(mod.State, Is.EqualTo(ModState.Active));
            Assert.That(harness.Trace, Does.Contain("init:acme.builtin:1.0.0"));

            var disableResult = await manager1.SetEnabledAsync("acme.builtin", isEnabled: false);
            Assert.That(disableResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(manager1.InstalledMods.Single().IsEnabled, Is.False);
            Assert.That(manager1.InstalledMods.Single().State, Is.EqualTo(ModState.Inactive));
        }

        harness.Trace.Clear();

        // Next launch must keep explicit user disablement intact without re-enabling or re-installing.
        await using (var manager2 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager2.InitializeAsync(CancellationToken.None);

            Assert.That(manager2.InstalledMods, Has.Count.EqualTo(1));
            Assert.That(manager2.InstalledMods.Single().IsEnabled, Is.False);
            Assert.That(manager2.InstalledMods.Single().State, Is.EqualTo(ModState.Inactive));
            Assert.That(harness.Trace, Is.Empty);

            var uninstallResult = await manager2.UninstallAsync("acme.builtin");
            Assert.That(uninstallResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(manager2.InstalledMods, Is.Empty);
        }

        // Next launch must respect explicit user uninstall and not re-claim isDefaultEnabled.
        await using (var manager3 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager3.InitializeAsync(CancellationToken.None);

            Assert.That(manager3.InstalledMods, Is.Empty);
            Assert.That(harness.Trace, Is.Empty);
        }
    }

    [Test]
    public async Task InitializeAsync_BuiltInUpgrade_PreservesDisabledFlagAndRetainsRollback()
    {
        await using var harness = new Harness();
        var zip100 = CreateFixtureZipBytes("acme.builtin", "1.0.0");
        var zip110 = CreateFixtureZipBytes("acme.builtin", "1.1.0");
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateDirectoryIndexBytes("builtin", ("acme.builtin", "1.0.0", "packages/acme.builtin-1.0.0.zip", zip100, true)),
            ["packages/acme.builtin-1.0.0.zip"] = zip100
        };
        var builtInSource = CreateEmbeddedSource("builtin", resources);

        await using (var manager1 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager1.InitializeAsync(CancellationToken.None);
            await manager1.SetEnabledAsync("acme.builtin", isEnabled: false);
        }

        // Swap embedded payload to 1.1.0 while the mod is disabled.
        resources["index.json"] = CreateDirectoryIndexBytes("builtin", ("acme.builtin", "1.1.0", "packages/acme.builtin-1.1.0.zip", zip110, true));
        resources["packages/acme.builtin-1.1.0.zip"] = zip110;
        var upgradedSource = CreateEmbeddedSource("builtin", resources);
        harness.Trace.Clear();

        await using (var manager2 = harness.CreateManager(builtInSources: [upgradedSource]))
        {
            await manager2.InitializeAsync(CancellationToken.None);

            var mod = manager2.InstalledMods.Single();
            Assert.That(mod.Version, Is.EqualTo("1.1.0"));
            Assert.That(mod.HasRollback, Is.True);
            Assert.That(mod.PreviousVersion, Is.EqualTo("1.0.0"));
            Assert.That(mod.IsEnabled, Is.False);
            Assert.That(mod.State, Is.EqualTo(ModState.Inactive));
            Assert.That(harness.Trace, Is.Empty);
        }
    }

    [Test]
    public async Task InitializeAsync_BuiltInCacheDeleted_ReinstallsWithoutPhantomRollback()
    {
        await using var harness = new Harness();
        var zip100 = CreateFixtureZipBytes("acme.builtin", "1.0.0");
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateDirectoryIndexBytes("builtin", ("acme.builtin", "1.0.0", "packages/acme.builtin-1.0.0.zip", zip100, true)),
            ["packages/acme.builtin-1.0.0.zip"] = zip100
        };
        var builtInSource = CreateEmbeddedSource("builtin", resources);

        await using (var manager1 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That(manager1.InstalledMods.Single().HasRollback, Is.False);
        }

        // Simulate deleting the cached packages directory while keeping mods-state.json intact.
        var packageStoreDirectory = Path.Combine(harness.Root, "cache", "packages");
        Directory.Delete(packageStoreDirectory, recursive: true);
        Directory.CreateDirectory(packageStoreDirectory);

        await using (var manager2 = harness.CreateManager(builtInSources: [builtInSource]))
        {
            await manager2.InitializeAsync(CancellationToken.None);

            var mod = manager2.InstalledMods.Single();
            Assert.Multiple(() =>
            {
                Assert.That(mod.Version, Is.EqualTo("1.0.0"));
                Assert.That(mod.HasRollback, Is.False);
                Assert.That(mod.PreviousVersion, Is.Null);
                Assert.That(mod.State, Is.EqualTo(ModState.Active));
            });
        }
    }

    [Test]
    public async Task OfficialSource_VisibilityReflectsConfiguredUrlAndPublicKey()
    {
        await using var harness = new Harness();

        await using (var unconfigured = harness.CreateManager(officialUrl: string.Empty, officialPublicKey: string.Empty))
        {
            await unconfigured.InitializeAsync(CancellationToken.None);

            Assert.That(unconfigured.Sources.Any(s => s.Id == ModManager.OfficialSourceId), Is.False);
            var catalogs = await unconfigured.FetchCatalogsAsync();
            Assert.That(catalogs, Is.Empty);
        }

        var (_, publicKey) = ModSignature.GenerateKeyPair();
        await using (var configured = harness.CreateManager(
                         officialUrl: "https://mods.everywhere.test/index.json",
                         officialPublicKey: publicKey))
        {
            await configured.InitializeAsync(CancellationToken.None);

            var official = configured.Sources.Single(s => s.Id == ModManager.OfficialSourceId);
            Assert.Multiple(() =>
            {
                Assert.That(official.Url, Is.EqualTo("https://mods.everywhere.test/index.json"));
                Assert.That(official.IsBuiltIn, Is.True);
                Assert.That(official.IsSignatureRequired, Is.True);
                Assert.That(official.IsEnabled, Is.True);
                Assert.That(official.PublicKey, Is.EqualTo(publicKey));
            });

            var removeResult = await configured.RemoveCustomSourceAsync(ModManager.OfficialSourceId);
            Assert.That(removeResult.Status, Is.EqualTo(ModOperationStatus.Failed));
        }
    }

    [Test]
    public async Task LocalImportReloadRollbackAndCascadeGuards_EnforceConstraintsCleanly()
    {
        await using var harness = new Harness();
        var libDir = Path.Combine(harness.Root, "dev-lib");
        WriteFixtureDirectory(libDir, "acme.lib", "1.0.0", readmeContent: "# Lib v1");

        var appZipPath = Path.Combine(harness.Root, "acme.app-1.0.0.zip");
        await File.WriteAllBytesAsync(
            appZipPath,
            CreateFixtureZipBytes(
                "acme.app",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.lib", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));

        var lib110ZipPath = Path.Combine(harness.Root, "acme.lib-1.1.0.zip");
        await File.WriteAllBytesAsync(lib110ZipPath, CreateFixtureZipBytes("acme.lib", "1.1.0"));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var stateChangedCount = new int[1];
        manager.StateChanged += (_, _) => Interlocked.Increment(ref stateChangedCount[0]);

        var libImport = await manager.ImportDirectoryAsync(libDir);
        Assert.That(libImport.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(await manager.ReadInstalledDocumentAsync("acme.lib", "README.md"), Is.EqualTo("# Lib v1"));

        // Edit unpacked directory README and trigger hot reload.
        await File.WriteAllTextAsync(Path.Combine(libDir, "README.md"), "# Lib v1 Updated");
        var reloaded = await manager.ReloadLocalDirectoryAsync("acme.lib");
        Assert.That(reloaded.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(await manager.ReadInstalledDocumentAsync("acme.lib", "README.md"), Is.EqualTo("# Lib v1 Updated"));

        var appImport = await manager.ImportZipAsync(appZipPath);
        Assert.That(appImport.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(manager.GetReverseDependents("acme.lib"), Is.EqualTo(new[] { "acme.app" }));

        // Disabling shared dependency without cascade requires confirmation.
        var disableGuard = await manager.SetEnabledAsync("acme.lib", isEnabled: false);
        Assert.That(disableGuard.Status, Is.EqualTo(ModOperationStatus.ConfirmationRequired));
        Assert.That(disableGuard.AffectedDependents, Is.EqualTo(new[] { "acme.app" }));

        // Cascading disable shuts down consumer and dependency cleanly.
        var beforeDisable = Volatile.Read(ref stateChangedCount[0]);
        var cascadeDisable = await manager.SetEnabledAsync("acme.lib", isEnabled: false, shouldCascadeDependents: true);
        Assert.That(cascadeDisable.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(Volatile.Read(ref stateChangedCount[0]), Is.EqualTo(beforeDisable + 1));
        Assert.That(manager.InstalledMods.All(mod => !mod.IsEnabled), Is.True);

        // Re-enabling acme.app requires confirmation when its dependency acme.lib is disabled, then succeeds with cascade.
        var enableGuard = await manager.SetEnabledAsync("acme.app", isEnabled: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enableGuard.Status, Is.EqualTo(ModOperationStatus.ConfirmationRequired));
            Assert.That(enableGuard.AffectedDependencies, Is.EqualTo(new[] { "acme.lib" }));
        }

        var beforeEnable = Volatile.Read(ref stateChangedCount[0]);
        var enableApp = await manager.SetEnabledAsync("acme.app", isEnabled: true, shouldCascadeDependencies: true);
        Assert.That(enableApp.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(Volatile.Read(ref stateChangedCount[0]), Is.EqualTo(beforeEnable + 1));
        Assert.That(manager.InstalledMods.All(mod => mod.IsEnabled && mod.State == ModState.Active), Is.True);

        // Upgrade acme.lib via zip and roll back to previous version.
        Assert.That((await manager.ImportZipAsync(lib110ZipPath)).Status, Is.EqualTo(ModOperationStatus.Applied));
        var upgraded = manager.InstalledMods.Single(mod => mod.Id == "acme.lib");
        Assert.That(upgraded.Version, Is.EqualTo("1.1.0"));
        Assert.That(upgraded.HasRollback, Is.True);

        Assert.That((await manager.RollbackAsync("acme.lib")).Status, Is.EqualTo(ModOperationStatus.Applied));
        var rolledBack = manager.InstalledMods.Single(mod => mod.Id == "acme.lib");
        Assert.That(rolledBack.Version, Is.EqualTo("1.0.0"));
        Assert.That(rolledBack.HasRollback, Is.False);

        // Uninstalling acme.lib without cascade requires confirmation; cascading removes both cleanly.
        var uninstallGuard = await manager.UninstallAsync("acme.lib");
        Assert.That(uninstallGuard.Status, Is.EqualTo(ModOperationStatus.ConfirmationRequired));
        Assert.That(uninstallGuard.AffectedDependents, Is.EqualTo(new[] { "acme.app" }));

        var cascadeUninstall = await manager.UninstallAsync("acme.lib", shouldDeleteData: true, shouldCascadeDependents: true);
        Assert.That(cascadeUninstall.Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That(manager.InstalledMods, Is.Empty);
    }

    [Test]
    public async Task SetEnabledAsync_WhenMissingDependencyAvailableInSource_ReturnsConfirmationWithoutSilentDownload()
    {
        await using var harness = new Harness();
        var depZip = CreateFixtureZipBytes("acme.dep", "1.0.0");
        var appDir = Path.Combine(harness.Root, "dev-app");
        WriteFixtureDirectory(appDir, "acme.app", "1.0.0", [new ModDependency { Id = "acme.dep", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);

        var repoResources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateDirectoryIndexBytes("custom", ("acme.dep", "1.0.0", "packages/acme.dep-1.0.0.zip", depZip, false)),
            ["packages/acme.dep-1.0.0.zip"] = depZip
        };
        var source = CreateEmbeddedSource("custom", repoResources);

        await using (var manager1 = harness.CreateManager(builtInSources: [source]))
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.InstallAsync("acme.dep")).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That((await manager1.ImportDirectoryAsync(appDir)).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(
                (await manager1.SetEnabledAsync("acme.dep", isEnabled: false, shouldCascadeDependents: true)).Status,
                Is.EqualTo(ModOperationStatus.Applied));
        }

        // Remove acme.dep from mods-state.json so acme.app remains installed/disabled while acme.dep must be downloaded.
        var statePath = harness.Options.StateFilePath ?? throw new InvalidOperationException("Missing state file path.");
        var stateJson = JsonNode.Parse(await File.ReadAllTextAsync(statePath))?.AsObject()
            ?? throw new InvalidOperationException("Invalid test mods-state.json.");
        var modsNode = stateJson["mods"]?.AsObject() ?? throw new InvalidOperationException("Missing mods property.");
        Assert.That(modsNode.Remove("acme.dep"), Is.True);
        await File.WriteAllTextAsync(statePath, stateJson.ToJsonString());

        await using var manager2 = harness.CreateManager(builtInSources: [source]);
        await manager2.InitializeAsync(CancellationToken.None);

        var enableResult = await manager2.SetEnabledAsync("acme.app", isEnabled: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(enableResult.Status, Is.EqualTo(ModOperationStatus.ConfirmationRequired));
            Assert.That(
                enableResult.SolveResult?.Packages.Any(pkg => pkg.Id == "acme.dep" && !pkg.IsAlreadyInstalledVersion),
                Is.True);
            Assert.That(manager2.InstalledMods.Single(m => m.Id == "acme.app").IsEnabled, Is.False);
            Assert.That(manager2.InstalledMods.Any(m => m.Id == "acme.dep"), Is.False);
        }
    }

    [Test]
    public async Task DisposeAsync_CalledTwiceDirectlyAndThroughHostServiceContainer_IsIdempotent()
    {
        await using var harness = new Harness();

        var directManager = harness.CreateManager();
        await directManager.DisposeAsync();
        await directManager.DisposeAsync();

        // Mirrors ServiceExtensions.AddModding(), where Autofac's Disposer receives both ModManager and IModManager.
        var options = harness.CreateOptions();
        var services = new ServiceCollection()
            .AddSingleton(sp => new ModManager(sp, options))
            .AddSingleton<IModManager>(sp => sp.GetRequiredService<ModManager>());
        var container = new HostServiceContainer(services);
        _ = container.GetRequiredService<IModManager>();

        await container.DisposeAsync();
    }

    [Test]
    public async Task SetEnabledAsync_WhenHotUnloadRequiresRestart_MarksDisabledModPendingRestart()
    {
        await using var harness = new Harness();
        var modDir = Path.Combine(harness.Root, "dev", "acme.sticky");
        WriteFixtureDirectory(
            modDir,
            "acme.sticky",
            "1.0.0",
            entryType: "Everywhere.Core.Tests.Modding.Fixtures.FailingStopMod");

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);
        Assert.That((await manager.ImportDirectoryAsync(modDir)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var disableResult = await manager.SetEnabledAsync("acme.sticky", isEnabled: false);
        var summary = manager.InstalledMods.Single(m => m.Id == "acme.sticky");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(disableResult.Status, Is.EqualTo(ModOperationStatus.RestartRequired));
            Assert.That(manager.IsRestartRequired, Is.True);
            Assert.That(summary.IsEnabled, Is.False);
            Assert.That(summary.IsPendingRestart, Is.True);
        }
    }

    [Test]
    public async Task StartupInitializeAndCleanupFailure_LeavesErrorStateAndIsolatesSiblingPendingStateAcrossToggleUninstallAndCancel()
    {
        await using var harness = new Harness();
        var healthyDir = Path.Combine(harness.Root, "seed", "acme.aa.healthy");
        WriteFixtureDirectory(healthyDir, "acme.aa.healthy", "1.0.0");
        var brokenDir = Path.Combine(harness.Root, "seed", "acme.broken");
        WriteFixtureDirectory(
            brokenDir,
            "acme.broken",
            "1.0.0",
            entryType: "Everywhere.Core.Tests.Modding.Fixtures.FailingInitializeAndStopMod");
        var packageStore = new ModPackageStore(
            harness.Options.PackageStoreDirectory!,
            harness.Options.DataDirectory!,
            harness.Options.StagingDirectory!);
        var stateStore = new ModStateStore(harness.Options.StateFilePath!, packageStore);
        stateStore.Load();
        var healthyInstall = await packageStore.ImportDirectoryAsync(healthyDir);
        stateStore.RecordInstallOrUpdate("acme.aa.healthy", healthyInstall, ModStateRecord.LocalZipSourceId, ModInstallIntent.Explicit, shouldSave: false);
        var brokenInstall = await packageStore.ImportDirectoryAsync(brokenDir);
        stateStore.RecordInstallOrUpdate("acme.broken", brokenInstall, ModStateRecord.LocalZipSourceId, ModInstallIntent.Explicit);

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);

            var healthy = manager1.InstalledMods.Single(m => m.Id == "acme.aa.healthy");
            var broken = manager1.InstalledMods.Single(m => m.Id == "acme.broken");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(manager1.IsRestartRequired, Is.True);
                Assert.That(manager1.IsPersistenceReconciliationRequired, Is.False);
                Assert.That(healthy.State, Is.EqualTo(ModState.Active));
                Assert.That(healthy.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));
                Assert.That(broken.State, Is.EqualTo(ModState.Failed));
                Assert.That(broken.IsEnabled, Is.True);
                Assert.That(broken.IsPendingRestart, Is.False);
                Assert.That(broken.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));
                Assert.That(broken.PendingOperation, Is.Null);
                Assert.That(broken.Diagnostics.Select(d => d.Code), Does.Contain("ModBinaryIncompatible"));
                Assert.That(broken.Diagnostics.Select(d => d.Code), Does.Contain("ModInitializeCleanupFailed"));
                Assert.That(broken.Diagnostics.Select(d => d.Code), Does.Not.Contain("ModRetirementFailed"));
            }

            // Uninstall -> Cancel -> Uninstall, and verify toggling broken mod back on NEVER pollutes healthy sibling mods.
            var uninstallResult = await manager1.UninstallAsync("acme.broken");
            var afterUninstall = manager1.InstalledMods.Single(m => m.Id == "acme.broken");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(uninstallResult.Status, Is.EqualTo(ModOperationStatus.RestartRequired));
                Assert.That(afterUninstall.PendingOperation?.Kind, Is.EqualTo(ModPendingOperationKind.Uninstall));
                Assert.That(afterUninstall.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.Uninstall));
                Assert.That(manager1.InstalledMods.Single(m => m.Id == "acme.aa.healthy").PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));
            }

            var cancelResult = await manager1.CancelPendingOperationAsync("acme.broken");
            var afterCancel = manager1.InstalledMods.Single(m => m.Id == "acme.broken");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cancelResult.Status, Is.EqualTo(ModOperationStatus.Applied));
                Assert.That(afterCancel.IsEnabled, Is.True);
                Assert.That(afterCancel.PendingOperation, Is.Null);
                Assert.That(afterCancel.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));
            }

            // Toggling healthy sibling off then back on auto-cancels pending disable cleanly.
            await manager1.SetEnabledAsync("acme.aa.healthy", isEnabled: false);
            Assert.That(manager1.InstalledMods.Single(m => m.Id == "acme.aa.healthy").PendingRestartKind, Is.EqualTo(ModPendingRestartKind.Disable));
            await manager1.SetEnabledAsync("acme.aa.healthy", isEnabled: true);
            Assert.That(manager1.InstalledMods.Single(m => m.Id == "acme.aa.healthy").PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));

            // Enabling broken mod after queuing uninstall also never pollutes unrelated enabled mods.
            await manager1.UninstallAsync("acme.broken");
            await manager1.SetEnabledAsync("acme.broken", isEnabled: true);
            Assert.That(manager1.InstalledMods.Single(m => m.Id == "acme.aa.healthy").PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));

            // Queue final uninstall so cold restart removes acme.broken while keeping acme.aa.healthy active.
            await manager1.UninstallAsync("acme.broken");
        }

        // Next cold start reconciles the queued uninstall before loading any mod assemblies.
        await using var manager2 = harness.CreateManager();
        await manager2.InitializeAsync(CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager2.IsRestartRequired, Is.False);
            Assert.That(manager2.InstalledMods.Select(m => m.Id), Is.EqualTo(new[] { "acme.aa.healthy" }));
            Assert.That(manager2.InstalledMods.Single().State, Is.EqualTo(ModState.Active));
        }
    }

    [Test]
    public async Task ImportArchiveAsync_WhileEngineIsRestartRequired_QueuesReplacementUpdateAndSupportsCancellation()
    {
        await using var harness = new Harness();
        var brokenDir = Path.Combine(harness.Root, "seed", "acme.broken");
        WriteFixtureDirectory(
            brokenDir,
            "acme.broken",
            "1.0.0",
            entryType: "Everywhere.Core.Tests.Modding.Fixtures.FailingInitializeAndStopMod");
        var packageStore = new ModPackageStore(
            harness.Options.PackageStoreDirectory!,
            harness.Options.DataDirectory!,
            harness.Options.StagingDirectory!);
        var stateStore = new ModStateStore(harness.Options.StateFilePath!, packageStore);
        stateStore.Load();
        var seededInstall = await packageStore.ImportDirectoryAsync(brokenDir);
        stateStore.RecordInstallOrUpdate("acme.broken", seededInstall, ModStateRecord.LocalZipSourceId, ModInstallIntent.Explicit);

        var fixedZipPath = Path.Combine(harness.Root, "acme.broken-1.0.1.zip");
        await File.WriteAllBytesAsync(fixedZipPath, CreateFixtureZipBytes("acme.broken", "1.0.1"));

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That(manager1.IsRestartRequired, Is.True);

            var firstImport = await manager1.ImportZipAsync(fixedZipPath);
            var stagedSummary = manager1.InstalledMods.Single(m => m.Id == "acme.broken");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstImport.Status, Is.EqualTo(ModOperationStatus.RestartRequired));
                Assert.That(stagedSummary.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.Update));
                Assert.That(stagedSummary.PendingOperation?.TargetInstallation?.Version, Is.EqualTo("1.0.1"));
                Assert.That(stagedSummary.Diagnostics.Select(d => d.Code), Does.Contain("ModBinaryIncompatible"));
            }

            // Canceling the staged update cleanly clears PendingOperation, then re-importing stages it again.
            Assert.That((await manager1.CancelPendingOperationAsync("acme.broken")).Status, Is.EqualTo(ModOperationStatus.Applied));
            var afterCancel = manager1.InstalledMods.Single(m => m.Id == "acme.broken");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterCancel.PendingOperation, Is.Null);
                Assert.That(afterCancel.PendingRestartKind, Is.EqualTo(ModPendingRestartKind.None));
            }

            Assert.That((await manager1.ImportZipAsync(fixedZipPath)).Status, Is.EqualTo(ModOperationStatus.RestartRequired));
        }

        harness.Trace.Clear();
        await using var manager2 = harness.CreateManager();
        await manager2.InitializeAsync(CancellationToken.None);
        var activated = manager2.InstalledMods.Single(m => m.Id == "acme.broken");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager2.IsRestartRequired, Is.False);
            Assert.That(activated.Version, Is.EqualTo("1.0.1"));
            Assert.That(activated.State, Is.EqualTo(ModState.Active));
            Assert.That(activated.PendingOperation, Is.Null);
            Assert.That(harness.Trace, Does.Contain("init:acme.broken:1.0.1"));
        }
    }

    [Test]
    public async Task UninstallAsync_WhenStateFileSaveIsBlockedAfterEngineUnload_PreservesFilesAndRequiresRestart()
    {
        await using var harness = new Harness();
        var modDir = Path.Combine(harness.Root, "dev", "acme.persist.fail");
        WriteFixtureDirectory(modDir, "acme.persist.fail", "1.0.0");

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);
        Assert.That((await manager.ImportDirectoryAsync(modDir)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var dataDir = Path.Combine(harness.Options.DataDirectory!, "acme.persist.fail");
        Directory.CreateDirectory(dataDir);
        var dataFile = Path.Combine(dataDir, "prefs.json");
        await File.WriteAllTextAsync(dataFile, "{\"important\":true}");

        var statePath = harness.Options.StateFilePath!;

        ModOperationResult uninstallResult;
        using (BlockStateReplacement(statePath))
        {
            uninstallResult = await manager.UninstallAsync("acme.persist.fail", shouldDeleteData: true);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(uninstallResult.Status, Is.EqualTo(ModOperationStatus.RestartRequired));
            Assert.That(uninstallResult.Diagnostics.Any(d => d.Code == "StatePersistenceFailed"), Is.True);
            Assert.That(manager.IsRestartRequired, Is.True);
            Assert.That(File.Exists(dataFile), Is.True);
        }

        // Subsequent mutations stay blocked until restart reconciles live runtime with disk state.
        var subsequentResult = await manager.SetEnabledAsync("acme.persist.fail", isEnabled: false);
        Assert.That(subsequentResult.Status, Is.EqualTo(ModOperationStatus.RestartRequired));

        var reloadedState = JsonNode.Parse(await File.ReadAllTextAsync(statePath));
        Assert.That(reloadedState?["mods"]?["acme.persist.fail"]?["activeInstallation"], Is.Not.Null);
    }

    [TestCase("id")]
    [TestCase("version")]
    [TestCase("dependency")]
    [TestCase("entry")]
    [TestCase("license")]
    public async Task InstallAsync_WhenArtifactManifestDiffersFromIndex_RejectsBeforeApply(string mismatchKind)
    {
        await using var harness = new Harness();
        var existingId = mismatchKind == "version" ? "acme.target" : "acme.existing";
        var existingZip = CreateFixtureZipBytes(existingId, "1.0.0");
        var mismatchedZip = mismatchKind switch
        {
            "id" => CreateFixtureZipBytes("acme.actual", "9.0.0"),
            "version" => CreateFixtureZipBytes("acme.target", "2.1.0"),
            "dependency" => CreateFixtureZipBytes(
                "acme.target",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.existing", Version = "[1.0.0,2.0.0)", Assemblies = ["ExtraAsm"] }]),
            "entry" => CreateFixtureZipBytes("acme.target", "1.0.0", modApiVersion: "[1.5.0,2.0.0)"),
            "license" => CreateFixtureZipBytes(
                "acme.target",
                "1.0.0",
                license: new ModLicense { Spdx = "Proprietary", File = "README.md", IsAcceptanceRequired = true }),
            _ => throw new ArgumentOutOfRangeException(nameof(mismatchKind))
        };

        var targetEntry = mismatchKind == "version"
            ? CreateIndexEntry(
                "acme.target",
                "1.0.0",
                "packages/existing.zip",
                existingZip,
                versions:
                [
                    CreateIndexVersion("1.0.0", "packages/existing.zip", existingZip),
                    CreateIndexVersion("2.0.0", "packages/mismatched.zip", mismatchedZip)
                ])
            : CreateIndexEntry("acme.target", "1.0.0", "packages/mismatched.zip", mismatchedZip);

        var indexEntries = mismatchKind == "version"
            ? new[] { targetEntry }
            : new[] { CreateIndexEntry(existingId, "1.0.0", "packages/existing.zip", existingZip), targetEntry };

        var repoResources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateCustomIndexBytes("custom", indexEntries),
            ["packages/existing.zip"] = existingZip,
            ["packages/mismatched.zip"] = mismatchedZip
        };
        var source = CreateEmbeddedSource("custom", repoResources);

        await using var manager = harness.CreateManager(builtInSources: [source]);
        await manager.InitializeAsync(CancellationToken.None);
        Assert.That((await manager.InstallAsync(existingId, versionRange: "[1.0.0]")).Status, Is.EqualTo(ModOperationStatus.Applied));

        harness.Trace.Clear();
        var result = mismatchKind == "version"
            ? await manager.UpdateAsync("acme.target", versionRange: "[2.0.0]")
            : await manager.InstallAsync("acme.target");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Failed));
            if (mismatchKind == "id") Assert.That(result.Message, Does.Contain("acme.actual"));
            Assert.That(harness.Trace, Is.Empty);
            Assert.That(manager.InstalledMods.Select(static m => m.Id), Is.EqualTo(new[] { existingId }));
            Assert.That(manager.InstalledMods.Single().Version, Is.EqualTo("1.0.0"));
            Assert.That(manager.InstalledMods.Single().State, Is.EqualTo(ModState.Active));
            Assert.That(
                Directory.GetFiles(
                    Path.Combine(harness.Options.PackageStoreDirectory!, "packages"),
                    ModManifestFile.FileName,
                    SearchOption.AllDirectories),
                Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task InstallAsync_WhenArtifactSemanticallyMatchesIndexWithNormalizedFormatting_InstallsSuccessfully()
    {
        await using var harness = new Harness();
        var zip = CreateFixtureZipBytes("acme.normalized", "1.0.0", modApiVersion: "[1.0.0,2.0.0)", readmeContent: "# Custom");
        var normalizedVersion = new ModIndexVersion
        {
            Version = "1.0.0",
            PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Entry = new UniversalModEntry
            {
                Assembly = Path.GetFileName(typeof(ModManagerTests).Assembly.Location),
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [Path.GetFileName(typeof(ModManagerTests).Assembly.Location)],
                Framework = "net11.0",
                ModApiVersion = "[1.0, 2.0)"
            },
            Artifact = new ModArtifact
            {
                Url = "packages/normalized.zip",
                Size = zip.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(zip))
            }
        };

        var repoResources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = CreateCustomIndexBytes(
                "custom",
                [CreateIndexEntry("acme.normalized", "1.0.0", "packages/normalized.zip", zip, versions: [normalizedVersion])]),
            ["packages/normalized.zip"] = zip
        };
        var source = CreateEmbeddedSource("custom", repoResources);

        await using var manager = harness.CreateManager(builtInSources: [source]);
        await manager.InitializeAsync(CancellationToken.None);

        var result = await manager.InstallAsync("acme.normalized");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(manager.InstalledMods.Single().State, Is.EqualTo(ModState.Active));
            Assert.That(harness.Trace, Is.EqualTo(new[] { "init:acme.normalized:1.0.0" }));
        }
    }

    [Test]
    public async Task EnterProtectedActivationScope_WhenIndirectlyRetiringProtectedConsumer_RejectsWithoutMutation()
    {
        await using var harness = new Harness();
        var baseDir = Path.Combine(harness.Root, "r3-base");
        var consumerDir = Path.Combine(harness.Root, "r3-consumer");
        WriteFixtureDirectory(baseDir, "acme.r3.base", "1.0.0");
        WriteFixtureDirectory(
            consumerDir,
            "acme.r3.consumer",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.r3.base", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var imported = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(baseDir, ModLocalImportKind.Directory),
            new ModLocalImportItem(consumerDir, ModLocalImportKind.Directory)
        ]);
        Assert.That(imported.Status, Is.EqualTo(ModOperationStatus.Applied), imported.Message);

        using (ModManager.EnterProtectedActivationScope("acme.r3.consumer"))
        {
            var cascadeDisable = await manager.SetEnabledAsync(
                "acme.r3.base",
                isEnabled: false,
                shouldCascadeDependents: true);
            var cascadeUninstall = await manager.UninstallAsync(
                "acme.r3.base",
                shouldDeleteData: false,
                shouldCascadeDependents: true);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(cascadeDisable.Status, Is.EqualTo(ModOperationStatus.Failed));
                Assert.That(cascadeDisable.Message, Does.Contain("acme.r3.consumer"));
                Assert.That(cascadeUninstall.Status, Is.EqualTo(ModOperationStatus.Failed));
                Assert.That(cascadeUninstall.Message, Does.Contain("acme.r3.consumer"));
                Assert.That(manager.IsRestartRequired, Is.False);
                Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r3.base").IsEnabled, Is.True);
                Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r3.consumer").IsEnabled, Is.True);
            }
        }

        // After the protected scope exits, disabling the base mod with cascade succeeds normally.
        var afterScope = await manager.SetEnabledAsync(
            "acme.r3.base",
            isEnabled: false,
            shouldCascadeDependents: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterScope.Status, Is.EqualTo(ModOperationStatus.Applied), afterScope.Message);
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r3.base").IsEnabled, Is.False);
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r3.consumer").IsEnabled, Is.False);
        }
    }

    [TestCase(ModLocalImportKind.Zip, false)]
    [TestCase(ModLocalImportKind.Directory, true)]
    public async Task LocalImportSingleAndBatch_WhenRequiredDependencyDisabled_MarksBlockedWithDependencyDisabledWithoutEnablingIt(
        ModLocalImportKind importKind,
        bool useSingleItemBatch
    )
    {
        await using var harness = new Harness();
        var baseDir = Path.Combine(harness.Root, "r6-base");
        var midDir = Path.Combine(harness.Root, "r6-mid");
        var appDir = Path.Combine(harness.Root, "r6-app");
        var appZip = Path.Combine(harness.Root, "r6-app.zip");

        WriteFixtureDirectory(baseDir, "acme.r6.base", "1.0.0");
        WriteFixtureDirectory(
            midDir,
            "acme.r6.mid",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.r6.base", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);
        WriteFixtureDirectory(
            appDir,
            "acme.r6.app",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.r6.mid", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);
        ZipFile.CreateFromDirectory(appDir, appZip);

        await using (var manager = harness.CreateManager())
        {
            await manager.InitializeAsync(CancellationToken.None);

            var seedResult = await manager.ImportLocalBatchAsync(
            [
                new ModLocalImportItem(baseDir, ModLocalImportKind.Directory),
                new ModLocalImportItem(midDir, ModLocalImportKind.Directory)
            ]);
            Assert.That(seedResult.Status, Is.EqualTo(ModOperationStatus.Applied), seedResult.Message);

            // Disable base (cascading to mid) before importing the consumer app.
            Assert.That(
                (await manager.SetEnabledAsync("acme.r6.base", isEnabled: false, shouldCascadeDependents: true)).Status,
                Is.EqualTo(ModOperationStatus.Applied));

            var importPath = importKind == ModLocalImportKind.Zip ? appZip : appDir;
            var result = useSingleItemBatch
                ? await manager.ImportLocalBatchAsync([new ModLocalImportItem(importPath, importKind)])
                : importKind == ModLocalImportKind.Zip
                    ? await manager.ImportZipAsync(appZip)
                    : await manager.ImportDirectoryAsync(appDir);

            var appSummary = manager.InstalledMods.Single(static m => m.Id == "acme.r6.app");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
                Assert.That(result.Diagnostics.Any(static d =>
                    d.ModId == "acme.r6.app" && d.Code == "DependencyDisabled" && d.Arguments.SequenceEqual(["acme.r6.mid"])),
                    Is.True);
                Assert.That(appSummary.IsEnabled, Is.True);
                Assert.That(appSummary.State, Is.EqualTo(ModState.Blocked));
                Assert.That(appSummary.Diagnostics.Any(static d => d.Code == "DependencyDisabled" && d.Arguments.SequenceEqual(["acme.r6.mid"])), Is.True);
                Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r6.mid").IsEnabled, Is.False);
                Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r6.mid").State, Is.EqualTo(ModState.Inactive));
                Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r6.base").IsEnabled, Is.False);
            }
        }

        // After restart, startup also surfaces DependencyDisabled without auto-enabling the disabled dependency,
        // and enabling the dependency chain activates the blocked consumer automatically.
        await using (var restarted = harness.CreateManager())
        {
            await restarted.InitializeAsync(CancellationToken.None);
            var appBeforeEnable = restarted.InstalledMods.Single(static m => m.Id == "acme.r6.app");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(appBeforeEnable.State, Is.EqualTo(ModState.Blocked));
                Assert.That(appBeforeEnable.Diagnostics.Any(static d =>
                    d.Code == "DependencyDisabled" && d.Arguments.SequenceEqual(["acme.r6.mid"])),
                    Is.True);
                Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.r6.mid").IsEnabled, Is.False);
            }

            var enableDepResult = await restarted.SetEnabledAsync("acme.r6.mid", isEnabled: true, shouldCascadeDependencies: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(enableDepResult.Status, Is.EqualTo(ModOperationStatus.Applied), enableDepResult.Message);
                Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.r6.base").State, Is.EqualTo(ModState.Active));
                Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.r6.mid").State, Is.EqualTo(ModState.Active));
                Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.r6.app").State, Is.EqualTo(ModState.Active));
            }
        }
    }

    [TestCase(ModLocalImportKind.Zip, false)]
    [TestCase(ModLocalImportKind.Directory, true)]
    public async Task LocalImportSingleAndBatch_WhenRequiredDependencyMissing_InstallsBlockedModUntilDependencyArrives(
        ModLocalImportKind importKind,
        bool useSingleItemBatch
    )
    {
        await using var harness = new Harness();
        var absentZip = Path.Combine(harness.Root, "r6-absent.zip");
        var appDir = Path.Combine(harness.Root, "r6-missing-app");
        var appZip = Path.Combine(harness.Root, "r6-missing-app.zip");
        File.WriteAllBytes(absentZip, CreateFixtureZipBytes("acme.r6.absent", "1.0.0"));
        WriteFixtureDirectory(
            appDir,
            "acme.r6.missing",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.r6.absent", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);
        ZipFile.CreateFromDirectory(appDir, appZip);

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var importPath = importKind == ModLocalImportKind.Zip ? appZip : appDir;
        var result = useSingleItemBatch
            ? await manager.ImportLocalBatchAsync([new ModLocalImportItem(importPath, importKind)])
            : importKind == ModLocalImportKind.Zip
                ? await manager.ImportZipAsync(appZip)
                : await manager.ImportDirectoryAsync(appDir);

        var blockedSummary = manager.InstalledMods.Single(static m => m.Id == "acme.r6.missing");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(
                result.Diagnostics.Any(static d =>
                    d.ModId == "acme.r6.missing" &&
                    d.Code == "MissingDependency" &&
                    d.Arguments.SequenceEqual(["acme.r6.absent", "[1.0.0,2.0.0)"])),
                Is.True);
            Assert.That(blockedSummary.State, Is.EqualTo(ModState.Blocked));
            Assert.That(blockedSummary.IsEnabled, Is.True);
        }

        var depImportResult = await manager.ImportZipAsync(absentZip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(depImportResult.Status, Is.EqualTo(ModOperationStatus.Applied), depImportResult.Message);
            Assert.That(depImportResult.Diagnostics, Is.Empty);
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r6.absent").State, Is.EqualTo(ModState.Active));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.r6.missing").State, Is.EqualTo(ModState.Active));
        }
    }

    // Local updates follow startup/engine semantics: the imported version installs and retains a rollback slot,
    // any newly broken consumer stays visible as Blocked with MissingDependency, and RollbackAsync restores it.
    [TestCase(true)]
    [TestCase(false)]
    public async Task LocalImport_WhenUpdatingDependencyBreaksConsumer_RetainsRollbackAndBlocksConsumerUntilRolledBack(
        bool shouldUpdatedDependencyDeclareDependency
    )
    {
        await using var harness = new Harness();
        var depBaseDir = Path.Combine(harness.Root, "p2-dep-d");
        var libV1Dir = Path.Combine(harness.Root, "p2-lib-v1");
        var libV2Zip = Path.Combine(harness.Root, "p2-lib-v2.zip");
        var appDir = Path.Combine(harness.Root, "p2-app");

        WriteFixtureDirectory(depBaseDir, "acme.p2.d", "1.0.0");
        WriteFixtureDirectory(
            libV1Dir,
            "acme.p2.b",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.p2.d", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);
        WriteFixtureDirectory(
            appDir,
            "acme.p2.a",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.p2.b", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);
        File.WriteAllBytes(
            libV2Zip,
            CreateFixtureZipBytes(
                "acme.p2.b",
                "2.0.0",
                dependencies: shouldUpdatedDependencyDeclareDependency
                    ? [new ModDependency { Id = "acme.p2.d", Version = "[1.0.0,2.0.0)", Assemblies = [] }]
                    : null));

        await using (var manager = harness.CreateManager())
        {
            await manager.InitializeAsync(CancellationToken.None);

            var batchSetup = await manager.ImportLocalBatchAsync(
            [
                new ModLocalImportItem(appDir, ModLocalImportKind.Directory),
                new ModLocalImportItem(libV1Dir, ModLocalImportKind.Directory),
                new ModLocalImportItem(depBaseDir, ModLocalImportKind.Directory)
            ]);
            Assert.That(batchSetup.Status, Is.EqualTo(ModOperationStatus.Applied));

            var updateResult = await manager.ImportZipAsync(libV2Zip);

            var app = manager.InstalledMods.Single(static m => m.Id == "acme.p2.a");
            var lib = manager.InstalledMods.Single(static m => m.Id == "acme.p2.b");
            var depD = manager.InstalledMods.Single(static m => m.Id == "acme.p2.d");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(updateResult.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
                Assert.That(
                    updateResult.Diagnostics.Any(static d =>
                        d.ModId == "acme.p2.a" &&
                        d.Code == "MissingDependency" &&
                        d.Arguments.SequenceEqual(["acme.p2.b", "[1.0.0,2.0.0)"])),
                    Is.True);
                Assert.That(app.State, Is.EqualTo(ModState.Blocked));
                Assert.That(lib.Version, Is.EqualTo("2.0.0"));
                Assert.That(lib.State, Is.EqualTo(ModState.Active));
                Assert.That(lib.HasRollback, Is.True);
                Assert.That(lib.PreviousVersion, Is.EqualTo("1.0.0"));
                Assert.That(depD.State, Is.EqualTo(ModState.Active));
            }
        }

        await using var restarted = harness.CreateManager();
        await restarted.InitializeAsync(CancellationToken.None);
        Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.p2.a").State, Is.EqualTo(ModState.Blocked));

        var rollbackResult = await restarted.RollbackAsync("acme.p2.b");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rollbackResult.Status, Is.EqualTo(ModOperationStatus.Applied), rollbackResult.Message);
            Assert.That(rollbackResult.Diagnostics, Is.Empty);
            Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.p2.a").State, Is.EqualTo(ModState.Active));
            Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.p2.b").Version, Is.EqualTo("1.0.0"));
            Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.p2.b").State, Is.EqualTo(ModState.Active));
            Assert.That(restarted.InstalledMods.Single(static m => m.Id == "acme.p2.d").State, Is.EqualTo(ModState.Active));
        }
    }

    [Test]
    public async Task LocalBatchImport_WhenBatchContainsCorruptValidAndMissingDependencyPackages_LoadsValidAndBlocksMissing()
    {
        await using var harness = new Harness();
        var missingDepZip = Path.Combine(harness.Root, "batch-missing.zip");
        var unrelatedZip = Path.Combine(harness.Root, "batch-unrelated.zip");
        var corruptZip = Path.Combine(harness.Root, "batch-corrupt.zip");

        File.WriteAllBytes(
            missingDepZip,
            CreateFixtureZipBytes(
                "acme.batch.a",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.batch.absent", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));
        File.WriteAllBytes(unrelatedZip, CreateFixtureZipBytes("acme.batch.x", "1.0.0"));
        await File.WriteAllBytesAsync(corruptZip, "not-a-zip"u8.ToArray());

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var result = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(corruptZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(missingDepZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(unrelatedZip, ModLocalImportKind.Zip)
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(result.Diagnostics.Any(static d => d.Code == "LocalImportFailed"), Is.True);
            Assert.That(
                result.Diagnostics.Any(static d =>
                    d.ModId == "acme.batch.a" &&
                    d.Code == "MissingDependency" &&
                    d.Arguments.SequenceEqual(["acme.batch.absent", "[1.0.0,2.0.0)"])),
                Is.True);
            Assert.That(manager.InstalledMods, Has.Count.EqualTo(2));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.batch.x").State, Is.EqualTo(ModState.Active));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.batch.a").State, Is.EqualTo(ModState.Blocked));
        }
    }

    [Test]
    public async Task LocalBatchImport_WhenConsumerAndDependencyUpgradeTogether_AppliesBoth()
    {
        await using var harness = new Harness();
        var libV1Zip = Path.Combine(harness.Root, "coop-lib-v1.zip");
        var libV2Zip = Path.Combine(harness.Root, "coop-lib-v2.zip");
        var appV1Zip = Path.Combine(harness.Root, "coop-app-v1.zip");
        var appV2Zip = Path.Combine(harness.Root, "coop-app-v2.zip");

        File.WriteAllBytes(libV1Zip, CreateFixtureZipBytes("acme.coop.b", "1.0.0"));
        File.WriteAllBytes(libV2Zip, CreateFixtureZipBytes("acme.coop.b", "2.0.0"));
        File.WriteAllBytes(
            appV1Zip,
            CreateFixtureZipBytes(
                "acme.coop.a",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.coop.b", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));
        File.WriteAllBytes(
            appV2Zip,
            CreateFixtureZipBytes(
                "acme.coop.a",
                "2.0.0",
                dependencies: [new ModDependency { Id = "acme.coop.b", Version = "[2.0.0,3.0.0)", Assemblies = [] }]));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        Assert.That((await manager.ImportZipAsync(libV1Zip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That((await manager.ImportZipAsync(appV1Zip)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var upgradeResult = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(libV2Zip, ModLocalImportKind.Zip),
            new ModLocalImportItem(appV2Zip, ModLocalImportKind.Zip)
        ]);

        var lib = manager.InstalledMods.Single(static m => m.Id == "acme.coop.b");
        var app = manager.InstalledMods.Single(static m => m.Id == "acme.coop.a");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(upgradeResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(lib.Version, Is.EqualTo("2.0.0"));
            Assert.That(lib.State, Is.EqualTo(ModState.Active));
            Assert.That(app.Version, Is.EqualTo("2.0.0"));
            Assert.That(app.State, Is.EqualTo(ModState.Active));
        }
    }

    [Test]
    public async Task LocalImport_WhenIncompatibleConsumerIsDisabled_AllowsDependencyUpgrade()
    {
        await using var harness = new Harness();
        var libV1Zip = Path.Combine(harness.Root, "disabled-lib-v1.zip");
        var libV2Zip = Path.Combine(harness.Root, "disabled-lib-v2.zip");
        var appZip = Path.Combine(harness.Root, "disabled-app-v1.zip");

        File.WriteAllBytes(libV1Zip, CreateFixtureZipBytes("acme.dis.b", "1.0.0"));
        File.WriteAllBytes(libV2Zip, CreateFixtureZipBytes("acme.dis.b", "2.0.0"));
        File.WriteAllBytes(
            appZip,
            CreateFixtureZipBytes(
                "acme.dis.a",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.dis.b", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        Assert.That((await manager.ImportZipAsync(libV1Zip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That((await manager.ImportZipAsync(appZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That((await manager.SetEnabledAsync("acme.dis.a", isEnabled: false)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var upgradeResult = await manager.ImportZipAsync(libV2Zip);

        var lib = manager.InstalledMods.Single(static m => m.Id == "acme.dis.b");
        var app = manager.InstalledMods.Single(static m => m.Id == "acme.dis.a");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(upgradeResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(lib.Version, Is.EqualTo("2.0.0"));
            Assert.That(lib.State, Is.EqualTo(ModState.Active));
            Assert.That(app.IsEnabled, Is.False);
            Assert.That(app.State, Is.EqualTo(ModState.Inactive));
        }
    }

    // Platform-unsupported mods remain installable as Skipped without affecting unrelated imports,
    // while consumers requiring them stay Blocked until a compatible rollback/replacement activates.
    [Test]
    public async Task LocalImport_PlatformSkippedContract_LoadsAsSkippedBlocksDependentsAndSupportsRollback()
    {
        await using var harness = new Harness();
        var unsupportedPlatform = OperatingSystem.IsMacOS() ? "win-x64" : "osx-arm64";
        var skippedZip = Path.Combine(harness.Root, "platform-skipped.zip");
        var unrelatedZip = Path.Combine(harness.Root, "platform-unrelated.zip");
        var needsSkippedZip = Path.Combine(harness.Root, "platform-consumer.zip");
        var libV1Zip = Path.Combine(harness.Root, "platform-lib-v1.zip");
        var libV2SkippedZip = Path.Combine(harness.Root, "platform-lib-v2-skipped.zip");
        var appZip = Path.Combine(harness.Root, "platform-app-v1.zip");

        File.WriteAllBytes(skippedZip, CreateFixtureZipBytes("acme.plat.skip", "1.0.0", platform: unsupportedPlatform));
        File.WriteAllBytes(unrelatedZip, CreateFixtureZipBytes("acme.plat.unrelated", "1.0.0"));
        File.WriteAllBytes(
            needsSkippedZip,
            CreateFixtureZipBytes(
                "acme.plat.needs.skip",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.plat.skip", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));
        File.WriteAllBytes(libV1Zip, CreateFixtureZipBytes("acme.plat.b", "1.0.0"));
        File.WriteAllBytes(libV2SkippedZip, CreateFixtureZipBytes("acme.plat.b", "2.0.0", platform: unsupportedPlatform));
        File.WriteAllBytes(
            appZip,
            CreateFixtureZipBytes(
                "acme.plat.a",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.plat.b", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var skipInstall = await manager.ImportZipAsync(skippedZip);
        var unrelatedInstall = await manager.ImportZipAsync(unrelatedZip);
        var consumerInstall = await manager.ImportZipAsync(needsSkippedZip);

        Assert.That((await manager.ImportZipAsync(libV1Zip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That((await manager.ImportZipAsync(appZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        var replaceWithSkippedResult = await manager.ImportZipAsync(libV2SkippedZip);

        var skippedSummary = manager.InstalledMods.Single(static m => m.Id == "acme.plat.skip");
        var unrelatedSummary = manager.InstalledMods.Single(static m => m.Id == "acme.plat.unrelated");
        var needsSkippedSummary = manager.InstalledMods.Single(static m => m.Id == "acme.plat.needs.skip");
        var libSummary = manager.InstalledMods.Single(static m => m.Id == "acme.plat.b");
        var appSummary = manager.InstalledMods.Single(static m => m.Id == "acme.plat.a");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(skipInstall.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(skippedSummary.IsEnabled, Is.True);
            Assert.That(skippedSummary.State, Is.EqualTo(ModState.Skipped));
            Assert.That(unrelatedInstall.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(unrelatedSummary.State, Is.EqualTo(ModState.Active));
            Assert.That(consumerInstall.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(needsSkippedSummary.State, Is.EqualTo(ModState.Blocked));
            Assert.That(replaceWithSkippedResult.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(libSummary.Version, Is.EqualTo("2.0.0"));
            Assert.That(libSummary.State, Is.EqualTo(ModState.Skipped));
            Assert.That(libSummary.HasRollback, Is.True);
            Assert.That(appSummary.State, Is.EqualTo(ModState.Blocked));
        }

        var rollbackResult = await manager.RollbackAsync("acme.plat.b");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rollbackResult.Status, Is.EqualTo(ModOperationStatus.Applied), rollbackResult.Message);
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.plat.b").Version, Is.EqualTo("1.0.0"));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.plat.b").State, Is.EqualTo(ModState.Active));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.plat.a").State, Is.EqualTo(ModState.Active));
        }
    }

    // After a host upgrade, previously installed mods that are now host-incompatible (Failed) stay isolated
    // for unrelated local imports, enable toggles, and store plans, while direct dependents enter as Blocked.
    [Test]
    public async Task HostIncompatibleInstalledMod_ActsAsIsolatedItemForUnrelatedOperationsButBlocksDirectDependents()
    {
        await using var harness = new Harness();
        var oldModZip = Path.Combine(harness.Root, "host-old-mod.zip");
        var disabledOkZip = Path.Combine(harness.Root, "host-disabled-ok.zip");
        var newLocalZip = Path.Combine(harness.Root, "host-new-local.zip");
        var needsOldZip = Path.Combine(harness.Root, "host-needs-old.zip");
        var secondUnrelatedZip = Path.Combine(harness.Root, "host-unrelated-2.zip");
        var storeZipBytes = CreateFixtureZipBytes("acme.host.store", "1.0.0");

        File.WriteAllBytes(oldModZip, CreateFixtureZipBytes("acme.host.old", "1.0.0", hostVersion: "[0.9.0,1.0.0)"));
        File.WriteAllBytes(disabledOkZip, CreateFixtureZipBytes("acme.host.disabledok", "1.0.0"));
        File.WriteAllBytes(newLocalZip, CreateFixtureZipBytes("acme.host.newlocal", "1.0.0"));
        File.WriteAllBytes(secondUnrelatedZip, CreateFixtureZipBytes("acme.host.unrelated2", "1.0.0"));
        File.WriteAllBytes(
            needsOldZip,
            CreateFixtureZipBytes(
                "acme.host.needsold",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.host.old", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportZipAsync(oldModZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That((await manager1.ImportZipAsync(disabledOkZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That((await manager1.SetEnabledAsync("acme.host.disabledok", isEnabled: false)).Status, Is.EqualTo(ModOperationStatus.Applied));
        }

        var indexBytes = CreateDirectoryIndexBytes(
            "test-store",
            ("acme.host.store", "1.0.0", "packages/acme.host.store-1.0.0.zip", storeZipBytes, false));
        var storeSource = CreateEmbeddedSource(
            "test-store",
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["index.json"] = indexBytes,
                ["packages/acme.host.store-1.0.0.zip"] = storeZipBytes
            });

        var upgradedHost = new ModHostEnvironment("win-x64", "1.0.0", "1.0.0", "net11.0");
        await using var manager2 = harness.CreateManager([storeSource], hostEnvironment: upgradedHost);
        await manager2.InitializeAsync(CancellationToken.None);

        Assert.That(manager2.InstalledMods.Single(static m => m.Id == "acme.host.old").State, Is.EqualTo(ModState.Failed));

        var localResult = await manager2.ImportZipAsync(newLocalZip);
        var enableResult = await manager2.SetEnabledAsync("acme.host.disabledok", isEnabled: true);
        var storePlanResult = await manager2.PlanInstallAsync("acme.host.store", preferredSourceId: "test-store");
        var storeInstallResult = await manager2.InstallAsync("acme.host.store", preferredSourceId: "test-store");
        var dependentImportResult = await manager2.ImportZipAsync(needsOldZip);
        var afterBlockedUnrelatedResult = await manager2.ImportZipAsync(secondUnrelatedZip);
        var oldSummary = manager2.InstalledMods.Single(static m => m.Id == "acme.host.old");
        var needsOldSummary = manager2.InstalledMods.Single(static m => m.Id == "acme.host.needsold");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(localResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(localResult.Diagnostics, Is.Empty);
            Assert.That(manager2.InstalledMods.Single(static m => m.Id == "acme.host.newlocal").State, Is.EqualTo(ModState.Active));
            Assert.That(enableResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(enableResult.Diagnostics, Is.Empty);
            Assert.That(manager2.InstalledMods.Single(static m => m.Id == "acme.host.disabledok").State, Is.EqualTo(ModState.Active));
            Assert.That(storePlanResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(storeInstallResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(storeInstallResult.Diagnostics, Is.Empty);
            Assert.That(manager2.InstalledMods.Single(static m => m.Id == "acme.host.store").State, Is.EqualTo(ModState.Active));
            Assert.That(dependentImportResult.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(
                dependentImportResult.Diagnostics.Any(static d =>
                    d.ModId == "acme.host.needsold" &&
                    d.Code == "DependencyFailed" &&
                    d.Arguments.SequenceEqual(["acme.host.old"])),
                Is.True);
            Assert.That(needsOldSummary.State, Is.EqualTo(ModState.Blocked));
            Assert.That(afterBlockedUnrelatedResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(afterBlockedUnrelatedResult.Diagnostics, Is.Empty);
            Assert.That(oldSummary.State, Is.EqualTo(ModState.Failed));
            Assert.That(oldSummary.Diagnostics.Any(static d => d.Code == "IncompatibleHost"), Is.True);
        }
    }

    // Regression: when a disabled baseline dependency B1 is replaced in the same batch by an active
    // incompatible version B2, both the operation result and InstalledMods list diagnostics must
    // agree on MissingDependency (never falsely suggesting DependencyDisabled).
    [Test]
    public async Task LocalBatchImport_WhenDisabledBaselineReplacedByIncompatibleVersion_ReportsMissingDependencyConsistently()
    {
        await using var harness = new Harness();
        var depV1Zip = Path.Combine(harness.Root, "ver-b1.zip");
        var depV2Zip = Path.Combine(harness.Root, "ver-b2.zip");
        var consumerZip = Path.Combine(harness.Root, "ver-a1.zip");

        File.WriteAllBytes(depV1Zip, CreateFixtureZipBytes("acme.ver.b", "1.0.0"));
        File.WriteAllBytes(depV2Zip, CreateFixtureZipBytes("acme.ver.b", "2.0.0"));
        File.WriteAllBytes(
            consumerZip,
            CreateFixtureZipBytes(
                "acme.ver.a",
                "1.0.0",
                dependencies: [new ModDependency { Id = "acme.ver.b", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        Assert.That((await manager.ImportZipAsync(depV1Zip)).Status, Is.EqualTo(ModOperationStatus.Applied));
        Assert.That((await manager.SetEnabledAsync("acme.ver.b", isEnabled: false)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var batchResult = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(consumerZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(depV2Zip, ModLocalImportKind.Zip)
        ]);

        var depSummary = manager.InstalledMods.Single(static m => m.Id == "acme.ver.b");
        var consumerSummary = manager.InstalledMods.Single(static m => m.Id == "acme.ver.a");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batchResult.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(depSummary.Version, Is.EqualTo("2.0.0"));
            Assert.That(depSummary.State, Is.EqualTo(ModState.Active));
            Assert.That(consumerSummary.State, Is.EqualTo(ModState.Blocked));
            Assert.That(
                batchResult.Diagnostics.Any(static d =>
                    d.ModId == "acme.ver.a" &&
                    d.Code == "MissingDependency" &&
                    d.Arguments.SequenceEqual(["acme.ver.b", "[1.0.0,2.0.0)"])),
                Is.True);
            Assert.That(
                consumerSummary.Diagnostics.Any(static d =>
                    d.ModId == "acme.ver.a" &&
                    d.Code == "MissingDependency" &&
                    d.Arguments.SequenceEqual(["acme.ver.b", "[1.0.0,2.0.0)"])),
                Is.True);
            Assert.That(batchResult.Diagnostics.Any(static d => d.Code == "DependencyDisabled"), Is.False);
            Assert.That(consumerSummary.Diagnostics.Any(static d => d.Code == "DependencyDisabled"), Is.False);
        }
    }

    [TestCase("builtin", true)]
    [TestCase("official", true)]
    [TestCase("local-zip", true)]
    [TestCase("local-dir", true)]
    [TestCase("everywhere", true)]
    [TestCase("everywhere.official", true)]
    [TestCase("everywhere-canary", true)]
    [TestCase("everywhere_dev", true)]
    [TestCase("sylinko", true)]
    [TestCase("sylinko.mods", true)]
    [TestCase("sylinko-cn", true)]
    [TestCase("SYLINKO_TEAM", true)]
    [TestCase("community.sylinko", true)]
    [TestCase("my-sylinko-tools", true)]
    [TestCase("mysylinko", true)]
    [TestCase("acme", false)]
    [TestCase("my-everywhere-mods", false)]
    [TestCase("http-12345678", false)]
    public void IsReservedSourceId_SystemAndBrandReservedPrefixes_ReturnsExpectedResult(string candidate, bool expected)
    {
        Assert.That(ModManager.IsReservedSourceId(candidate), Is.EqualTo(expected));
    }

    [Test]
    public async Task InitializeAsync_WhenEnabledModInstallationMissing_MarksFailedAndPreservesDiagnostic()
    {
        await using var harness = new Harness();
        var missingModZip = Path.Combine(harness.Root, "acme.missing.zip");
        var siblingModZip = Path.Combine(harness.Root, "acme.sibling.zip");
        File.WriteAllBytes(missingModZip, CreateFixtureZipBytes("acme.missing", "1.0.0"));
        File.WriteAllBytes(siblingModZip, CreateFixtureZipBytes("acme.sibling", "1.0.0"));

        await using (var manager1 = harness.CreateManager())
        {
            await manager1.InitializeAsync(CancellationToken.None);
            Assert.That((await manager1.ImportZipAsync(missingModZip)).Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(
                manager1.InstalledMods.Single(static m => m.Id == "acme.missing").State,
                Is.EqualTo(ModState.Active));
        }

        foreach (var dir in Directory.GetDirectories(Path.Combine(harness.Root, "cache", "packages")))
        {
            Directory.Delete(dir, recursive: true);
        }

        await using var manager2 = harness.CreateManager();
        await manager2.InitializeAsync(CancellationToken.None);
        // Trigger a subsequent apply pass to verify RecordApplyResult does not wipe InstallationMissing.
        Assert.That((await manager2.ImportZipAsync(siblingModZip)).Status, Is.EqualTo(ModOperationStatus.Applied));

        var summary = manager2.InstalledMods.Single(static m => m.Id == "acme.missing");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.IsEnabled, Is.True);
            Assert.That(summary.State, Is.EqualTo(ModState.Failed));
            Assert.That(summary.Diagnostics.Any(static d => d.Code == "InstallationMissing"), Is.True);
        }
    }

    [Test]
    public async Task OfficialRevocations_OnRefreshAndStartup_AutoDisablesModAndBlocksEnableInstallAndRollback()
    {
        await using var harness = new Harness();
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var bad100Bytes = CreateFixtureZipBytes("community.bad", "1.0.0");
        var bad101Bytes = CreateFixtureZipBytes("community.bad", "1.0.1");
        var bad100Path = Path.Combine(harness.Root, "community.bad-1.0.0.zip");
        await File.WriteAllBytesAsync(bad100Path, bad100Bytes);

        var indexBytes = CreateSignedFormat2IndexBytes(
            ModManager.OfficialSourceId,
            [
                (
                    "community.bad",
                    [
                        ("1.0.1", "https://official.example/pkgs/community.bad-1.0.1.zip", bad101Bytes, null),
                        ("1.0.0", "https://official.example/pkgs/community.bad-1.0.0.zip", bad100Bytes, null)
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.1" },
                    null,
                    null,
                    null)
            ],
            revocations: new ModIndexRevocationsReference { Url = "revocations.json", MinGeneratedAt = 100 },
            generatedAt: 100,
            privateKey,
            publicKey);

        var revocationsEmpty = CreateSignedRevocationsBytes(ModManager.OfficialSourceId, generatedAt: 100, [], privateKey);
        var revocationsBlock100 = CreateSignedRevocationsBytes(
            ModManager.OfficialSourceId,
            generatedAt: 200,
            [
                new ModRevocationEntry
                {
                    Id = "REV-2026-BAD",
                    ModId = "community.bad",
                    Versions = ["1.0.0"],
                    Severity = "critical",
                    Action = "disable",
                    RevokedAt = 200,
                    Reason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Revoked malicious build" },
                    AdvisoryUrl = "https://github.com/Sylinko/everywhere-mod-registry/security/advisories/GHSA-9999"
                }
            ],
            privateKey);

        var isRevokedActive = false;
        var handler = new FakeHttpHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://official.example/index/index.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) });
            }

            if (url == "https://official.example/index/revocations.json")
            {
                var payload = isRevokedActive ? revocationsBlock100 : revocationsEmpty;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
            }

            if (url == "https://official.example/pkgs/community.bad-1.0.0.zip")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bad100Bytes) });
            }

            if (url == "https://official.example/pkgs/community.bad-1.0.1.zip")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bad101Bytes) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using (var httpClient = new HttpClient(handler))
        await using (var manager = harness.CreateManager(
                         officialUrl: "https://official.example/index/index.json",
                         officialPublicKey: publicKey,
                         httpClient: httpClient))
        {
            await manager.InitializeAsync(CancellationToken.None);
            var install100 = await manager.InstallAsync(
                "community.bad",
                versionRange: "[1.0.0,1.0.1)",
                preferredSourceId: ModManager.OfficialSourceId);
            Assert.That(install100.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(manager.InstalledMods.Single(m => m.Id == "community.bad").State, Is.EqualTo(ModState.Active));

            // Publish revocation for 1.0.0 and refresh official catalog.
            isRevokedActive = true;
            await manager.FetchCatalogsAsync(shouldForceRefresh: true);

            var revokedSummary = manager.InstalledMods.Single(m => m.Id == "community.bad");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(revokedSummary.IsEnabled, Is.False);
                Assert.That(revokedSummary.State, Is.EqualTo(ModState.Inactive));
                Assert.That(revokedSummary.ActiveRevocation?.Id, Is.EqualTo("REV-2026-BAD"));
                Assert.That(revokedSummary.Diagnostics.Any(d => d.Code == "ModRevoked"), Is.True);
                Assert.That(manager.RevokedModIds, Does.Contain("community.bad"));
            }

            var reenableResult = await manager.SetEnabledAsync("community.bad", isEnabled: true);
            Assert.That(reenableResult.Status, Is.EqualTo(ModOperationStatus.Failed));

            var importRevokedResult = await manager.ImportZipAsync(bad100Path);
            Assert.That(importRevokedResult.Status, Is.EqualTo(ModOperationStatus.Failed));

            // Upgrade to clean 1.0.1 succeeds, while rolling back to revoked 1.0.0 is blocked.
            var upgradeResult = await manager.InstallAsync(
                "community.bad",
                versionRange: "[1.0.1]",
                preferredSourceId: ModManager.OfficialSourceId);
            Assert.That(upgradeResult.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(manager.InstalledMods.Single(m => m.Id == "community.bad").Version, Is.EqualTo("1.0.1"));

            var rollbackResult = await manager.RollbackAsync("community.bad");
            Assert.That(rollbackResult.Status, Is.EqualTo(ModOperationStatus.Failed));
        }

        // Restart offline and verify persisted OfficialRevocations continues blocking revoked 1.0.0 locally.
        var offlineHandler = new FakeHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using (var offlineClient = new HttpClient(offlineHandler))
        await using (var offlineManager = harness.CreateManager(
                         officialUrl: "https://official.example/index/index.json",
                         officialPublicKey: publicKey,
                         httpClient: offlineClient))
        {
            await offlineManager.InitializeAsync(CancellationToken.None);
            Assert.That(offlineManager.OfficialRevocations?.Revocations.Any(r => r.Id == "REV-2026-BAD"), Is.True);

            var offlineImportRevoked = await offlineManager.ImportZipAsync(bad100Path);
            Assert.That(offlineImportRevoked.Status, Is.EqualTo(ModOperationStatus.Failed));
        }
    }

    [Test]
    public async Task InstallAsync_WhenDependencyTargetsColdShardedVersion_HydratesShardLazily()
    {
        await using var harness = new Harness();
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var lib100Bytes = CreateFixtureZipBytes("acme.lib", "1.0.0");
        var lib200Bytes = CreateFixtureZipBytes("acme.lib", "2.0.0");
        var app100Bytes = CreateFixtureZipBytes(
            "acme.app",
            "1.0.0",
            dependencies: [new ModDependency { Id = "acme.lib", Version = "[1.0.0,2.0.0)", Assemblies = [] }]);

        var shardBytes = CreateSignedCatalogShardBytes(
            "acme.lib",
            [
                ("2.0.0", "https://official.example/pkgs/acme.lib-2.0.0.zip", lib200Bytes, null),
                ("1.0.0", "https://official.example/pkgs/acme.lib-1.0.0.zip", lib100Bytes, null)
            ],
            privateKey);
        var shardSha = Convert.ToHexStringLower(SHA256.HashData(shardBytes));
        var shardRelativeUrl = $"../acme.lib/versions.{shardSha[..8]}.json";

        var indexBytes = CreateSignedFormat2IndexBytes(
            ModManager.OfficialSourceId,
            [
                (
                    "acme.lib",
                    [("2.0.0", "https://official.example/pkgs/acme.lib-2.0.0.zip", lib200Bytes, null)],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "2.0.0" },
                    shardRelativeUrl,
                    shardSha,
                    2),
                (
                    "acme.app",
                    [
                        (
                            "1.0.0",
                            "https://official.example/pkgs/acme.app-1.0.0.zip",
                            app100Bytes,
                            [new ModDependency { Id = "acme.lib", Version = "[1.0.0,2.0.0)", Assemblies = [] }])
                    ],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    null,
                    null,
                    1)
            ],
            revocations: null,
            generatedAt: 300,
            privateKey,
            publicKey);

        var handler = new FakeHttpHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://official.example/releases/download/index/index.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) });
            }

            if (url == $"https://official.example/releases/download/acme.lib/versions.{shardSha[..8]}.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(shardBytes) });
            }

            if (url == "https://official.example/pkgs/acme.lib-1.0.0.zip")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(lib100Bytes) });
            }

            if (url == "https://official.example/pkgs/acme.app-1.0.0.zip")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(app100Bytes) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var httpClient = new HttpClient(handler);
        await using var manager = harness.CreateManager(
            officialUrl: "https://official.example/releases/download/index/index.json",
            officialPublicKey: publicKey,
            httpClient: httpClient);
        await manager.InitializeAsync(CancellationToken.None);

        var catalogs = await manager.FetchCatalogsAsync();
        Assert.That(catalogs.Single().Index?.Mods.Single(m => m.Id == "acme.lib").Versions.Select(v => v.Version), Is.EqualTo(new[] { "2.0.0" }));
        Assert.That(handler.RequestedUrls.Any(u => u.Contains("versions.", StringComparison.Ordinal)), Is.False);

        // Installing acme.app requires acme.lib [1.0.0,2.0.0) which triggers lazy hydration of acme.lib's cold shard.
        var installApp = await manager.InstallAsync("acme.app", preferredSourceId: ModManager.OfficialSourceId);
        Assert.That(installApp.Status, Is.EqualTo(ModOperationStatus.Applied));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.RequestedUrls.Any(u => u.Contains($"versions.{shardSha[..8]}.json", StringComparison.Ordinal)), Is.True);
            Assert.That(manager.InstalledMods.Single(m => m.Id == "acme.lib").Version, Is.EqualTo("1.0.0"));
            Assert.That(manager.InstalledMods.Single(m => m.Id == "acme.lib").State, Is.EqualTo(ModState.Active));
            Assert.That(manager.InstalledMods.Single(m => m.Id == "acme.app").State, Is.EqualTo(ModState.Active));
        }
    }

    [Test]
    public async Task ProbeRemoteSourceAsync_ValidatesRemoteIndexAndDocumentReaderWithoutPersistingSource()
    {
        await using var harness = new Harness();
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var modZipBytes = CreateFixtureZipBytes("acme.probe", "1.0.0");
        var licenseBytes = Encoding.UTF8.GetBytes("Custom Test License v1");
        var indexBytes = CreateSignedFormat2IndexBytes(
            "custom-probe-feed",
            [
                (
                    "acme.probe",
                    [("1.0.0", "https://probe.example/pkgs/acme.probe-1.0.0.zip", modZipBytes, null)],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    null,
                    null,
                    1)
            ],
            revocations: null,
            generatedAt: 400,
            privateKey,
            publicKey);

        var handler = new FakeHttpHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://probe.example/releases/download/index/index.json")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) });
            }

            if (url == "https://probe.example/releases/download/index/LICENSE.txt")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(licenseBytes) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var httpClient = new HttpClient(handler);
        await using var manager = harness.CreateManager(httpClient: httpClient);
        await manager.InitializeAsync(CancellationToken.None);

        var initialSourceCount = manager.Sources.Count;
        var probe = await manager.ProbeRemoteSourceAsync("https://probe.example/releases/download/index/index.json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.IsSuccess, Is.True);
            Assert.That(probe.IsSigned, Is.True);
            Assert.That(probe.Index?.Mods.Select(static m => m.Id), Is.EqualTo(new[] { "acme.probe" }));
            Assert.That(probe.DocumentReader, Is.Not.Null);
            Assert.That(manager.Sources, Has.Count.EqualTo(initialSourceCount));
        }

        if (probe.DocumentReader is not { } reader)
        {
            Assert.Fail("Expected a transient DocumentReader.");
            return;
        }

        var licenseText = await reader("LICENSE.txt", CancellationToken.None);
        Assert.That(licenseText, Is.EqualTo("Custom Test License v1"));
    }

    private static byte[] CreateSignedFormat2IndexBytes(
        string sourceId,
        (
            string Id,
            (string Version, string ArtifactUrl, byte[] ZipBytes, ModDependency[]? Dependencies)[] Versions,
            Dictionary<string, string> Channels,
            string? VersionsUrl,
            string? VersionsSha256,
            int? TotalVersionCount
        )[] entries,
        ModIndexRevocationsReference? revocations,
        long generatedAt,
        string privateKey,
        string publicKey)
    {
        var modEntries = entries.Select(entry => new ModIndexEntry
        {
            Id = entry.Id,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = entry.Id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Signed fixture" },
            Channels = entry.Channels,
            VersionsUrl = entry.VersionsUrl,
            VersionsSha256 = entry.VersionsSha256,
            TotalVersionCount = entry.TotalVersionCount ?? entry.Versions.Length,
            Versions = entry.Versions.Select(ver => CreateSignedIndexVersion(entry.Id, ver.Version, ver.ArtifactUrl, ver.ZipBytes, ver.Dependencies, privateKey)).ToArray()
        }).ToArray();

        var unsigned = new ModIndex
        {
            Format = 2,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = sourceId },
            GeneratedAt = generatedAt,
            PublicKey = publicKey,
            Revocations = revocations,
            Mods = modEntries
        };

        var signed = unsigned with { Signature = ModSignature.SignIndex(unsigned, privateKey) };
        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, signed);
        return ms.ToArray();
    }

    private static byte[] CreateSignedCatalogShardBytes(
        string modId,
        (string Version, string ArtifactUrl, byte[] ZipBytes, ModDependency[]? Dependencies)[] versions,
        string privateKey)
    {
        return ModVersionCatalogFile.SerializeToUtf8Bytes(
            new ModVersionCatalog
            {
                Format = 2,
                ModId = modId,
                Versions = versions.Select(ver => CreateSignedIndexVersion(modId, ver.Version, ver.ArtifactUrl, ver.ZipBytes, ver.Dependencies, privateKey)).ToArray()
            });
    }

    private static ModIndexVersion CreateSignedIndexVersion(
        string modId,
        string version,
        string artifactUrl,
        byte[] zipBytes,
        ModDependency[]? dependencies,
        string privateKey)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        return new ModIndexVersion
        {
            Version = version,
            PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Entry = new UniversalModEntry
            {
                Assembly = Path.GetFileName(typeof(ModManagerTests).Assembly.Location),
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [Path.GetFileName(typeof(ModManagerTests).Assembly.Location)],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)",
                Dependencies = dependencies ?? []
            },
            Artifact = new ModArtifact
            {
                Url = artifactUrl,
                Size = zipBytes.LongLength,
                Sha256 = sha,
                Signature = ModSignature.SignArtifact(modId, version, sha, zipBytes.LongLength, privateKey)
            }
        };
    }

    private static byte[] CreateSignedRevocationsBytes(
        string sourceId,
        long generatedAt,
        ModRevocationEntry[] entries,
        string privateKey)
    {
        var signed = ModRevocationListFile.Sign(
            new ModRevocationList
            {
                Id = sourceId,
                GeneratedAt = generatedAt,
                Revocations = entries
            },
            privateKey);
        var tempPath = Path.Combine(Path.GetTempPath(), $"mod-mgr-rev-{Guid.NewGuid():N}.json");
        try
        {
            ModRevocationListFile.Write(tempPath, signed);
            return File.ReadAllBytes(tempPath);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        internal ConcurrentQueue<string> RequestedUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Enqueue(request.RequestUri?.AbsoluteUri ?? string.Empty);
            return responder(request, cancellationToken);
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
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Test fixture" },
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
                            Assembly = Path.GetFileName(typeof(ModManagerTests).Assembly.Location),
                            Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                            Assemblies = [Path.GetFileName(typeof(ModManagerTests).Assembly.Location)],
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

    private static byte[] CreateCustomIndexBytes(string sourceId, ModIndexEntry[] entries)
    {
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

    private static ModIndexEntry CreateIndexEntry(
        string id,
        string version,
        string artifactUrl,
        byte[] zipBytes,
        bool isDefaultEnabled = false,
        ModIndexVersion[]? versions = null
    ) =>
        new()
        {
            Id = id,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Test fixture" },
            IsDefaultEnabled = isDefaultEnabled,
            Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = version },
            Versions = versions ?? [CreateIndexVersion(version, artifactUrl, zipBytes)]
        };

    private static ModIndexVersion CreateIndexVersion(string version, string artifactUrl, byte[] zipBytes) =>
        new()
        {
            Version = version,
            PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Entry = new UniversalModEntry
            {
                Assembly = Path.GetFileName(typeof(ModManagerTests).Assembly.Location),
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [Path.GetFileName(typeof(ModManagerTests).Assembly.Location)],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)"
            },
            Artifact = new ModArtifact
            {
                Url = artifactUrl,
                Size = zipBytes.Length,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes))
            }
        };

    private static byte[] CreateFixtureZipBytes(
        string id,
        string version,
        ModDependency[]? dependencies = null,
        string readmeContent = "# Readme",
        string modApiVersion = "[1.0.0,2.0.0)",
        ModLicense? license = null,
        string? hostVersion = null,
        string? platform = null
    )
    {
        var staging = Path.Combine(Path.GetTempPath(), "Everywhere.ModManager.Pkg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            WriteFixtureDirectory(
                staging,
                id,
                version,
                dependencies,
                readmeContent,
                modApiVersion: modApiVersion,
                license: license,
                hostVersion: hostVersion,
                platform: platform);
            using var memory = new MemoryStream();
            ZipFile.CreateFromDirectory(staging, memory);
            return memory.ToArray();
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static void WriteFixtureDirectory(
        string directory,
        string id,
        string version,
        ModDependency[]? dependencies = null,
        string readmeContent = "# Readme",
        string entryType = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
        string modApiVersion = "[1.0.0,2.0.0)",
        ModLicense? license = null,
        string? hostVersion = null,
        string? platform = null
    )
    {
        Directory.CreateDirectory(directory);
        var assemblyLocation = typeof(ModManagerTests).Assembly.Location;
        var assemblyFileName = Path.GetFileName(assemblyLocation);
        File.Copy(assemblyLocation, Path.Combine(directory, assemblyFileName), overwrite: true);
        File.WriteAllText(Path.Combine(directory, "README.md"), readmeContent);

        ModEntry entry = string.IsNullOrEmpty(platform)
            ? new UniversalModEntry
            {
                Assembly = assemblyFileName,
                Type = entryType,
                Assemblies = [assemblyFileName],
                Framework = "net11.0",
                ModApiVersion = modApiVersion,
                HostVersion = hostVersion,
                Dependencies = dependencies ?? []
            }
            : new PlatformModEntry
            {
                Variants =
                [
                    new ModPlatformVariant
                    {
                        Platform = platform,
                        Assembly = assemblyFileName,
                        Type = entryType,
                        Assemblies = [assemblyFileName],
                        Framework = "net11.0",
                        ModApiVersion = modApiVersion,
                        HostVersion = hostVersion,
                        Dependencies = dependencies ?? []
                    }
                ]
            };

        var manifest = new ModManifest
        {
            Id = id,
            Version = version,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Lifecycle test mod" },
            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "README.md" },
            License = license,
            Entry = entry
        };
        ModManifestFile.Write(directory, manifest);
    }

    private static IDisposable BlockStateReplacement(string statePath) => new StateSaveBlocker(statePath);

    private sealed class StateSaveBlocker : IDisposable
    {
        private readonly FileStream? _windowsLock;
        private readonly string? _unixDirectory;
        private readonly UnixFileMode _previousMode;

        public StateSaveBlocker(string statePath)
        {
            if (OperatingSystem.IsWindows())
            {
                _windowsLock = new FileStream(statePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            else
            {
                _unixDirectory = Path.GetDirectoryName(statePath)!;
                _previousMode = File.GetUnixFileMode(_unixDirectory);
                File.SetUnixFileMode(_unixDirectory, _previousMode & ~UnixFileMode.UserWrite);
            }
        }

        public void Dispose()
        {
            _windowsLock?.Dispose();
            if (_unixDirectory is not null && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_unixDirectory, _previousMode);
            }
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Everywhere.ModManager.Tests", Guid.NewGuid().ToString("N"));

        public IList<string> Trace { get; } = new List<string>();

        public ModManagerOptions Options { get; }

        private readonly HostServiceContainer _services;
        private readonly HostAssemblyCatalog _catalog;
        private readonly ModHostEnvironment _host = new("win-x64", "0.9.0", "1.0.0", "net11.0");

        public Harness()
        {
            Directory.CreateDirectory(Root);
            _services = new HostServiceContainer(new ServiceCollection().AddSingleton(Trace));

            var selfLocation = typeof(ModManagerTests).Assembly.Location;
            var hostPaths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                .Append(typeof(Porta.Pty.IPtyConnection).Assembly.Location)
                .Where(path => !string.Equals(path, selfLocation, StringComparison.OrdinalIgnoreCase) && IsManagedAssembly(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            _catalog = new HostAssemblyCatalog(hostPaths);
            Options = CreateOptions();
        }

        public ModManagerOptions CreateOptions(
            string officialUrl = "",
            string officialPublicKey = "",
            ModHostEnvironment? hostEnvironment = null
        ) =>
            new()
            {
                StateFilePath = Path.Combine(Root, "state", ModStateStore.DefaultFileName),
                PackageStoreDirectory = Path.Combine(Root, "cache", "packages"),
                DataDirectory = Path.Combine(Root, "data"),
                StagingDirectory = Path.Combine(Root, "cache", "staging"),
                HttpCacheDirectory = Path.Combine(Root, "cache", "http"),
                HostEnvironment = hostEnvironment ?? _host,
                HostAssemblyCatalog = _catalog,
                OfficialSourceUrl = officialUrl,
                OfficialSourceMirrors = string.Empty,
                OfficialSourcePublicKey = officialPublicKey,
                EngineOptions = new ModEngineOptions
                {
                    CollectionAttempts = 20,
                    CollectionDelay = TimeSpan.FromMilliseconds(25)
                }
            };

        public ModManager CreateManager(
            IEnumerable<IModRepositorySource>? builtInSources = null,
            string officialUrl = "",
            string officialPublicKey = "",
            ModHostEnvironment? hostEnvironment = null,
            HttpClient? httpClient = null
        ) =>
            new(_services, CreateOptions(officialUrl, officialPublicKey, hostEnvironment), builtInSources, httpClient);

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
