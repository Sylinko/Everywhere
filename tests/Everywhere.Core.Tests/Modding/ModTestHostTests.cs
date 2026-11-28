using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Common;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.TestHost;
using Everywhere.ProcessIsolation.ModTestHost;
using Everywhere.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Covers <see cref="ModDevelopmentPlugin"/> contracts, shared isolated test-host logs,
/// and headless end-to-end execution of an isolated <c>Everywhere.exe</c> host loading a dev mod package.
/// </summary>
public sealed class ModTestHostTests
{
    [Test]
    public void ModDevelopmentPlugin_MetadataAndFunctions_EnforceExpectedPermissionTiers()
    {
        var service = Substitute.For<IModTestHostService>();
        var blobStorage = Substitute.For<IBlobStorage>();
        var plugin = new ModDevelopmentPlugin(service, blobStorage, NullLogger<ModDevelopmentPlugin>.Instance);

        Assert.That(plugin.Key, Is.EqualTo("builtin.mod_development"));

        var functions = plugin.GetChatFunctions()
            .ToDictionary(static f => f.Name, StringComparer.Ordinal);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(functions.ContainsKey("get_mod_test_host_logs"), Is.False);
            Assert.That(functions["launch_mod_test_host"].Permissions, Is.EqualTo(ChatFunctionPermissions.FullAccess));
            Assert.That(functions["launch_mod_test_host"].CanBypassApproval, Is.False);
            Assert.That(functions["manage_mod_test_host_mod"].Permissions, Is.EqualTo(ChatFunctionPermissions.FullAccess));
            Assert.That(functions["manage_mod_test_host_mod"].CanBypassApproval, Is.False);
            Assert.That(functions["stop_mod_test_host"].Permissions, Is.EqualTo(ChatFunctionPermissions.ProcessAccess));
            Assert.That(functions["interact_mod_test_host_ui"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenAccess));
            Assert.That(functions["interact_mod_test_host_ui"].CanBypassApproval, Is.False);
            Assert.That(functions["get_mod_test_host_status"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenRead));
            Assert.That(functions["list_mod_test_host_windows"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenRead));
            Assert.That(functions["open_mod_test_host_page"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenRead));
            Assert.That(functions["inspect_mod_test_host_ui"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenRead));
            Assert.That(functions["capture_mod_test_host_screenshot"].Permissions, Is.EqualTo(ChatFunctionPermissions.ScreenRead));
        }
    }

    [Test]
    [Platform("Win")]
    public async Task LaunchAsync_IsolatedHeadlessWithSampleMod_LoadsModOpensPageRendersScreenshotWritesSharedLogsAndCleansUp()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostExe = LocateSingleFile(
            Path.Combine(repoRoot, "src", "Everywhere.Windows", "bin", configuration),
            "Everywhere.exe");
        var sampleModZip = LocateSingleFile(
            Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "bin", configuration),
            "everywhere.sample.navigation-*.zip");

        if (hostExe is null || sampleModZip is null)
        {
            Assert.Fail("Everywhere.exe must be built and Everywhere.Mods.Sample must be packed (EverywherePack) before running test host integration tests.");
            return;
        }

        await using var service = new ModTestHostService();
        var session = await service.LaunchAsync(
            new ModTestHostLaunchOptions
            {
                IsHeadless = true,
                OnlyDevMods = true,
                DevModPaths = [sampleModZip],
                HostExecutablePath = hostExe,
                StartupTimeout = TimeSpan.FromSeconds(45)
            });

        var profileDir = session.ProfileDirectory;
        var logFilePath = session.LogFilePath;
        var processLogPath = session.ProcessLogPath;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.IsHeadless, Is.True);
            Assert.That(Directory.Exists(profileDir), Is.True);
            Assert.That(profileDir, Is.Not.EqualTo(RuntimeConstants.WritableFolderPath));
            Assert.That(File.Exists(logFilePath), Is.True);
            Assert.That(File.Exists(processLogPath), Is.True);
        }

        var status = await session.GetStatusAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.IsReady, Is.True);
            Assert.That(status.IsHeadless, Is.True);
            Assert.That(status.LogFilePath, Is.EqualTo(logFilePath));
            Assert.That(status.ProcessLogPath, Is.EqualTo(processLogPath));
            Assert.That(status.Mods.Any(static m => m is { Id: "everywhere.sample.navigation", State: ModState.Active }), Is.True);
        }

        var navigation = await session.OpenPageAsync("SamplePage");
        Assert.That(navigation.IsSuccess, Is.True, navigation.Message);

        var windows = await session.ListWindowsAsync();
        Assert.That(windows, Is.Not.Empty);

        var tree = await session.GetVisualTreeAsync(maxDepth: 8, maxNodes: 200);
        Assert.That(tree, Is.Not.Null);

        var screenshot = await session.CaptureScreenshotAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(screenshot.Width, Is.GreaterThan(0));
            Assert.That(screenshot.Height, Is.GreaterThan(0));
            Assert.That(screenshot.PngBytes, Has.Length.GreaterThan(64));
            Assert.That(screenshot.PngBytes[..4], Is.EqualTo(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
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
