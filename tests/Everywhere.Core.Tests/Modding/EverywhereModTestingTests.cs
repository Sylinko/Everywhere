using System.Diagnostics;
using System.Reflection;
using System.Text;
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
/// Unit tests for <see cref="ModTestHost"/>, <see cref="EverywhereModTestAttribute"/>,
/// and <see cref="HostAssemblyBootstrap"/>.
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
    public async Task ModTestHostRunAsync_AutoLoadToggle_AutoLoadsByDefaultAndDefersWhenDisabled()
    {
        var autoloadDir = await CreateFixtureModDirectoryAsync(
            "acme.default.autoload",
            "1.0.0",
            "R8LifecycleFixture.ResourceReversalLifecycleMod");
        var seedDir = await CreateFixtureModDirectoryAsync(
            "acme.seed",
            "1.0.0",
            "R8LifecycleFixture.SeededConfigProbeMod");

        try
        {
            var autoTrace = new List<string>();
            await ModTestHost.RunAsync(
                host =>
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(host.Mods.TryGetInfo("acme.default.autoload", out var info), Is.True);
                        Assert.That(info?.State, Is.EqualTo(ModState.Active));
                        Assert.That(autoTrace, Is.EqualTo(new[] { "init:acme.default.autoload:1.0.0" }));
                    }

                    return Task.CompletedTask;
                },
                new ModTestHostOptions
                {
                    DevModPaths = [autoloadDir],
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(autoTrace)
                });

            var deferredTrace = new List<string>();
            await ModTestHost.RunAsync(
                async host =>
                {
                    Assert.That(host.Mods.TryGetInfo("acme.seed", out _), Is.False);
                    Assert.That(host.StagedModPaths, Is.EqualTo(new[] { seedDir }));

                    var dataDir = host.GetModDataDirectory("acme.seed");
                    File.WriteAllText(Path.Combine(dataDir, "seed.txt"), "pre-seeded");

                    var imported = await host.ModManager.ImportDirectoryAsync(host.StagedModPaths[0]);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(imported.Status, Is.EqualTo(ModOperationStatus.Applied), imported.Message);
                        Assert.That(host.Mods.TryGetInfo("acme.seed", out var info), Is.True);
                        Assert.That(info?.State, Is.EqualTo(ModState.Active));
                        Assert.That(deferredTrace, Is.EqualTo(new[] { "seed:pre-seeded" }));
                    }
                },
                new ModTestHostOptions
                {
                    DevModPaths = [seedDir],
                    ShouldAutoLoadDevModPaths = false,
                    IsOnlyDevMods = true,
                    ShouldRegisterCoreServices = false,
                    TestAssembly = typeof(EverywhereModTestingTests).Assembly,
                    ConfigureServices = services => services.AddSingleton<IList<string>>(deferredTrace)
                });
        }
        finally
        {
            TryDeleteDirectory(autoloadDir);
            TryDeleteDirectory(seedDir);
        }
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
