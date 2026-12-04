using Everywhere.AI;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Initialization;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.DevHost;
using Everywhere.ProcessIsolation.ModDevHost;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Covers <see cref="ModDevHostService"/> lifecycle, shared isolated dev-host logs, named sessions,
/// and headless end-to-end execution of an isolated <c>Everywhere.exe</c> host loading a dev mod package.
/// </summary>
public sealed class ModDevHostTests
{
    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task LaunchAsync_DevHostHeadlessWithSampleMod_LoadsModManagesLifecycleWritesSharedLogsAndCleansUp()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostExe = LocateHostExecutable(repoRoot, configuration);
        var sampleModZip = LocateSingleFile(
            Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "bin", configuration),
            "everywhere.sample.navigation-*.zip");

        if (hostExe is null || sampleModZip is null)
        {
            Assert.Fail("Everywhere host must be built and Everywhere.Mods.Sample must be packed (EverywherePack) before running dev host integration tests.");
            return;
        }

        await using var service = new ModDevHostService();
        var session = await service.LaunchAsync(
            new ModDevHostLaunchOptions
            {
                IsHeadless = true,
                OnlyDevMods = true,
                HostExecutablePath = hostExe,
                StartupTimeout = TimeSpan.FromSeconds(45)
            });

        var profileDir = session.ProfileDirectory;
        var logFilePath = session.LogFilePath;
        var processLogPath = session.ProcessLogPath;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.SessionId, Does.StartWith("run-"));
            Assert.That(session.IsHeadless, Is.True);
            Assert.That(Directory.Exists(profileDir), Is.True);
            Assert.That(PathUtilities.IsResolvedPathInsideDirectory(profileDir, RuntimeConstants.GetUserFolderPath("sessions", "mod-dev-host")), Is.True);
            Assert.That(profileDir, Is.Not.EqualTo(RuntimeConstants.WritableFolderPath));
            Assert.That(Path.GetFileName(logFilePath), Is.EqualTo(Entrance.DevHostLogFileName));
            Assert.That(File.Exists(logFilePath), Is.True);
            Assert.That(File.Exists(processLogPath), Is.True);
        }

        var initialStatus = await session.GetStatusAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialStatus.IsReady, Is.True);
            Assert.That(initialStatus.IsHeadless, Is.True);
            Assert.That(initialStatus.LogFilePath, Is.EqualTo(logFilePath));
            Assert.That(initialStatus.ProcessLogPath, Is.EqualTo(processLogPath));
            Assert.That(initialStatus.Mods, Is.Empty);
        }

        var importOutcome = await session.ImportOrReloadModAsync(sampleModZip);
        Assert.That(importOutcome.IsSuccess, Is.True, importOutcome.Message);

        var loadedStatus = await session.GetStatusAsync();
        Assert.That(loadedStatus.Mods.Any(static m => m is { Id: "everywhere.sample.navigation", State: ModState.Active }), Is.True);

        var disableOutcome = await session.SetModEnabledAsync("everywhere.sample.navigation", isEnabled: false);
        Assert.That(disableOutcome.IsSuccess, Is.True, disableOutcome.Message);

        var disabledStatus = await session.GetStatusAsync();
        Assert.That(disabledStatus.Mods.Any(static m => m is { Id: "everywhere.sample.navigation", IsEnabled: false }), Is.True);

        if (disableOutcome.Status == ModOperationStatus.Applied)
        {
            var enableOutcome = await session.SetModEnabledAsync("everywhere.sample.navigation", isEnabled: true);
            Assert.That(enableOutcome.Status, Is.EqualTo(ModOperationStatus.Applied), enableOutcome.Message);

            var reEnabledStatus = await session.GetStatusAsync();
            Assert.That(reEnabledStatus.Mods.Any(static m => m is { Id: "everywhere.sample.navigation", State: ModState.Active }), Is.True);
        }
        else
        {
            Assert.That(disableOutcome.Status, Is.EqualTo(ModOperationStatus.RestartRequired));
            Assert.That(disabledStatus.IsRestartRequired, Is.True);
        }

        // Shared-read verification: both log files must remain concurrently readable while the child process is still running.
        Assert.That(ReadSharedText(logFilePath), Is.Not.Empty);
        _ = ReadSharedText(processLogPath);

        await service.StopSessionAsync(session.SessionId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.HasExited, Is.True);
            Assert.That(service.TryGetSession(session.SessionId), Is.Null);
            Assert.That(Directory.Exists(profileDir), Is.False);
        }
    }

    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task LaunchAsync_NamedSession_PersistsUnderUserSessionsAndRejectsDuplicateActiveLaunch()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostExe = LocateHostExecutable(repoRoot, configuration);
        if (hostExe is null)
        {
            Assert.Fail("Everywhere host must be built before running named dev host integration tests.");
            return;
        }

        var sessionId = $"named-{Guid.NewGuid():N}"[..16];
        var expectedProfileDir = Path.GetFullPath(Path.Combine(RuntimeConstants.UserFolderPath, "sessions", "mod-dev-host", sessionId));

        await using var service = new ModDevHostService();
        try
        {
            var session = await service.LaunchAsync(
                new ModDevHostLaunchOptions
                {
                    SessionId = sessionId,
                    IsHeadless = true,
                    OnlyDevMods = true,
                    HostExecutablePath = hostExe,
                    StartupTimeout = TimeSpan.FromSeconds(45)
                });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.SessionId, Is.EqualTo(sessionId));
                Assert.That(session.ProfileDirectory, Is.EqualTo(expectedProfileDir));
                Assert.That(Directory.Exists(expectedProfileDir), Is.True);
            }

            var activeService = service;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await activeService.LaunchAsync(
                    new ModDevHostLaunchOptions
                    {
                        SessionId = sessionId,
                        IsHeadless = true,
                        OnlyDevMods = true,
                        HostExecutablePath = hostExe,
                        StartupTimeout = TimeSpan.FromSeconds(10)
                    }));

            await service.StopSessionAsync(sessionId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.HasExited, Is.True);
                Assert.That(Directory.Exists(expectedProfileDir), Is.True);
            }
        }
        finally
        {
            if (Directory.Exists(expectedProfileDir))
            {
                Directory.Delete(expectedProfileDir, recursive: true);
            }
        }
    }

    [Test]
    public void AddCloudClient_WhenOffline_RegistersContractsWithoutNetworkInitializers()
    {
        var offlineServices = new ServiceCollection().AddCloudClient(isOffline: true);
        var onlineServices = new ServiceCollection().AddCloudClient();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(offlineServices.Any(descriptor => descriptor.ServiceType == typeof(ICloudClient)), Is.True);
            Assert.That(offlineServices.Any(descriptor => descriptor.ServiceType == typeof(IChatSyncService)), Is.True);
            Assert.That(offlineServices.Any(descriptor => descriptor.ServiceType == typeof(IOfficialModelProvider)), Is.True);
            Assert.That(offlineServices.Any(descriptor => descriptor.ServiceType == typeof(CloudNotificationSource)), Is.True);
            Assert.That(offlineServices.Count(descriptor => descriptor.ServiceType == typeof(AsyncInitializerRegistration)), Is.Zero);
            Assert.That(onlineServices.Count(descriptor => descriptor.ServiceType == typeof(AsyncInitializerRegistration)), Is.EqualTo(4));
        }
    }

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    private static string DetectBuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string? LocateHostExecutable(string repoRoot, string configuration)
    {
        if (OperatingSystem.IsMacOS())
        {
            var macRoot = Path.Combine(repoRoot, "src", "Everywhere.Mac", "bin", configuration);
            if (!Directory.Exists(macRoot))
            {
                return null;
            }

            return Directory.EnumerateDirectories(macRoot, "Everywhere.app", SearchOption.AllDirectories)
                .Select(bundleDir => new
                {
                    ExecutablePath = Path.Combine(bundleDir, "Contents", "MacOS", "Everywhere"),
                    ManagedAssemblyPath = Path.Combine(bundleDir, "Contents", "MonoBundle", "Everywhere.dll"),
                    DescriptorPath = Path.Combine(bundleDir, "Contents", "MonoBundle", "mod-host.json")
                })
                .Where(candidate => File.Exists(candidate.ExecutablePath) && File.Exists(candidate.DescriptorPath))
                .OrderByDescending(candidate => File.Exists(candidate.ManagedAssemblyPath)
                    ? File.GetLastWriteTimeUtc(candidate.ManagedAssemblyPath)
                    : File.GetLastWriteTimeUtc(candidate.ExecutablePath))
                .Select(candidate => candidate.ExecutablePath)
                .FirstOrDefault();
        }

        var (projectDirectory, executableName) = OperatingSystem.IsWindows()
            ? ("Everywhere.Windows", "Everywhere.exe")
            : OperatingSystem.IsLinux()
                ? ("Everywhere.Linux", "Everywhere")
                : throw new PlatformNotSupportedException("Unsupported OS platform for host lookup.");

        var root = Path.Combine(repoRoot, "src", projectDirectory, "bin", configuration);
        if (!Directory.Exists(root))
        {
            return null;
        }

        return Directory.EnumerateFiles(root, "mod-host.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(descriptorPath => Path.Combine(Path.GetDirectoryName(descriptorPath) ?? string.Empty, executableName))
            .FirstOrDefault(File.Exists);
    }

    private static string? LocateSingleFile(string rootDirectory, string searchPattern)
    {
        if (!Directory.Exists(rootDirectory))
        {
            return null;
        }

        return Directory.EnumerateFiles(rootDirectory, searchPattern, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }
}
