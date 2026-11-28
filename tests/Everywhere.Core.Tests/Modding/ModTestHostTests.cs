using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins.BuiltIn;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.TestHost;
using Everywhere.ProcessIsolation.ModTestHost;
using Everywhere.Storage;
using Microsoft.Extensions.AI;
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
            Assert.That(session.SessionId, Does.StartWith("run-"));
            Assert.That(session.IsHeadless, Is.True);
            Assert.That(Directory.Exists(profileDir), Is.True);
            Assert.That(PathUtilities.IsResolvedPathInsideDirectory(profileDir, RuntimeConstants.GetUserFolderPath("sessions", "mod-host")), Is.True);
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

    [Test]
    public async Task ModDevelopmentPlugin_SessionResolution_DefaultsToSoleActiveSessionAndRejectsAmbiguousOrEmpty()
    {
        var service = Substitute.For<IModTestHostService>();
        var blobStorage = Substitute.For<IBlobStorage>();
        var plugin = new ModDevelopmentPlugin(service, blobStorage, NullLogger<ModDevelopmentPlugin>.Instance);
        var statusFn = plugin.GetChatFunctions()
            .Single(static f => f.Name == "get_mod_test_host_status");

        service.Sessions.Returns([]);
        var emptyError = await Assert.ThrowsAsync<HandledFunctionInvokingException>(async () =>
            await statusFn.Function.InvokeAsync(new AIFunctionArguments()));
        if (emptyError is null)
        {
            Assert.Fail("Expected HandledFunctionInvokingException.");
            return;
        }

        Assert.That(emptyError.SubExceptionType, Is.EqualTo(HandledFunctionInvokingExceptionType.ArgumentMissing));

        var sessionA = Substitute.For<IModTestHostSession>();
        sessionA.SessionId.Returns("alpha");
        sessionA.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(
            new ModTestHostStatus("alpha", 123, true, true, false, "/profile", "/host.log", "/proc.log", ModLaunchMode.Normal, [], []));
        service.Sessions.Returns([sessionA]);

        var singleResult = await statusFn.Function.InvokeAsync(new AIFunctionArguments());
        Assert.That(singleResult?.ToString(), Does.Contain("\"sessionId\": \"alpha\""));

        var sessionB = Substitute.For<IModTestHostSession>();
        sessionB.SessionId.Returns("beta");
        service.Sessions.Returns([sessionA, sessionB]);

        var ambiguousError = await Assert.ThrowsAsync<HandledFunctionInvokingException>(async () =>
            await statusFn.Function.InvokeAsync(new AIFunctionArguments()));
        if (ambiguousError is null)
        {
            Assert.Fail("Expected HandledFunctionInvokingException.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ambiguousError.SubExceptionType, Is.EqualTo(HandledFunctionInvokingExceptionType.ArgumentError));
            Assert.That(ambiguousError.Message, Does.Contain("alpha").And.Contain("beta"));
        }
    }

    [Test]
    [Platform("Win")]
    public async Task LaunchAsync_NamedSession_PersistsUnderUserSessionsAndRejectsDuplicateActiveLaunch()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostExe = LocateSingleFile(
            Path.Combine(repoRoot, "src", "Everywhere.Windows", "bin", configuration),
            "Everywhere.exe");
        if (hostExe is null)
        {
            Assert.Fail("Everywhere.exe must be built before running named test host integration tests.");
            return;
        }

        var sessionId = $"named-{Guid.NewGuid():N}"[..16];
        var expectedProfileDir = Path.GetFullPath(Path.Combine(RuntimeConstants.UserFolderPath, "sessions", "mod-host", sessionId));

        await using var service = new ModTestHostService();
        try
        {
            var session = await service.LaunchAsync(
                new ModTestHostLaunchOptions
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
                    new ModTestHostLaunchOptions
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
