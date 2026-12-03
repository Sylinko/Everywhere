using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Minimal integration smoke test verifying that packed <c>Everywhere.Modding.Testing</c> and
/// <c>Everywhere.Modding.Testing.NUnit</c> packages restore, bootstrap, and load a sample mod
/// against a built standalone platform host.
/// </summary>
[Explicit("Packs Everywhere.Modding.Testing(.NUnit) and runs dotnet test against a built platform host.")]
[Category("ModTestingIntegration")]
[NonParallelizable]
public sealed class ModTestingInstalledHostSmokeTests
{
    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task DotnetTest_InstalledHost_PacksTestingPackagesAndLoadsSampleMod()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var sdkOutputDir = LocateSdkOutputDirectory(repoRoot, configuration);
        var hostTarget = LocateInstalledHostTarget(repoRoot, configuration);
        Assert.That(sdkOutputDir, Is.Not.Null, "Everywhere.Modding.Sdk must be built before running installed-host smoke tests.");
        Assert.That(hostTarget, Is.Not.Null, "Everywhere platform host must be built before running installed-host smoke tests.");

        var rootDir = Path.Combine(
            repoRoot,
            "tests",
            "Everywhere.Core.Tests",
            "obj",
            "mod-testing-smoke",
            Guid.NewGuid().ToString("N"));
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

            var testProjectPath = CreateOfflineInstalledHostProject(
                rootDir,
                repoRoot,
                sdkOutputDir!,
                hostTarget!,
                Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "Everywhere.Mods.Sample.csproj"),
                localFeedDir,
                testPackageVersion,
                isolatedNuGetCache);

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
                    "--logger",
                    "console;verbosity=normal"
                ]);
            Assert.That(testResult.ExitCode, Is.EqualTo(0), testResult.CombinedOutput);
            Assert.That(testResult.CombinedOutput, Does.Contain("Passed SampleMod_LoadsInInstalledHostAndRendersUI"));
        }
        finally
        {
            TryDeleteDirectory(rootDir);
        }
    }

    private static string CreateOfflineInstalledHostProject(
        string rootDir,
        string repoRoot,
        string sdkOutputDir,
        string hostTarget,
        string testedModProject,
        string testingFeedDirectory,
        string testingPackageVersion,
        string restorePackagesPath
    )
    {
        var globalPackagesPath = ResolveGlobalNuGetPackagesDirectory(repoRoot);
        var packageVersions = ReadPackageVersions(Path.Combine(repoRoot, "Directory.Packages.props"));

        File.WriteAllText(
            Path.Combine(rootDir, "nuget.config"),
            $"""
             <?xml version="1.0" encoding="utf-8"?>
             <configuration>
               <packageSources>
                 <clear />
                 <add key="local-nuget-cache" value="{SecurityEscapeXml(globalPackagesPath)}" />
                 <add key="local-testing-feed" value="{SecurityEscapeXml(testingFeedDirectory)}" />
               </packageSources>
             </configuration>
             """,
            Encoding.UTF8);

        // Isolate the temp test project from the repository's central Directory.Build.* and Directory.Packages.props.
        File.WriteAllText(
            Path.Combine(rootDir, "Directory.Build.props"),
            $"<Project><PropertyGroup><RestorePackagesPath>{SecurityEscapeXml(restorePackagesPath)}</RestorePackagesPath></PropertyGroup></Project>\n",
            Encoding.UTF8);
        File.WriteAllText(Path.Combine(rootDir, "Directory.Build.targets"), "<Project />\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(rootDir, "Directory.Packages.props"), "<Project />\n", Encoding.UTF8);

        var sdkRoot = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "Sdk");
        var linuxNativeRef = OperatingSystem.IsLinux()
            ? $"""
                   <PackageReference Include="SkiaSharp.NativeAssets.Linux" Version="{SecurityEscapeXml(packageVersions["SkiaSharp.NativeAssets.Linux"])}" />
               """
            : string.Empty;

        var csprojPath = Path.Combine(rootDir, "SampleMod.InstalledHost.SmokeTests.csproj");
        File.WriteAllText(
            csprojPath,
            $"""
             <Project>
               <PropertyGroup>
                 <TargetFramework>net11.0</TargetFramework>
                 <ImplicitUsings>enable</ImplicitUsings>
                 <Nullable>enable</Nullable>
                 <EverywhereModRole>Test</EverywhereModRole>
                 <EverywhereHost>{SecurityEscapeXml(hostTarget)}</EverywhereHost>
                 <EverywhereTestedMod>{SecurityEscapeXml(testedModProject)}</EverywhereTestedMod>
                 <EverywhereModToolsDirectory>{SecurityEscapeXml(sdkOutputDir)}</EverywhereModToolsDirectory>
               </PropertyGroup>

               <Import Project="{SecurityEscapeXml(Path.Combine(sdkRoot, "Sdk.props"))}" />

               <ItemGroup>
                 <PackageReference Include="Microsoft.NET.Test.Sdk" Version="{SecurityEscapeXml(packageVersions["Microsoft.NET.Test.Sdk"])}" />
                 <PackageReference Include="NUnit" Version="{SecurityEscapeXml(packageVersions["NUnit"])}" />
                 <PackageReference Include="NUnit3TestAdapter" Version="{SecurityEscapeXml(packageVersions["NUnit3TestAdapter"])}" />
                 <PackageReference Include="Everywhere.Modding.Testing.NUnit" Version="{SecurityEscapeXml(testingPackageVersion)}" />
                 {linuxNativeRef}
               </ItemGroup>

               <Import Project="{SecurityEscapeXml(Path.Combine(sdkRoot, "Sdk.targets"))}" />
             </Project>
             """,
            Encoding.UTF8);

        File.WriteAllText(
            Path.Combine(rootDir, "SampleModSmokeTests.cs"),
            """
            using System;
            using System.IO;
            using System.Threading.Tasks;
            using Avalonia;
            using Avalonia.Controls;
            using Everywhere.Modding.Abstractions;
            using Everywhere.Modding.Testing;
            using NUnit.Framework;

            namespace SampleMod.InstalledHost.SmokeTests;

            public sealed class SampleModSmokeTests
            {
                [EverywhereModTest]
                public async Task SampleMod_LoadsInInstalledHostAndRendersUI()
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
                        var textBlock = new TextBlock { Text = "Installed Host Smoke Test" };
                        textBlock.Measure(new Size(320, 80));
                        return textBlock.DesiredSize;
                    });
                    Assert.That(desiredSize.Width, Is.GreaterThan(0));
                    Assert.That(desiredSize.Height, Is.GreaterThan(0));
                }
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

    private static string DetectBuildConfiguration() =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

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
            // Ignore best-effort temp cleanup failures on Windows.
        }
    }

    private sealed record ProcessOutput(int ExitCode, string CombinedOutput);
}
