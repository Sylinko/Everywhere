using System.IO.Compression;
using System.Text;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Exercises atomic state persistence, N=1 rollback, RestartRequired cold-start reconciliation,
/// dev directory fingerprint synchronization, and one-time default enable / license acceptance.
/// </summary>
public sealed class ModStateStoreTests
{
    private string _root = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "Everywhere.Modding.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>
    /// Updates preserve exactly one N=1 rollback slot while deleting obsolete versions cleanly.
    /// </summary>
    [Test]
    public async Task RecordInstallUpdateAndRollback_PreservesSingleRollbackSlotAndCleansOlderCopies()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var v1 = await ImportZipAsync(packageStore, "acme.demo", "1.0.0", "payload-v1");
        store.RecordInstallOrUpdate("acme.demo", v1, "official", ModInstallIntent.Explicit);

        var v2 = await ImportZipAsync(packageStore, "acme.demo", "1.1.0", "payload-v2");
        store.RecordInstallOrUpdate("acme.demo", v2, "official", ModInstallIntent.Explicit);

        var v3 = await ImportZipAsync(packageStore, "acme.demo", "1.2.0", "payload-v3");
        store.RecordInstallOrUpdate("acme.demo", v3, "official", ModInstallIntent.Explicit);

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(v1.Directory), Is.False, "N > 1 prior installation should be deleted.");
            Assert.That(Directory.Exists(v2.Directory), Is.True, "N = 1 previous installation must remain for rollback.");
            Assert.That(Directory.Exists(v3.Directory), Is.True);
        });

        // Reload from disk and perform N=1 rollback to v2.
        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        Assert.That(reloaded.TryRollback("acme.demo"), Is.True);
        Assert.That(reloaded.TryOpenActiveInstallation("acme.demo", out var active), Is.True);
        Assert.That(active?.Manifest.Version, Is.EqualTo("1.1.0"));
        Assert.That(Directory.Exists(v3.Directory), Is.False);
        Assert.That(reloaded.State.Mods["acme.demo"].PreviousInstallation, Is.Null);
    }

    /// <summary>
    /// Pending updates and uninstalls queued during RestartRequired complete cleanly at next startup.
    /// </summary>
    [Test]
    public async Task ReconcileStartupAsync_PendingUpdateAndUninstallFromRestartRequired_CompletesOnColdStart()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var a1 = await ImportZipAsync(packageStore, "acme.a", "1.0.0", "a1");
        var b1 = await ImportZipAsync(packageStore, "acme.b", "1.0.0", "b1");
        store.RecordInstallOrUpdate("acme.a", a1, "official", ModInstallIntent.Explicit);
        store.RecordInstallOrUpdate("acme.b", b1, "official", ModInstallIntent.Explicit);

        var bDataDir = packageStore.GetDataDirectory(b1);
        await File.WriteAllTextAsync(Path.Combine(bDataDir, "prefs.json"), "{}");

        // Hot retirement returned RestartRequired -> queue update for acme.a and uninstall (+data) for acme.b.
        var a2 = await ImportZipAsync(packageStore, "acme.a", "2.0.0", "a2");
        store.RecordInstallOrUpdate("acme.a", a2, "official", ModInstallIntent.Explicit, isRestartRequired: true);
        store.RecordUninstall("acme.b", isRestartRequired: true, shouldDeleteData: true);

        Assert.That(store.TryOpenActiveInstallation("acme.a", out var stillOldA), Is.True);
        Assert.That(stillOldA?.Manifest.Version, Is.EqualTo("1.0.0"));
        Assert.That(store.State.Mods.ContainsKey("acme.b"), Is.True);

        // Cold startup reconciles pending operations before activating mods.
        var nextRun = new ModStateStore(statePath, packageStore);
        nextRun.Load();
        var diagnostics = await nextRun.ReconcileStartupAsync();
        Assert.That(diagnostics, Is.Empty);

        Assert.That(nextRun.TryOpenActiveInstallation("acme.a", out var updatedA), Is.True);
        Assert.That(updatedA?.Manifest.Version, Is.EqualTo("2.0.0"));
        Assert.That(nextRun.State.Mods["acme.a"].PreviousInstallation?.Version, Is.EqualTo("1.0.0"));
        Assert.That(Directory.Exists(a1.Directory), Is.True);

        Assert.That(nextRun.State.Mods.ContainsKey("acme.b"), Is.False);
        Assert.That(Directory.Exists(b1.Directory), Is.False);
        Assert.That(Directory.Exists(bDataDir), Is.False);
    }

    /// <summary>
    /// Persistent data directories that cannot be deleted immediately remain queued in RetiredDataModIds,
    /// sweep on cold startup, and are cleared if the same mod is reinstalled first.
    /// </summary>
    [Test]
    public async Task RecordUninstall_LockedOrPendingDataDirectory_SweepsAtStartupUnlessReinstalled()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var a1 = await ImportZipAsync(packageStore, "acme.data", "1.0.0", "a1");
        store.RecordInstallOrUpdate("acme.data", a1, "official", ModInstallIntent.Explicit);
        var dataDir = packageStore.GetDataDirectory(a1);
        var lockedPath = Path.Combine(dataDir, "prefs.lock");
        await File.WriteAllTextAsync(lockedPath, "in-use");

        if (OperatingSystem.IsWindows())
        {
            await using var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            store.RecordUninstall("acme.data", isRestartRequired: false, shouldDeleteData: true);
            Assert.That(store.State.RetiredDataModIds, Does.Contain("acme.data"));
            Assert.That(Directory.Exists(dataDir), Is.True);
        }
        else
        {
            store.State.RetiredDataModIds.Add("acme.data");
            store.Save();
        }

        // Startup sweep clears the retired data directory once file handles are closed.
        var nextRun = new ModStateStore(statePath, packageStore);
        nextRun.Load();
        await nextRun.ReconcileStartupAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nextRun.State.RetiredDataModIds, Is.Empty);
            Assert.That(Directory.Exists(dataDir), Is.False);
        }

        // Reinstalling the mod cancels any pending data retirement before sweeping.
        nextRun.State.RetiredDataModIds.Add("acme.reinstall");
        var b1 = await ImportZipAsync(packageStore, "acme.reinstall", "1.0.0", "b1");
        var reinstallDataDir = packageStore.GetDataDirectory(b1);
        await File.WriteAllTextAsync(Path.Combine(reinstallDataDir, "keep.json"), "{}");
        nextRun.RecordInstallOrUpdate("acme.reinstall", b1, "official", ModInstallIntent.Explicit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nextRun.State.RetiredDataModIds, Is.Empty);
            Assert.That(File.Exists(Path.Combine(reinstallDataDir, "keep.json")), Is.True);
        }
    }

    /// <summary>
    /// Unpacked development folders skip re-import when fingerprints match and re-import automatically when modified.
    /// </summary>
    [Test]
    public async Task ReconcileStartupAsync_UnpackedDevDirectory_ReimportsOnlyWhenFingerprintChanges()
    {
        var devDir = Path.Combine(_root, "dev-mod");
        Directory.CreateDirectory(devDir);
        await File.WriteAllTextAsync(Path.Combine(devDir, "Entry.dll"), "build-1");
        await File.WriteAllTextAsync(
            Path.Combine(devDir, ModManifestFile.FileName),
            """
            {
              "schemaVersion": 1,
              "id": "acme.dev",
              "version": "1.0.0",
              "entry": {
                "$type": "universal",
                "assembly": "Entry.dll",
                "type": "Dev.Entry",
                "framework": "net11.0",
                "modApiVersion": "[1.0,2.0)",
                "assemblies": ["Entry.dll"]
              }
            }
            """);

        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var initialInstall = await packageStore.ImportDirectoryAsync(devDir);
        var fp1 = await ModPackageStore.ComputeDirectoryFingerprintAsync(devDir);
        store.RecordInstallOrUpdate(
            "acme.dev",
            initialInstall,
            ModStateRecord.LocalDirectorySourceId,
            ModInstallIntent.Explicit,
            localDirectoryPath: devDir,
            localDirectoryFingerprint: fp1);

        var unchangedDiagnostics = await store.ReconcileStartupAsync();
        Assert.That(unchangedDiagnostics, Is.Empty);
        Assert.That(store.State.Mods["acme.dev"].ActiveInstallation?.InstallationId, Is.EqualTo(initialInstall.InstallationId));

        await File.WriteAllTextAsync(Path.Combine(devDir, "Entry.dll"), "build-2");
        var updatedDiagnostics = await store.ReconcileStartupAsync();
        Assert.That(updatedDiagnostics, Is.Empty);
        if (!store.TryOpenActiveInstallation("acme.dev", out var updatedInstall))
        {
            throw new AssertionException("Expected updated dev installation to reopen.");
        }

        Assert.That(updatedInstall.InstallationId, Is.Not.EqualTo(initialInstall.InstallationId));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(updatedInstall.Directory, "Entry.dll")), Is.EqualTo("build-2"));
        Assert.That(Directory.Exists(initialInstall.Directory), Is.False);
    }

    /// <summary>
    /// Verifies one-time IsDefaultEnabled claiming and EULA acceptance invalidation when SPDX or text hash changes.
    /// </summary>
    [Test]
    public void ClaimDefaultEnabledMods_AndLicenseAcceptance_EnablesOnceAndTracksLicenseChanges()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var index = new ModIndex
        {
            Id = "native",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Native" },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "mod.default",
                    IsDefaultEnabled = true,
                    Versions = [DummyVersion("1.0.0")]
                },
                new ModIndexEntry
                {
                    Id = "mod.optin",
                    IsDefaultEnabled = false,
                    Versions = [DummyVersion("1.0.0")]
                }
            ]
        };

        var claimed = store.ClaimDefaultEnabledMods(index);
        Assert.That(claimed, Is.EqualTo(new[] { "mod.default" }));

        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        Assert.That(reloaded.ClaimDefaultEnabledMods(index), Is.Empty);

        reloaded.State.Mods["mod.eula"] = new ModStateRecord { Id = "mod.eula", SourceId = "official" };
        Assert.That(ModStateStore.RequiresLicenseAcceptance(reloaded.State.Mods["mod.eula"], "BUSL-1.1", true, "hash1"), Is.True);

        reloaded.RecordLicenseAcceptance("mod.eula", "BUSL-1.1", "hash1", acceptedAtUnixSeconds: 100);
        Assert.That(ModStateStore.RequiresLicenseAcceptance(reloaded.State.Mods["mod.eula"], "BUSL-1.1", true, "hash1"), Is.False);
        Assert.That(ModStateStore.RequiresLicenseAcceptance(reloaded.State.Mods["mod.eula"], "BUSL-1.1", true, "hash2"), Is.True);
        Assert.That(ModStateStore.RequiresLicenseAcceptance(reloaded.State.Mods["mod.eula"], "MIT", true, "hash1"), Is.True);
        Assert.That(ModStateStore.RequiresLicenseAcceptance(reloaded.State.Mods["mod.eula"], "MIT", false, "hash1"), Is.False);
    }

    [Test]
    public async Task RecordUninstall_WhenStateFileSaveIsBlocked_PreservesActiveFilesDataAndDurableState()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var v1 = await ImportZipAsync(packageStore, "acme.locked.uninstall", "1.0.0", "payload-v1");
        store.RecordInstallOrUpdate("acme.locked.uninstall", v1, "official", ModInstallIntent.Explicit);
        var dataDir = packageStore.GetDataDirectory(v1);
        Directory.CreateDirectory(dataDir);
        var dataFile = Path.Combine(dataDir, "user.json");
        await File.WriteAllTextAsync(dataFile, "{\"keep\":true}");

        using (BlockStateReplacement(statePath))
        {
            Assert.Catch(() => store.RecordUninstall("acme.locked.uninstall", isRestartRequired: false, shouldDeleteData: true));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(v1.Directory), Is.True);
            Assert.That(File.Exists(dataFile), Is.True);
            Assert.That(store.State.Mods.ContainsKey("acme.locked.uninstall"), Is.True);
            Assert.That(store.TryOpenActiveInstallation("acme.locked.uninstall", out var reopened), Is.True);
            Assert.That(reopened?.Manifest.Version, Is.EqualTo("1.0.0"));
        }

        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        Assert.That(reloaded.TryOpenActiveInstallation("acme.locked.uninstall", out _), Is.True);
    }

    [Test]
    public async Task RecordInstallOrUpdate_LocalDirectoryReplacementWhenSaveIsBlocked_PreservesCachedInstallation()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var v1 = await ImportZipAsync(packageStore, "acme.local.savefail", "1.0.0", "v1");
        store.RecordInstallOrUpdate(
            "acme.local.savefail",
            v1,
            ModStateRecord.LocalDirectorySourceId,
            ModInstallIntent.Explicit,
            localDirectoryPath: Path.Combine(_root, "dev-src"),
            localDirectoryFingerprint: "fp-1");

        var v2 = await ImportZipAsync(packageStore, "acme.local.savefail", "1.1.0", "v2");
        using (BlockStateReplacement(statePath))
        {
            Assert.Catch(() => store.RecordInstallOrUpdate(
                "acme.local.savefail",
                v2,
                ModStateRecord.LocalDirectorySourceId,
                ModInstallIntent.Explicit,
                localDirectoryPath: Path.Combine(_root, "dev-src"),
                localDirectoryFingerprint: "fp-2"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(v1.Directory), Is.True);
            Assert.That(store.TryOpenActiveInstallation("acme.local.savefail", out var active), Is.True);
            Assert.That(active?.Manifest.Version, Is.EqualTo("1.0.0"));
        }

        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        Assert.That(reloaded.TryOpenActiveInstallation("acme.local.savefail", out var diskActive), Is.True);
        Assert.That(diskActive?.Manifest.Version, Is.EqualTo("1.0.0"));
    }

    [Test]
    public async Task TryRollback_WhenStateFileSaveIsBlocked_PreservesActiveAndPreviousSlots()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var v1 = await ImportZipAsync(packageStore, "acme.rollback.savefail", "1.0.0", "v1");
        var v2 = await ImportZipAsync(packageStore, "acme.rollback.savefail", "2.0.0", "v2");
        store.RecordInstallOrUpdate("acme.rollback.savefail", v1, "official", ModInstallIntent.Explicit);
        store.RecordInstallOrUpdate("acme.rollback.savefail", v2, "official", ModInstallIntent.Explicit);

        using (BlockStateReplacement(statePath))
        {
            Assert.Catch(() => store.TryRollback("acme.rollback.savefail"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(v1.Directory), Is.True);
            Assert.That(Directory.Exists(v2.Directory), Is.True);
            Assert.That(store.State.Mods["acme.rollback.savefail"].ActiveInstallation?.Version, Is.EqualTo("2.0.0"));
            Assert.That(store.State.Mods["acme.rollback.savefail"].PreviousInstallation?.Version, Is.EqualTo("1.0.0"));
        }

        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        Assert.That(reloaded.TryOpenActiveInstallation("acme.rollback.savefail", out var active), Is.True);
        Assert.That(active?.Manifest.Version, Is.EqualTo("2.0.0"));
        Assert.That(reloaded.State.Mods["acme.rollback.savefail"].PreviousInstallation?.Version, Is.EqualTo("1.0.0"));
    }

    [Test]
    public async Task ReconcileStartupAsync_CommittedRetirementIntentAndReferencedProtection_SweepsOnlyUnreferencedEntries()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var livePrev = await ImportZipAsync(packageStore, "acme.live", "1.0.0", "v1");
        var liveActive = await ImportZipAsync(packageStore, "acme.live", "2.0.0", "v2");
        var pendingBase = await ImportZipAsync(packageStore, "acme.pending", "1.0.0", "p1");
        var pendingTarget = await ImportZipAsync(packageStore, "acme.pending", "2.0.0", "p2");
        var orphanRetired = await ImportZipAsync(packageStore, "acme.orphan", "1.0.0", "orphan");
        var orphanDataDir = packageStore.GetDataDirectory(orphanRetired);
        Directory.CreateDirectory(orphanDataDir);
        await File.WriteAllTextAsync(Path.Combine(orphanDataDir, "prefs.json"), "{}");

        store.RecordInstallOrUpdate("acme.live", livePrev, "official", ModInstallIntent.Explicit);
        store.RecordInstallOrUpdate("acme.live", liveActive, "official", ModInstallIntent.Explicit);
        store.RecordInstallOrUpdate("acme.pending", pendingBase, "official", ModInstallIntent.Explicit);
        store.RecordInstallOrUpdate("acme.pending", pendingTarget, "official", ModInstallIntent.Explicit, isRestartRequired: true);

        // Model interrupted retirement cleanup plus stray retired references pointing at active/previous/pending slots.
        store.State.RetiredDirectories.Add(Path.GetRelativePath(packageStore.RootDirectory, orphanRetired.Directory).Replace('\\', '/'));
        store.State.RetiredDirectories.Add(Path.GetRelativePath(packageStore.RootDirectory, liveActive.Directory).Replace('\\', '/'));
        store.State.RetiredDirectories.Add(Path.GetRelativePath(packageStore.RootDirectory, livePrev.Directory).Replace('\\', '/'));
        store.State.RetiredDirectories.Add(Path.GetRelativePath(packageStore.RootDirectory, pendingTarget.Directory).Replace('\\', '/'));
        store.State.RetiredDataModIds.Add("acme.orphan");
        store.Save();

        var restarted = new ModStateStore(statePath, packageStore);
        restarted.Load();
        var diagnostics = await restarted.ReconcileStartupAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(Directory.Exists(orphanRetired.Directory), Is.False);
            Assert.That(Directory.Exists(orphanDataDir), Is.False);
            Assert.That(Directory.Exists(livePrev.Directory), Is.True);
            Assert.That(Directory.Exists(liveActive.Directory), Is.True);
            Assert.That(Directory.Exists(pendingBase.Directory), Is.True);
            Assert.That(Directory.Exists(pendingTarget.Directory), Is.True);
            Assert.That(restarted.State.RetiredDirectories, Is.Empty);
            Assert.That(restarted.State.RetiredDataModIds, Is.Empty);
        }
    }

    [Test]
    public async Task CommitPendingChanges_WhenCleanupProgressSaveFails_KeepsCommittedStateAndRetriesOnRestart()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var store = new ModStateStore(statePath, packageStore);
        store.Load();

        var live = await ImportZipAsync(packageStore, "acme.keep", "1.0.0", "keep");
        store.RecordInstallOrUpdate("acme.keep", live, "official", ModInstallIntent.Explicit);

        // Model committed durable state where directories were swept on disk,
        // then cleanup-progress Save() could not remove RetiredDirectories before exit.
        store.State.RetiredDirectories.Add("packages/already-removed-slot");
        store.State.RetiredDataModIds.Add("acme.removed");
        store.Save();

        var nextRun = new ModStateStore(statePath, packageStore);
        nextRun.Load();
        var diagnostics = await nextRun.ReconcileStartupAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(nextRun.State.RetiredDirectories, Is.Empty);
            Assert.That(nextRun.State.RetiredDataModIds, Is.Empty);
            Assert.That(Directory.Exists(live.Directory), Is.True);
            Assert.That(nextRun.TryOpenActiveInstallation("acme.keep", out var kept), Is.True);
            Assert.That(kept?.Manifest.Version, Is.EqualTo("1.0.0"));
        }
    }

    [Test]
    public async Task ReconcileStartupAsync_AfterSwitchingFromLocalDirectoryToZip_IgnoresOldDirectoryAndPreservesZipPackage()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var devDir = Path.Combine(_root, "dev-src");
        WriteDevModDirectory(devDir, "acme.switch", "1.0.0", "from-dir-v1");

        var dirInstall = await packageStore.ImportDirectoryAsync(devDir);
        var dirFingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(devDir);

        var store = new ModStateStore(statePath, packageStore);
        store.Load();
        store.RecordInstallOrUpdate(
            "acme.switch",
            dirInstall,
            ModStateRecord.LocalDirectorySourceId,
            ModInstallIntent.Explicit,
            localDirectoryPath: devDir,
            localDirectoryFingerprint: dirFingerprint);

        var zipInstall = await ImportZipAsync(packageStore, "acme.switch", "2.0.0", "from-zip-v2");
        store.RecordInstallOrUpdate(
            "acme.switch",
            zipInstall,
            ModStateRecord.LocalZipSourceId,
            ModInstallIntent.Explicit);

        // Mutate the old development directory after switching provenance to local-zip.
        WriteDevModDirectory(devDir, "acme.switch", "1.1.0", "from-dir-v1.1");

        var restarted = new ModStateStore(statePath, packageStore);
        restarted.Load();
        var diagnostics = await restarted.ReconcileStartupAsync();

        var record = restarted.State.Mods["acme.switch"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(record.SourceId, Is.EqualTo(ModStateRecord.LocalZipSourceId));
            Assert.That(record.LocalDirectoryPath, Is.Null);
            Assert.That(record.LocalDirectoryFingerprint, Is.Null);
            Assert.That(restarted.TryOpenActiveInstallation("acme.switch", out var active), Is.True);
            Assert.That(active?.Manifest.Version, Is.EqualTo("2.0.0"));
        }
    }

    [Test]
    public async Task ReconcileStartupAsync_AfterSwitchingFromLocalDirectoryToRepoThenAnotherRepo_ClearsStaleMetadata()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var devDir = Path.Combine(_root, "dev-repo-src");
        WriteDevModDirectory(devDir, "acme.repo", "1.0.0", "dev");

        var dirInstall = await packageStore.ImportDirectoryAsync(devDir);
        var dirFingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(devDir);

        var store = new ModStateStore(statePath, packageStore);
        store.Load();
        store.RecordInstallOrUpdate(
            "acme.repo",
            dirInstall,
            ModStateRecord.LocalDirectorySourceId,
            ModInstallIntent.Explicit,
            localDirectoryPath: devDir,
            localDirectoryFingerprint: dirFingerprint);

        var repoAInstall = await ImportZipAsync(packageStore, "acme.repo", "2.0.0", "repo-a");
        store.RecordInstallOrUpdate(
            "acme.repo",
            repoAInstall,
            "official",
            ModInstallIntent.Explicit,
            channel: "beta",
            pinnedVersion: "2.0.0");

        var repoBInstall = await ImportZipAsync(packageStore, "acme.repo", "3.0.0", "repo-b");
        store.RecordInstallOrUpdate(
            "acme.repo",
            repoBInstall,
            "community",
            ModInstallIntent.Explicit);

        WriteDevModDirectory(devDir, "acme.repo", "1.5.0", "dev-newer-timestamp");

        var restarted = new ModStateStore(statePath, packageStore);
        restarted.Load();
        var diagnostics = await restarted.ReconcileStartupAsync();

        var record = restarted.State.Mods["acme.repo"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(record.SourceId, Is.EqualTo("community"));
            Assert.That(record.PreferredChannel, Is.Null);
            Assert.That(record.PinnedVersion, Is.Null);
            Assert.That(record.LocalDirectoryPath, Is.Null);
            Assert.That(record.LocalDirectoryFingerprint, Is.Null);
            Assert.That(restarted.TryOpenActiveInstallation("acme.repo", out var active), Is.True);
            Assert.That(active?.Manifest.Version, Is.EqualTo("3.0.0"));
        }
    }

    [Test]
    public async Task ReconcileStartupAsync_WithPendingUpdateSwitchingFromLocalDirToZip_PromotesTargetProvenanceWithoutSyncingOldDirectory()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var devDir = Path.Combine(_root, "dev-pending-src");
        WriteDevModDirectory(devDir, "acme.pending.switch", "1.0.0", "dir-v1");

        var dirInstall = await packageStore.ImportDirectoryAsync(devDir);
        var dirFingerprint = await ModPackageStore.ComputeDirectoryFingerprintAsync(devDir);

        var store = new ModStateStore(statePath, packageStore);
        store.Load();
        store.RecordInstallOrUpdate(
            "acme.pending.switch",
            dirInstall,
            ModStateRecord.LocalDirectorySourceId,
            ModInstallIntent.Explicit,
            localDirectoryPath: devDir,
            localDirectoryFingerprint: dirFingerprint);

        var zipInstall = await ImportZipAsync(packageStore, "acme.pending.switch", "2.0.0", "zip-v2");
        store.RecordInstallOrUpdate(
            "acme.pending.switch",
            zipInstall,
            ModStateRecord.LocalZipSourceId,
            ModInstallIntent.Explicit,
            isRestartRequired: true);

        // Before restart, active slot and live provenance still reflect what is currently running.
        Assert.That(store.State.Mods["acme.pending.switch"].SourceId, Is.EqualTo(ModStateRecord.LocalDirectorySourceId));
        Assert.That(store.State.Mods["acme.pending.switch"].LocalDirectoryPath, Is.EqualTo(Path.GetFullPath(devDir)));

        WriteDevModDirectory(devDir, "acme.pending.switch", "1.2.0", "dir-v1.2");

        var restarted = new ModStateStore(statePath, packageStore);
        restarted.Load();
        var diagnostics = await restarted.ReconcileStartupAsync();

        var record = restarted.State.Mods["acme.pending.switch"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(record.PendingOperation, Is.Null);
            Assert.That(record.SourceId, Is.EqualTo(ModStateRecord.LocalZipSourceId));
            Assert.That(record.LocalDirectoryPath, Is.Null);
            Assert.That(record.LocalDirectoryFingerprint, Is.Null);
            Assert.That(restarted.TryOpenActiveInstallation("acme.pending.switch", out var active), Is.True);
            Assert.That(active?.Manifest.Version, Is.EqualTo("2.0.0"));
        }
    }

    [Test]
    public async Task ReconcileStartupAsync_WithStaleLocalDirectoryFieldsOnNonLocalRecord_ClearsFieldsWithoutSyncingDirectory()
    {
        var packageStore = CreatePackageStore();
        var statePath = Path.Combine(_root, ModStateStore.DefaultFileName);
        var staleDir = Path.Combine(_root, "stale-dev-src");
        WriteDevModDirectory(staleDir, "acme.stale", "1.0.0", "stale-v1");

        var zipInstall = await ImportZipAsync(packageStore, "acme.stale", "2.0.0", "zip-v2");
        var store = new ModStateStore(statePath, packageStore);
        store.Load();
        store.RecordInstallOrUpdate("acme.stale", zipInstall, ModStateRecord.LocalZipSourceId, ModInstallIntent.Explicit);

        // Simulate pre-fix state file where SourceId already changed to local-zip but stale LocalDirectory fields remained.
        store.State.Mods["acme.stale"].LocalDirectoryPath = staleDir;
        store.State.Mods["acme.stale"].LocalDirectoryFingerprint = "stale-fingerprint";
        store.Save();

        var restarted = new ModStateStore(statePath, packageStore);
        restarted.Load();
        var diagnostics = await restarted.ReconcileStartupAsync();

        var reloaded = new ModStateStore(statePath, packageStore);
        reloaded.Load();
        var record = reloaded.State.Mods["acme.stale"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(record.SourceId, Is.EqualTo(ModStateRecord.LocalZipSourceId));
            Assert.That(record.LocalDirectoryPath, Is.Null);
            Assert.That(record.LocalDirectoryFingerprint, Is.Null);
            Assert.That(reloaded.TryOpenActiveInstallation("acme.stale", out var active), Is.True);
            Assert.That(active?.Manifest.Version, Is.EqualTo("2.0.0"));
        }
    }

    private static void WriteDevModDirectory(string directory, string modId, string version, string payload)
    {
        Directory.CreateDirectory(directory);
        ModManifestFile.Write(
            directory,
            new ModManifest
            {
                Id = modId,
                Version = version,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = modId },
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Dev mod" },
                Entry = new UniversalModEntry
                {
                    Assembly = "Entry.dll",
                    Type = "Sample.Entry",
                    Assemblies = ["Entry.dll"],
                    Framework = "net11.0",
                    ModApiVersion = "[1.0.0,2.0.0)"
                }
            });
        File.WriteAllText(Path.Combine(directory, "Entry.dll"), payload);
    }

    private ModPackageStore CreatePackageStore() =>
        new(Path.Combine(_root, "runtime"), Path.Combine(_root, "data"), Path.Combine(_root, "staging"));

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

    private static async Task<ModInstallation> ImportZipAsync(ModPackageStore store, string modId, string version, string payload)
    {
        using var stream = new MemoryStream();
        await using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using (var manifest = archive.CreateEntry(ModManifestFile.FileName).Open())
            {
                await manifest.WriteAsync(
                    Encoding.UTF8.GetBytes(
                        $$"""
                          {
                            "schemaVersion": 1,
                            "id": "{{modId}}",
                            "version": "{{version}}",
                            "entry": {
                              "$type": "universal",
                              "assembly": "Entry.dll",
                              "type": "Sample.Entry",
                              "framework": "net11.0",
                              "modApiVersion": "[1.0,2.0)",
                              "assemblies": ["Entry.dll"]
                            }
                          }
                          """));
            }

            await using (var dll = archive.CreateEntry("Entry.dll").Open())
            {
                await dll.WriteAsync(Encoding.UTF8.GetBytes(payload));
            }
        }

        stream.Position = 0;
        return await store.ImportAsync(stream);
    }

    private static ModIndexVersion DummyVersion(string version) =>
        new()
        {
            Version = version,
            Entry = new UniversalModEntry
            {
                Assembly = "Entry.dll",
                Type = "Sample.Entry",
                Framework = "net11.0",
                ModApiVersion = "[1.0,2.0)",
                Assemblies = ["Entry.dll"]
            },
            Artifact = new ModArtifact { Url = "mod.zip", Size = 128, Sha256 = new string('a', 64) }
        };
}
