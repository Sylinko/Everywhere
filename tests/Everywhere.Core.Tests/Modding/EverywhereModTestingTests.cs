using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Everywhere.Core.Tests.Configuration;
using Everywhere.Interop;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Testing;
using Microsoft.Extensions.DependencyInjection;
using ShadUI.Themes;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// End-to-end tests for <see cref="ModTestHost"/>, <see cref="EverywhereModTestAttribute"/>,
/// <c>EverywhereStage</c>, and offline <c>dotnet test</c> execution in both Source Host and Installed Host modes.
/// </summary>
[NonParallelizable]
public sealed class EverywhereModTestingTests
{
    [EverywhereModTest]
    public async Task DirectEverywhereModTest_SharesSessionAndMeasuresAvaloniaControlOnUIThread()
    {
        var context = ModTestHost.Current;
        Assert.That(context.IsHeadless, Is.True);
        Assert.That(Directory.Exists(context.DataDirectory), Is.True);

        var (hasAccess, desiredSize) = await context.InvokeOnUIThreadAsync(() =>
        {
            var access = Dispatcher.UIThread.CheckAccess();
            var block = new TextBlock { Text = "EverywhereModTest UI Probe" };
            block.Measure(new Size(400, 120));
            return (access, block.DesiredSize);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasAccess, Is.True);
            Assert.That(desiredSize.Width, Is.GreaterThan(0));
            Assert.That(desiredSize.Height, Is.GreaterThan(0));
        }
    }

    [EverywhereModTest(AutoLoadStagedMods = false)]
    public void DirectEverywhereModTest_WhenAutoLoadStagedModsIsFalse_DefersLoadingAndRunsOnUIThread()
    {
        var context = ModTestHost.Current;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Dispatcher.UIThread.CheckAccess(), Is.True);
            Assert.That(context.ModManager.InstalledMods, Is.Empty);
        }
    }

    [Test]
    public async Task ModTestHostRunAsync_ExecutesOnUIThreadAndPropagatesUnhandledDispatcherExceptions()
    {
        await ModTestHost.RunAsync(async host =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Dispatcher.UIThread.CheckAccess(), Is.True);
                Assert.That(ReferenceEquals(ModTestHost.Current, host), Is.True);
            }

            await host.DrainUIAsync();
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await ModTestHost.RunAsync(static async host =>
            {
                Dispatcher.UIThread.Post(static () => throw new InvalidOperationException("RunAsync dispatcher failure"));
                await host.DrainUIAsync();
            });
        });
        Assert.That(exception?.Message, Is.EqualTo("RunAsync dispatcher failure"));
    }

    [Test]
    public async Task ModTestHost_DefaultCoreServices_InitializesInMemorySecretStoreAndPreservesExistingScope()
    {
        await ModTestHost.RunAsync(static _ =>
        {
            var store = NativeSecretStore.Instance;
            store.SetSecret("everywhere-mod-test", "account-1", "secret-value");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(store.GetSecret("everywhere-mod-test", "account-1"), Is.EqualTo("secret-value"));
                Assert.That(store.EnumerateAccounts("everywhere-mod-test"), Is.EqualTo(new[] { "account-1" }));
            }

            store.DeleteSecret("everywhere-mod-test", "account-1");
            Assert.That(store.GetSecret("everywhere-mod-test", "account-1"), Is.Null);
            return Task.CompletedTask;
        });

        using var secretScope = new SecretStoreScope();
        await ModTestHost.RunAsync(_ =>
        {
            Assert.That(ReferenceEquals(NativeSecretStore.Instance, secretScope.Store), Is.True);
            return Task.CompletedTask;
        });
    }

    [Test]
    public void HostAssemblyBootstrap_ParseHostAssets_ResolvesPlatformProjectionRuntimePacksAndExcludesSharedFramework()
    {
        var rootDir = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.HostBootstrapTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDir);

        try
        {
            File.WriteAllBytes(Path.Combine(rootDir, "Everywhere.Core.dll"), []);
            File.WriteAllBytes(Path.Combine(rootDir, "WinRT.Runtime.dll"), []);
            File.WriteAllBytes(Path.Combine(rootDir, "Microsoft.Windows.SDK.NET.dll"), []);
            File.WriteAllBytes(Path.Combine(rootDir, "System.Private.CoreLib.dll"), []);
            File.WriteAllBytes(Path.Combine(rootDir, "System.Runtime.dll"), []);

            var depsPath = Path.Combine(rootDir, "Everywhere.deps.json");
            File.WriteAllText(
                depsPath,
                """
                {
                  "runtimeTarget": {
                    "name": ".NETCoreApp,Version=v11.0/win-x64"
                  },
                  "targets": {
                    ".NETCoreApp,Version=v11.0/win-x64": {
                      "Everywhere.Core/1.0.0": {
                        "runtime": {
                          "Everywhere.Core.dll": {}
                        }
                      },
                      "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/11.0.0": {
                        "runtime": {
                          "System.Private.CoreLib.dll": {},
                          "System.Runtime.dll": {}
                        }
                      },
                      "runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.19041.87": {
                        "runtime": {
                          "WinRT.Runtime.dll": {},
                          "Microsoft.Windows.SDK.NET.dll": {},
                          "System.Runtime.dll": {}
                        }
                      }
                    }
                  },
                  "libraries": {
                    "Everywhere.Core/1.0.0": {
                      "type": "project"
                    },
                    "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/11.0.0": {
                      "type": "runtimepack"
                    },
                    "runtimepack.Microsoft.Windows.SDK.NET.Ref/10.0.19041.87": {
                      "type": "runtimepack"
                    }
                  }
                }
                """,
                Encoding.UTF8);

            var parseMethod = typeof(HostAssemblyBootstrap).GetMethod(
                "ParseHostAssets",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.That(parseMethod, Is.Not.Null);

            var parsed = ((Dictionary<string, string> ManagedAssemblies, Dictionary<string, string> SatelliteAssemblies))parseMethod!
                .Invoke(null, [rootDir, depsPath])!;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed.ManagedAssemblies.ContainsKey("Everywhere.Core"), Is.True);
                Assert.That(parsed.ManagedAssemblies.ContainsKey("WinRT.Runtime"), Is.True);
                Assert.That(parsed.ManagedAssemblies.ContainsKey("Microsoft.Windows.SDK.NET"), Is.True);
                Assert.That(parsed.ManagedAssemblies.ContainsKey("System.Private.CoreLib"), Is.False);
                Assert.That(parsed.ManagedAssemblies.ContainsKey("System.Runtime"), Is.False);
            }
        }
        finally
        {
            TryDeleteDirectory(rootDir);
        }
    }

    [Test]
    public async Task ModTestHost_SequentialHosts_UnloadReversesRegistrationsAndConfirmsBlackBoxCollection()
    {
        var modDir = await CreateFixtureModDirectoryAsync(
            "acme.reversal",
            "1.0.0",
            "R8LifecycleFixture.ResourceReversalLifecycleMod");

        try
        {
            var trace1 = new List<string>();
            var host1 = await ModTestHost.CreateAsync(
                new ModTestHostOptions
                {
                    DevModPaths = [modDir],
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(trace1)
                });

            Assert.That(trace1, Is.EqualTo(new[] { "init:acme.reversal:1.0.0" }));
            await host1.DisposeAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    trace1,
                    Is.EqualTo(new[] { "init:acme.reversal:1.0.0", "dispose:acme.reversal:Unload", "reversed:acme.reversal" }));
                Assert.That(host1.TeardownResult, Is.Not.Null);
                Assert.That(host1.TeardownResult!.Status, Is.EqualTo(ModApplyStatus.Applied));
                Assert.That(host1.TeardownResult.ActiveModIds, Is.Empty);
                Assert.That(host1.TeardownResult.ResidentAssemblyNames, Is.Empty);
            }

            var trace2 = new List<string>();
            var host2 = await ModTestHost.CreateAsync(
                new ModTestHostOptions
                {
                    DevModPaths = [modDir],
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(trace2)
                });

            Assert.That(trace2, Is.EqualTo(new[] { "init:acme.reversal:1.0.0" }));
            await host2.DisposeAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    trace2,
                    Is.EqualTo(new[] { "init:acme.reversal:1.0.0", "dispose:acme.reversal:Unload", "reversed:acme.reversal" }));
                Assert.That(trace1, Has.Count.EqualTo(3));
                Assert.That(host2.TeardownResult?.Status, Is.EqualTo(ModApplyStatus.Applied));
            }
        }
        finally
        {
            TryDeleteDirectory(modDir);
        }
    }

    [Test]
    public async Task ModTestHostRunAsync_WhenBodyThrows_UnloadsModsAndRestoresThemeState()
    {
        var modDir = await CreateFixtureModDirectoryAsync(
            "acme.throw.cleanup",
            "1.0.0",
            "R8LifecycleFixture.ResourceReversalLifecycleMod");
        var previousOverride = SystemAccentColors.ColorOverride;

        try
        {
            var trace = new List<string>();
            var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await ModTestHost.RunAsync(
                    _ =>
                    {
                        SystemAccentColors.ColorOverride = Colors.Crimson;
                        throw new InvalidOperationException("Simulated test body crash");
                    },
                    new ModTestHostOptions
                    {
                        DevModPaths = [modDir],
                        IsOnlyDevMods = true,
                        ShouldRegisterCoreServices = false,
                        TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                        ConfigureServices = services => services.AddSingleton<IList<string>>(trace)
                    });
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(thrown?.Message, Is.EqualTo("Simulated test body crash"));
                Assert.That(
                    trace,
                    Is.EqualTo(new[]
                    {
                        "init:acme.throw.cleanup:1.0.0",
                        "dispose:acme.throw.cleanup:Unload",
                        "reversed:acme.throw.cleanup"
                    }));
                Assert.That(SystemAccentColors.ColorOverride, Is.EqualTo(previousOverride));
            }
        }
        finally
        {
            TryDeleteDirectory(modDir);
        }
    }

    [Test]
    public async Task ModTestHost_WhenModStopFailsDuringTeardown_DisposeAsyncSurfacesFailure()
    {
        var modDir = await CreateFixtureModDirectoryAsync(
            "acme.failing.stop",
            "1.0.0",
            "R8LifecycleFixture.FailingStopMod");
        var previousOverride = SystemAccentColors.ColorOverride;

        try
        {
            var host = await ModTestHost.CreateAsync(
                new ModTestHostOptions
                {
                    DevModPaths = [modDir],
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly
                });

            await host.InvokeOnUIThreadAsync(() => SystemAccentColors.ColorOverride = Colors.MediumPurple);

            var teardownException = await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.DisposeAsync());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(teardownException?.Message, Does.Contain("ModRetirementFailed"));
                Assert.That(teardownException?.Message, Does.Contain("Simulated retirement failure"));
                Assert.That(host.TeardownResult?.Status, Is.EqualTo(ModApplyStatus.RestartRequired));
                Assert.That(SystemAccentColors.ColorOverride, Is.EqualTo(previousOverride));
            }
        }
        finally
        {
            TryDeleteDirectory(modDir);
        }
    }

    [Test]
    public async Task ModTestHostRunAsync_WhenShouldAutoLoadDevModPathsIsFalse_DefersExplicitDevModsForPreSeeding()
    {
        var modDir = await CreateFixtureModDirectoryAsync(
            "acme.seed",
            "1.0.0",
            "R8LifecycleFixture.SeededConfigProbeMod");

        try
        {
            var trace = new List<string>();
            await ModTestHost.RunAsync(
                async host =>
                {
                    Assert.That(host.Mods.TryGetInfo("acme.seed", out _), Is.False);
                    Assert.That(host.StagedModPaths, Is.EqualTo(new[] { modDir }));

                    var dataDir = host.GetModDataDirectory("acme.seed");
                    File.WriteAllText(Path.Combine(dataDir, "seed.txt"), "pre-seeded");

                    var imported = await host.ModManager.ImportDirectoryAsync(host.StagedModPaths[0]);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(imported.Status, Is.EqualTo(ModOperationStatus.Applied), imported.Message);
                        Assert.That(host.Mods.TryGetInfo("acme.seed", out var info), Is.True);
                        Assert.That(info?.State, Is.EqualTo(ModState.Active));
                        Assert.That(trace, Is.EqualTo(new[] { "seed:pre-seeded" }));
                    }
                },
                new ModTestHostOptions
                {
                    DevModPaths = [modDir],
                    ShouldAutoLoadDevModPaths = false,
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(trace)
                });
        }
        finally
        {
            TryDeleteDirectory(modDir);
        }
    }

    [Test]
    public async Task ModTestHostRunAsync_WhenDevModPathsSuppliedWithDefaultOptions_AutoLoadsAutomatically()
    {
        var modDir = await CreateFixtureModDirectoryAsync(
            "acme.default.autoload",
            "1.0.0",
            "R8LifecycleFixture.ResourceReversalLifecycleMod");

        try
        {
            var trace = new List<string>();
            await ModTestHost.RunAsync(
                host =>
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(host.Mods.TryGetInfo("acme.default.autoload", out var info), Is.True);
                        Assert.That(info?.State, Is.EqualTo(ModState.Active));
                        Assert.That(trace, Is.EqualTo(new[] { "init:acme.default.autoload:1.0.0" }));
                    }

                    return Task.CompletedTask;
                },
                new ModTestHostOptions
                {
                    DevModPaths = [modDir],
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(trace)
                });
        }
        finally
        {
            TryDeleteDirectory(modDir);
        }
    }

    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task DotnetTest_SourceHostWithTestedMod_AutoStagesFiltersSkipsAndCapturesDispatcherExceptions()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var sdkOutputDir = LocateSdkOutputDirectory(repoRoot, configuration);
        Assert.That(sdkOutputDir, Is.Not.Null, "Everywhere.Modding.Sdk must be built before running mod testing E2E tests.");

        var rootDir = Path.Combine(
            repoRoot,
            "tests",
            "Everywhere.Core.Tests",
            "obj",
            "mod-testing-e2e",
            $"source-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);
        var deferredDevModDir = await CreateFixtureModDirectoryAsync(
            "acme.deferred.attr",
            "1.0.0",
            "R8LifecycleFixture.DeferredAttributeProbeMod");

        try
        {
            var testProjectPath = CreateOfflineModTestProject(
                rootDir,
                repoRoot,
                sdkOutputDir!,
                everywhereHost: Path.Combine(repoRoot, "src", "Everywhere.Core", "Everywhere.Core.csproj"),
                testedModProject: Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "Everywhere.Mods.Sample.csproj"),
                deferredDevModDirectory: deferredDevModDir);

            var nugetConfigPath = Path.Combine(rootDir, "nuget.config");
            var restoreResult = await RunDotnetAsync(
                rootDir,
                ["restore", testProjectPath, "--configfile", nugetConfigPath, "--ignore-failed-sources"]);
            Assert.That(restoreResult.ExitCode, Is.EqualTo(0), restoreResult.CombinedOutput);

            var passAndSkipResult = await RunDotnetAsync(
                rootDir,
                [
                    "test",
                    testProjectPath,
                    "-c",
                    configuration,
                    "--no-restore",
                    "--filter",
                    "FullyQualifiedName~SampleMod_LoadsInSourceHostAndRendersUI|FullyQualifiedName~SampleMod_DefersExplicitDevModPathsWhenAutoLoadIsFalse|FullyQualifiedName~SampleMod_SkippedTest",
                    "--logger",
                    "console;verbosity=normal"
                ]);
            Assert.That(passAndSkipResult.ExitCode, Is.EqualTo(0), passAndSkipResult.CombinedOutput);
            Assert.That(passAndSkipResult.CombinedOutput, Does.Contain("Passed SampleMod_LoadsInSourceHostAndRendersUI"));
            Assert.That(passAndSkipResult.CombinedOutput, Does.Contain("Passed SampleMod_DefersExplicitDevModPathsWhenAutoLoadIsFalse"));
            Assert.That(passAndSkipResult.CombinedOutput, Does.Contain("Skipped SampleMod_SkippedTest"));

            var failureResult = await RunDotnetAsync(
                rootDir,
                [
                    "test",
                    testProjectPath,
                    "-c",
                    configuration,
                    "--no-build",
                    "--filter",
                    "FullyQualifiedName~SampleMod_IntentionalFailure",
                    "--logger",
                    "console;verbosity=normal"
                ]);
            Assert.That(failureResult.ExitCode, Is.Not.EqualTo(0), failureResult.CombinedOutput);

            var dispatcherResult = await RunDotnetAsync(
                rootDir,
                [
                    "test",
                    testProjectPath,
                    "-c",
                    configuration,
                    "--no-build",
                    "--filter",
                    "FullyQualifiedName~SampleMod_UnhandledDispatcherException",
                    "--logger",
                    "console;verbosity=normal"
                ]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dispatcherResult.ExitCode, Is.Not.EqualTo(0), dispatcherResult.CombinedOutput);
                Assert.That(dispatcherResult.CombinedOutput, Does.Contain("Unhandled UI failure"));
            }
        }
        finally
        {
            TryDeleteDirectory(deferredDevModDir);
            TryDeleteDirectory(rootDir);
        }
    }

    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task DotnetTest_InstalledHost_ExecutesInProcessViaBootstrapAndLoadsSampleMod()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var sdkOutputDir = LocateSdkOutputDirectory(repoRoot, configuration);
        var hostTarget = LocateInstalledHostTarget(repoRoot, configuration);
        Assert.That(sdkOutputDir, Is.Not.Null, "Everywhere.Modding.Sdk must be built before running installed-host tests.");
        Assert.That(hostTarget, Is.Not.Null, "Everywhere platform host must be built before running installed-host tests.");

        var rootDir = Path.Combine(
            repoRoot,
            "tests",
            "Everywhere.Core.Tests",
            "obj",
            "mod-testing-e2e",
            $"installed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(rootDir);

        try
        {
            var localFeedDir = Path.Combine(rootDir, "local-feed");
            var isolatedNuGetCache = Path.Combine(rootDir, "nuget-cache");
            Directory.CreateDirectory(localFeedDir);
            Directory.CreateDirectory(isolatedNuGetCache);

            const string testPackageVersion = "1.0.0-test";
            var packTestingResult = await RunDotnetAsync(
                repoRoot,
                [
                    "pack",
                    Path.Combine(repoRoot, "src", "Everywhere.Modding.Testing", "Everywhere.Modding.Testing.csproj"),
                    "-c",
                    configuration,
                    "--no-restore",
                    "-o",
                    localFeedDir,
                    $"-p:Version={testPackageVersion}"
                ]);
            Assert.That(packTestingResult.ExitCode, Is.EqualTo(0), packTestingResult.CombinedOutput);

            var packNUnitResult = await RunDotnetAsync(
                repoRoot,
                [
                    "pack",
                    Path.Combine(repoRoot, "src", "Everywhere.Modding.Testing.NUnit", "Everywhere.Modding.Testing.NUnit.csproj"),
                    "-c",
                    configuration,
                    "--no-restore",
                    "-o",
                    localFeedDir,
                    $"-p:Version={testPackageVersion}"
                ]);
            Assert.That(packNUnitResult.ExitCode, Is.EqualTo(0), packNUnitResult.CombinedOutput);

            var testProjectPath = CreateOfflineModTestProject(
                rootDir,
                repoRoot,
                sdkOutputDir!,
                everywhereHost: hostTarget!,
                testedModProject: Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "Everywhere.Mods.Sample.csproj"),
                testingFeedDirectory: localFeedDir,
                testingPackageVersion: testPackageVersion,
                restorePackagesPath: isolatedNuGetCache);

            var nugetConfigPath = Path.Combine(rootDir, "nuget.config");
            var restoreResult = await RunDotnetAsync(
                rootDir,
                ["restore", testProjectPath, "--configfile", nugetConfigPath, "--ignore-failed-sources"]);
            Assert.That(restoreResult.ExitCode, Is.EqualTo(0), restoreResult.CombinedOutput);

            var testResult = await RunDotnetAsync(
                rootDir,
                [
                    "test",
                    testProjectPath,
                    "-c",
                    configuration,
                    "--no-restore",
                    "--filter",
                    "FullyQualifiedName~SampleMod_LoadsInSourceHostAndRendersUI",
                    "--logger",
                    "console;verbosity=normal"
                ]);
            Assert.That(testResult.ExitCode, Is.EqualTo(0), testResult.CombinedOutput);
            Assert.That(testResult.CombinedOutput, Does.Contain("Passed SampleMod_LoadsInSourceHostAndRendersUI"));
        }
        finally
        {
            TryDeleteDirectory(rootDir);
        }
    }

    private static string CreateOfflineModTestProject(
        string rootDir,
        string repoRoot,
        string sdkOutputDir,
        string everywhereHost,
        string testedModProject,
        string? testingFeedDirectory = null,
        string? testingPackageVersion = null,
        string? restorePackagesPath = null,
        string? deferredDevModDirectory = null
    )
    {
        var globalPackagesPath = ResolveGlobalNuGetPackagesDirectory(repoRoot);
        var packageVersions = ReadPackageVersions(Path.Combine(repoRoot, "Directory.Packages.props"));
        var testingFeedXml = string.IsNullOrWhiteSpace(testingFeedDirectory)
            ? string.Empty
            : $"\n                     <add key=\"local-testing-feed\" value=\"{SecurityEscapeXml(testingFeedDirectory)}\" />";

        File.WriteAllText(
            Path.Combine(rootDir, "nuget.config"),
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources>
                 <clear />
                 <add key="local-nuget-cache" value="{SecurityEscapeXml(globalPackagesPath)}" />{testingFeedXml}
               </packageSources>
             </configuration>
             """,
            Encoding.UTF8);

        // Isolate the temp test project from the repository's central Directory.Build.* and Directory.Packages.props.
        var restorePackagesElement = string.IsNullOrWhiteSpace(restorePackagesPath)
            ? string.Empty
            : $"<PropertyGroup><RestorePackagesPath>{SecurityEscapeXml(restorePackagesPath)}</RestorePackagesPath></PropertyGroup>";
        File.WriteAllText(Path.Combine(rootDir, "Directory.Build.props"), $"<Project>{restorePackagesElement}</Project>\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(rootDir, "Directory.Build.targets"), "<Project />\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(rootDir, "Directory.Packages.props"), "<Project />\n", Encoding.UTF8);

        var sdkRoot = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "Sdk");
        var linuxNativeRef = OperatingSystem.IsLinux()
            ? $"""
                   <PackageReference Include="SkiaSharp.NativeAssets.Linux" Version="{SecurityEscapeXml(packageVersions["SkiaSharp.NativeAssets.Linux"])}" />
               """
            : string.Empty;
        var isSourceHost = everywhereHost.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        var testingNUnitRef = isSourceHost
            ? $"""
                 <ItemGroup>
                   <ProjectReference Include="{SecurityEscapeXml(Path.Combine(repoRoot, "src", "Everywhere.Modding.Testing.NUnit", "Everywhere.Modding.Testing.NUnit.csproj"))}"
                                     GlobalPropertiesToRemove="$(_EverywhereHostPropertiesToRemove)" />
                 </ItemGroup>
               """
            : $"""
                 <ItemGroup>
                   <PackageReference Include="Everywhere.Modding.Testing.NUnit" Version="{SecurityEscapeXml(testingPackageVersion ?? "1.0.0-test")}" />
                 </ItemGroup>
               """;

        var csprojPath = Path.Combine(rootDir, "SampleMod.Tests.csproj");
        File.WriteAllText(
            csprojPath,
            $"""
             <Project>
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <EverywhereModRole>Test</EverywhereModRole>
                 <EverywhereHost>{SecurityEscapeXml(everywhereHost)}</EverywhereHost>
                 <EverywhereTestedMod>{SecurityEscapeXml(testedModProject)}</EverywhereTestedMod>
                 <EverywhereModToolsDirectory>{SecurityEscapeXml(sdkOutputDir)}</EverywhereModToolsDirectory>
               </PropertyGroup>

               <Import Project="{SecurityEscapeXml(Path.Combine(sdkRoot, "Sdk.props"))}" />

               <ItemGroup>
                 <PackageReference Include="Microsoft.NET.Test.Sdk" Version="{SecurityEscapeXml(packageVersions["Microsoft.NET.Test.Sdk"])}" />
                 <PackageReference Include="NUnit" Version="{SecurityEscapeXml(packageVersions["NUnit"])}" />
                 <PackageReference Include="NUnit3TestAdapter" Version="{SecurityEscapeXml(packageVersions["NUnit3TestAdapter"])}" />
                 {linuxNativeRef}
               </ItemGroup>
             {testingNUnitRef}
               <Import Project="{SecurityEscapeXml(Path.Combine(sdkRoot, "Sdk.targets"))}" />
             </Project>
             """,
            Encoding.UTF8);

        var deferredTestCode = string.IsNullOrWhiteSpace(deferredDevModDirectory)
            ? string.Empty
            : $$"""

                    [EverywhereModTest(AutoLoadStagedMods = false, DevModPaths = [@"{{deferredDevModDirectory.Replace("\"", "\"\"", StringComparison.Ordinal)}}"])]
                    public async Task SampleMod_DefersExplicitDevModPathsWhenAutoLoadIsFalse()
                    {
                        var context = ModTestHost.Current;
                        Assert.That(context.Mods.TryGetInfo("acme.deferred.attr", out _), Is.False);
                        Assert.That(context.StagedModPaths, Has.Count.EqualTo(1));

                        var dataDir = context.GetModDataDirectory("acme.deferred.attr");
                        var imported = await context.ModManager.ImportDirectoryAsync(context.StagedModPaths[0]);
                        Assert.That(imported.Status, Is.EqualTo(Everywhere.Modding.ModOperationStatus.Applied), imported.Message);
                        Assert.That(File.Exists(Path.Combine(dataDir, "activated.txt")), Is.True);
                    }
                """;

        File.WriteAllText(
            Path.Combine(rootDir, "SampleModE2ETests.cs"),
            $$"""
            using System;
            using System.IO;
            using System.Linq;
            using System.Threading.Tasks;
            using Avalonia;
            using Avalonia.Controls;
            using Avalonia.Threading;
            using Everywhere.Modding.Abstractions;
            using Everywhere.Modding.Testing;
            using NUnit.Framework;

            namespace SampleMod.E2E.Tests;

            public sealed class SampleModE2ETests
            {
                [EverywhereModTest]
                public async Task SampleMod_LoadsInSourceHostAndRendersUI()
                {
                    var context = ModTestHost.Current;
                    Assert.That(context.IsHeadless, Is.True);
                    Assert.That(
                        string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "Everywhere", StringComparison.OrdinalIgnoreCase),
                        Is.False);

                    Assert.That(context.Mods.TryGetInfo("everywhere.sample.navigation", out var sampleMod), Is.True);
                    Assert.That(sampleMod, Is.Not.Null);
                    Assert.That(sampleMod!.State, Is.EqualTo(ModState.Active));

                    var desiredSize = await context.InvokeOnUIThreadAsync(() =>
                    {
                        var textBlock = new TextBlock { Text = "Sample Mod Test" };
                        textBlock.Measure(new Size(320, 80));
                        return textBlock.DesiredSize;
                    });
                    Assert.That(desiredSize.Width, Is.GreaterThan(0));
                    Assert.That(desiredSize.Height, Is.GreaterThan(0));
                }

                [EverywhereModTest]
                [Ignore("Intentional skip verification")]
                public void SampleMod_SkippedTest()
                {
                    Assert.Fail("Ignored test should not execute.");
                }

                [EverywhereModTest]
                public void SampleMod_IntentionalFailure()
                {
                    Assert.That(1, Is.EqualTo(2));
                }

                [EverywhereModTest]
                public async Task SampleMod_UnhandledDispatcherException()
                {
                    Dispatcher.UIThread.Post(static () => throw new InvalidOperationException("Unhandled UI failure"));
                    await ModTestHost.Current.DrainUIAsync();
                }
            {{deferredTestCode}}
            }
            """,
            Encoding.UTF8);

        return csprojPath;
    }

    private static Dictionary<string, string> ReadPackageVersions(string directoryPackagesPropsPath)
    {
        var doc = XDocument.Load(directoryPackagesPropsPath);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in doc.Descendants("PackageVersion"))
        {
            var id = element.Attribute("Include")?.Value;
            var version = element.Attribute("Version")?.Value;
            if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(version))
            {
                map[id] = version;
            }
        }

        return map;
    }

    private static string ResolveGlobalNuGetPackagesDirectory(string repoRoot)
    {
        var repoPackagesDir = Path.Combine(repoRoot, ".nuget", "packages");
        if (Directory.Exists(repoPackagesDir))
        {
            return Path.GetFullPath(repoPackagesDir);
        }

        var overrideDir = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (!string.IsNullOrWhiteSpace(overrideDir) && Directory.Exists(overrideDir))
        {
            return Path.GetFullPath(overrideDir);
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, ".nuget", "packages");
    }

    private static async Task<ProcessOutput> RunDotnetAsync(string workingDirectory, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start dotnet process.");
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore best-effort cleanup failures on timeout.
            }

            throw;
        }

        try
        {
            await Task.WhenAll(stdOutTask, stdErrTask).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Do not wait forever on redirected pipes inherited by background compiler/MSBuild servers.
        }

        var stdout = stdOutTask.IsCompletedSuccessfully ? await stdOutTask : string.Empty;
        var stderr = stdErrTask.IsCompletedSuccessfully ? await stdErrTask : string.Empty;
        return new ProcessOutput(process.ExitCode, $"{stdout}{Environment.NewLine}{stderr}");
    }

    private static string? LocateSdkOutputDirectory(string repoRoot, string configuration)
    {
        var sdkRoot = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "bin", configuration);
        if (!Directory.Exists(sdkRoot))
        {
            return null;
        }

        return Directory.EnumerateFiles(sdkRoot, "Everywhere.Modding.Sdk.dll", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(Path.GetDirectoryName)
            .FirstOrDefault(dir => dir is not null &&
                File.Exists(Path.Combine(dir, "bundled", "avalonia", "Avalonia.Build.Tasks.dll")));
    }

    private static string? LocateInstalledHostTarget(string repoRoot, string configuration)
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
                    BundleDir = bundleDir,
                    ManagedAssemblyPath = Path.Combine(bundleDir, "Contents", "MonoBundle", "Everywhere.dll"),
                    DescriptorPath = Path.Combine(bundleDir, "Contents", "MonoBundle", "mod-host.json")
                })
                .Where(candidate => File.Exists(candidate.ManagedAssemblyPath) && File.Exists(candidate.DescriptorPath))
                .OrderByDescending(candidate => File.GetLastWriteTimeUtc(candidate.ManagedAssemblyPath))
                .Select(candidate => candidate.BundleDir)
                .FirstOrDefault();
        }

        var projectDirectory = OperatingSystem.IsWindows()
            ? "Everywhere.Windows"
            : OperatingSystem.IsLinux()
                ? "Everywhere.Linux"
                : throw new PlatformNotSupportedException("Unsupported OS platform for host lookup.");

        var root = Path.Combine(repoRoot, "src", projectDirectory, "bin", configuration);
        if (!Directory.Exists(root))
        {
            return null;
        }

        return Directory.EnumerateFiles(root, "mod-host.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(Path.GetDirectoryName)
            .FirstOrDefault();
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

    private static string SecurityEscapeXml(string value) =>
        value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup failures in temporary directories.
        }
    }

    private static readonly SemaphoreSlim LifecycleFixtureGate = new(1, 1);
    private static string? _lifecycleFixtureAssemblyPath;

    private static async Task<string> EnsureLifecycleFixtureAssemblyAsync()
    {
        if (_lifecycleFixtureAssemblyPath is { Length: > 0 } existing && File.Exists(existing))
        {
            return existing;
        }

        await LifecycleFixtureGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_lifecycleFixtureAssemblyPath is { Length: > 0 } cached && File.Exists(cached))
            {
                return cached;
            }

            var repoRoot = FindRepositoryRoot();
            var configuration = DetectBuildConfiguration();
            var fixtureDir = Path.Combine(repoRoot, "tests", "Everywhere.Core.Tests", "obj", "mod-testing-e2e", "r8-fixture");
            Directory.CreateDirectory(fixtureDir);

            var globalPackagesPath = ResolveGlobalNuGetPackagesDirectory(repoRoot);
            var nugetConfigPath = Path.Combine(fixtureDir, "nuget.config");
            File.WriteAllText(
                nugetConfigPath,
                $"""
                 <?xml version="1.0" encoding="utf-8"?>
                 <configuration>
                   <packageSources>
                     <clear />
                     <add key="local-nuget-cache" value="{SecurityEscapeXml(globalPackagesPath)}" />
                   </packageSources>
                 </configuration>
                 """,
                Encoding.UTF8);

            File.WriteAllText(Path.Combine(fixtureDir, "Directory.Build.props"), "<Project />\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(fixtureDir, "Directory.Build.targets"), "<Project />\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(fixtureDir, "Directory.Packages.props"), "<Project />\n", Encoding.UTF8);

            var abstractionsPath = typeof(IMod).Assembly.Location;
            var diAbstractionsPath = typeof(ServiceProviderServiceExtensions).Assembly.Location;
            var csprojPath = Path.Combine(fixtureDir, "R8LifecycleFixture.csproj");
            File.WriteAllText(
                csprojPath,
                $"""
                 <Project Sdk="Microsoft.NET.Sdk">
                   <PropertyGroup>
                     <TargetFramework>net11.0</TargetFramework>
                     <ImplicitUsings>enable</ImplicitUsings>
                     <Nullable>enable</Nullable>
                   </PropertyGroup>
                   <ItemGroup>
                     <Reference Include="Everywhere.Modding.Abstractions">
                       <HintPath>{SecurityEscapeXml(abstractionsPath)}</HintPath>
                       <Private>false</Private>
                     </Reference>
                     <Reference Include="Microsoft.Extensions.DependencyInjection.Abstractions">
                       <HintPath>{SecurityEscapeXml(diAbstractionsPath)}</HintPath>
                       <Private>false</Private>
                     </Reference>
                   </ItemGroup>
                 </Project>
                 """,
                Encoding.UTF8);

            File.WriteAllText(
                Path.Combine(fixtureDir, "Fixtures.cs"),
                """
                using Everywhere.Modding.Abstractions;
                using Microsoft.Extensions.DependencyInjection;

                namespace R8LifecycleFixture;

                public sealed class ResourceReversalLifecycleMod : IMod, IAsyncDisposable
                {
                    private IModContext? _context;
                    private IList<string>? _trace;

                    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                    {
                        _context = context;
                        _trace = context.Services.GetRequiredService<IList<string>>();
                        var version = context.Mods.TryGetInfo(context.ModId, out var info) ? info.Version : "unknown";
                        _trace.Add($"init:{context.ModId}:{version}");
                        context.Register(new ReversalHandle(_trace, context.ModId));
                        return ValueTask.CompletedTask;
                    }

                    public ValueTask DisposeAsync()
                    {
                        if (_context is not null)
                        {
                            _trace?.Add($"dispose:{_context.ModId}:{_context.StopReason}");
                        }

                        return ValueTask.CompletedTask;
                    }

                    private sealed class ReversalHandle(IList<string> trace, string modId) : IDisposable
                    {
                        public void Dispose() => trace.Add($"reversed:{modId}");
                    }
                }

                public sealed class FailingStopMod : IMod, IAsyncDisposable
                {
                    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;

                    public ValueTask DisposeAsync() => throw new InvalidOperationException("Simulated retirement failure");
                }

                public sealed class SeededConfigProbeMod : IMod
                {
                    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                    {
                        var trace = context.Services.GetRequiredService<IList<string>>();
                        var content = File.ReadAllText(Path.Combine(context.DataDirectory, "seed.txt"));
                        trace.Add($"seed:{content}");
                        return ValueTask.CompletedTask;
                    }
                }

                public sealed class DeferredAttributeProbeMod : IMod
                {
                    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
                    {
                        File.WriteAllText(Path.Combine(context.DataDirectory, "activated.txt"), "activated");
                        return ValueTask.CompletedTask;
                    }
                }
                """,
                Encoding.UTF8);

            var restoreResult = await RunDotnetAsync(
                fixtureDir,
                ["restore", csprojPath, "--configfile", nugetConfigPath, "--ignore-failed-sources"]).ConfigureAwait(false);
            Assert.That(restoreResult.ExitCode, Is.EqualTo(0), restoreResult.CombinedOutput);

            var buildResult = await RunDotnetAsync(
                fixtureDir,
                ["build", csprojPath, "-c", configuration, "--no-restore"]).ConfigureAwait(false);
            Assert.That(buildResult.ExitCode, Is.EqualTo(0), buildResult.CombinedOutput);

            var outputDll = Path.Combine(fixtureDir, "bin", configuration, "net11.0", "R8LifecycleFixture.dll");
            Assert.That(File.Exists(outputDll), Is.True, $"Expected fixture assembly at '{outputDll}'.");
            _lifecycleFixtureAssemblyPath = outputDll;
            return outputDll;
        }
        finally
        {
            LifecycleFixtureGate.Release();
        }
    }

    private static async Task<string> CreateFixtureModDirectoryAsync(string id, string version, string entryType)
    {
        var assemblyLocation = await EnsureLifecycleFixtureAssemblyAsync().ConfigureAwait(false);
        var directory = Path.Combine(
            Path.GetTempPath(),
            "Everywhere.ModTestFixtures",
            $"{id}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);

        var assemblyFileName = Path.GetFileName(assemblyLocation);
        File.Copy(assemblyLocation, Path.Combine(directory, assemblyFileName), overwrite: true);
        File.WriteAllText(Path.Combine(directory, "README.md"), "# Lifecycle fixture");

        var manifest = new ModManifest
        {
            Id = id,
            Version = version,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Lifecycle fixture mod" },
            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "README.md" },
            Entry = new UniversalModEntry
            {
                Assembly = assemblyFileName,
                Type = entryType,
                Assemblies = [assemblyFileName],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)"
            }
        };
        ModManifestFile.Write(directory, manifest);
        return directory;
    }

    private sealed record ProcessOutput(int ExitCode, string CombinedOutput);
}
