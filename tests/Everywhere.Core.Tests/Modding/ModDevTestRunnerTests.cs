using System.Diagnostics;
using System.Text;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.DevHost;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Covers filter parsing, lightweight assertion helpers, and full offline <c>dotnet test</c>
/// execution of an SDK mod test project inside an isolated headless <c>Everywhere.exe</c> host.
/// </summary>
public sealed class ModDevTestRunnerTests
{
    [Test]
    public void MatchesFilter_EvaluatesSubstringsExactPropertiesOrAndAndNegation()
    {
        const string Fqn = "SampleMod.Tests.NavigationTests.OpensPageOnUIThread";
        const string Display = "Opens sample navigation page";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, null), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "   "), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "OpensPage"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "sample navigation"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "FullyQualifiedName~NavigationTests"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, $"FullyQualifiedName={Fqn}"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "FullyQualifiedName=OpensPageOnUIThread"), Is.False);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "Name=OpensPageOnUIThread"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "Name~UIThread"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "ClassName=NavigationTests"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "ClassName=SampleMod.Tests.NavigationTests"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "Name=Other|Name=OpensPageOnUIThread"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "ClassName=NavigationTests&!Name=Other"), Is.True);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "ClassName=NavigationTests&!Name~OpensPage"), Is.False);
            Assert.That(ModDevTestRunner.MatchesFilter(Fqn, Display, "name=\"openspageonuithread\""), Is.True);
        }
    }

    [Test]
    public async Task ModDevAssert_ValidatesPassAndFailureContracts()
    {
        ModDevAssert.True(true);
        ModDevAssert.False(false);
        ModDevAssert.Equal(42, 42);
        ModDevAssert.NotEqual("a", "b");
        ModDevAssert.Null(null);
        ModDevAssert.NotNull("value");
        ModDevAssert.Contains("world", "hello world");
        ModDevAssert.Throws<InvalidOperationException>(() => throw new InvalidOperationException("boom"));
        await ModDevAssert.ThrowsAsync<ArgumentException>(static () => Task.FromException(new ArgumentException("bad")));

        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.True(false));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.False(true));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.Equal(1, 2));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.NotEqual(5, 5));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.Null("not-null"));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.NotNull(null));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.Contains("missing", "actual"));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.Throws<InvalidOperationException>(static () => { }));
            Assert.Throws<ModDevAssertionException>(() => ModDevAssert.Throws<InvalidOperationException>(
                static () => throw new ArgumentException("wrong type")));
        }

        await Assert.ThrowsAsync<ModDevAssertionException>(() => ModDevAssert.ThrowsAsync<InvalidOperationException>(
            static () => Task.CompletedTask));
    }

    [Test]
    [Platform("Win,Linux,MacOsX")]
    public async Task DotNetTest_ModTestProject_DiscoversFiltersRunsHeadlessUIAndPropagatesFailures()
    {
        var repoRoot = FindRepositoryRoot();
        var configuration = DetectBuildConfiguration();
        var hostExe = LocateHostExecutable(repoRoot, configuration);
        var sdkToolsDir = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "bin", configuration, "net11.0");
        var sdkPropsPath = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "Sdk", "Sdk.props");
        var sdkTargetsPath = Path.Combine(repoRoot, "src", "Everywhere.Modding.Sdk", "Sdk", "Sdk.targets");
        var sampleModCsproj = Path.Combine(repoRoot, "mods", "samples", "Everywhere.Mods.Sample", "Everywhere.Mods.Sample.csproj");

        if (hostExe is null ||
            ResolveHostDirectoryForTest(hostExe) is not { } hostDir ||
            !File.Exists(Path.Combine(sdkToolsDir, "Everywhere.Modding.Sdk.dll")))
        {
            Assert.Fail("Everywhere host and Everywhere.Modding.Sdk must be built before running the end-to-end mod test runner.");
            return;
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "Everywhere.ModTestE2E", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var projectPath = Path.Combine(tempRoot, "SampleMod.Tests.csproj");
            await File.WriteAllTextAsync(
                projectPath,
                $"""
                 <Project>
                   <Import Project="{sdkPropsPath}" />

                   <PropertyGroup>
                     <TargetFramework>net11.0</TargetFramework>
                     <EverywhereModRole>Test</EverywhereModRole>
                     <EverywhereEnableBundledAvalonia>false</EverywhereEnableBundledAvalonia>
                     <EverywhereEnableBundledMvvmGenerator>false</EverywhereEnableBundledMvvmGenerator>
                     <EverywhereEnableBundledEverywhereGenerators>false</EverywhereEnableBundledEverywhereGenerators>
                     <EverywhereEnableI18N>false</EverywhereEnableI18N>
                     <EverywhereModToolsDirectory>{sdkToolsDir}</EverywhereModToolsDirectory>
                     <EverywhereHost>{hostDir}</EverywhereHost>
                     <EverywhereTestedMod>{sampleModCsproj}</EverywhereTestedMod>
                   </PropertyGroup>

                   <Import Project="{sdkTargetsPath}" />
                 </Project>
                 """,
                Encoding.UTF8);

            await File.WriteAllTextAsync(
                Path.Combine(tempRoot, "SampleModTests.cs"),
                """
                using Avalonia;
                using Avalonia.Controls;
                using Avalonia.Threading;
                using Everywhere.Modding.Abstractions;

                namespace SampleMod.Tests;

                public sealed class SampleModTests
                {
                    [ModDevTest(RunOnUIThread = true)]
                    public void SampleMod_IsActiveAndRendersUIOnHeadlessThread(IModDevTestContext context)
                    {
                        ModDevAssert.True(context.IsHeadless, "Expected headless dev host mode.");
                        ModDevAssert.True(
                            context.Mods.IsAvailable("everywhere.sample.navigation"),
                            "Expected packed Everywhere.Mods.Sample to be active inside the isolated dev host.");

                        var badge = new Border
                        {
                            Padding = new Thickness(8, 4),
                            Child = new TextBlock { Text = "Mod UI check" }
                        };
                        badge.Measure(new Size(300, 100));
                        ModDevAssert.True(badge.DesiredSize.Width > 0 && badge.DesiredSize.Height > 0);
                    }

                    [ModDevTest(Skip = "Intentional skip verification")]
                    public void SkippedVerificationTest()
                    {
                        ModDevAssert.Fail("Skipped test should not execute.");
                    }

                    [ModDevTest]
                    public void IntentionalFailure()
                    {
                        ModDevAssert.Equal(1, 2);
                    }

                    [ModDevTest]
                    public void UnhandledUIDispatcherFailure()
                    {
                        Dispatcher.UIThread.Post(() => throw new InvalidOperationException("posted-ui-boom"));
                    }

                    [ModDevTest]
                    public Task SlowTimeoutTest() => Task.Delay(TimeSpan.FromSeconds(30));
                }
                """,
                Encoding.UTF8);

            var listResult = await RunDotNetTestAsync(projectPath, "-t");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(listResult.ExitCode, Is.EqualTo(0), listResult.CombinedOutput);
                Assert.That(listResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.SampleMod_IsActiveAndRendersUIOnHeadlessThread"));
                Assert.That(listResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.SkippedVerificationTest"));
                Assert.That(listResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.IntentionalFailure"));
                Assert.That(listResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.UnhandledUIDispatcherFailure"));
                Assert.That(listResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.SlowTimeoutTest"));
            }

            var filteredListResult = await RunDotNetTestAsync(projectPath, "--no-build", "-t", "--filter", "Name=IntentionalFailure");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(filteredListResult.ExitCode, Is.EqualTo(0), filteredListResult.CombinedOutput);
                Assert.That(filteredListResult.CombinedOutput, Does.Contain("SampleMod.Tests.SampleModTests.IntentionalFailure"));
                Assert.That(filteredListResult.CombinedOutput, Does.Not.Contain("SkippedVerificationTest"));
            }

            var filteredResult = await RunDotNetTestAsync(
                projectPath,
                "--filter",
                "FullyQualifiedName~SampleMod_IsActiveAndRendersUIOnHeadlessThread|Name=SkippedVerificationTest");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(filteredResult.ExitCode, Is.EqualTo(0), filteredResult.CombinedOutput);
                Assert.That(filteredResult.CombinedOutput, Does.Contain("Passed: 1").And.Contain("Failed: 0").And.Contain("Skipped: 1"));
            }

            var noBuildResult = await RunDotNetTestAsync(
                projectPath,
                "--no-build",
                "--filter",
                "Name=SampleMod_IsActiveAndRendersUIOnHeadlessThread");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(noBuildResult.ExitCode, Is.EqualTo(0), noBuildResult.CombinedOutput);
                Assert.That(noBuildResult.CombinedOutput, Does.Contain("Passed: 1").And.Contain("Failed: 0"));
            }

            var failureResult = await RunDotNetTestAsync(projectPath, "--no-build", "--filter", "Name=IntentionalFailure");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failureResult.ExitCode, Is.Not.EqualTo(0), failureResult.CombinedOutput);
                Assert.That(failureResult.CombinedOutput, Does.Contain("Failed").And.Contain("Expected <1>, but was <2>."));
            }

            var uiExceptionResult = await RunDotNetTestAsync(
                projectPath,
                "--no-build",
                "--filter",
                "Name=UnhandledUIDispatcherFailure");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(uiExceptionResult.ExitCode, Is.Not.EqualTo(0), uiExceptionResult.CombinedOutput);
                Assert.That(uiExceptionResult.CombinedOutput, Does.Contain("Failed").And.Contain("posted-ui-boom"));
            }

            var noMatchResult = await RunDotNetTestAsync(projectPath, "--no-build", "--filter", "DoesNotExist");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(noMatchResult.ExitCode, Is.Not.EqualTo(0), noMatchResult.CombinedOutput);
                Assert.That(noMatchResult.CombinedOutput, Does.Contain("No tests matched"));
            }

            var missingDevModPath = Path.Combine(tempRoot, "missing-dev-mod.zip");
            var missingDevModResult = await RunDotNetTestAsync(
                projectPath,
                "--no-build",
                $"-p:EverywhereTestDevMod={missingDevModPath}",
                "--filter",
                "Name=SampleMod_IsActiveAndRendersUIOnHeadlessThread");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(missingDevModResult.ExitCode, Is.Not.EqualTo(0), missingDevModResult.CombinedOutput);
                Assert.That(missingDevModResult.CombinedOutput, Does.Contain("DevModNotFound"));
                Assert.That(missingDevModResult.CombinedOutput, Does.Not.Contain("Passed SampleMod_IsActiveAndRendersUIOnHeadlessThread"));
            }

            var timeoutResult = await RunDotNetTestAsync(
                projectPath,
                "--no-build",
                "-p:EverywhereTestTimeoutSeconds=2",
                "--filter",
                "Name=SlowTimeoutTest");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(timeoutResult.ExitCode, Is.Not.EqualTo(0), timeoutResult.CombinedOutput);
                Assert.That(timeoutResult.CombinedOutput, Does.Contain("timed out"));
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static async Task<(int ExitCode, string CombinedOutput)> RunDotNetTestAsync(
        string projectPath,
        params string[] extraArguments
    )
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(projectPath) ?? Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("test");
        startInfo.ArgumentList.Add(projectPath);
        foreach (var arg in extraArguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new AssertionException("Failed to start dotnet test.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
        var combined = await stdoutTask + Environment.NewLine + await stderrTask;
        return (process.ExitCode, combined);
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

    private static string? ResolveHostDirectoryForTest(string hostExecutablePath)
    {
        if (OperatingSystem.IsMacOS())
        {
            var macOsDir = Path.GetDirectoryName(hostExecutablePath);
            var contentsDir = macOsDir is null ? null : Path.GetDirectoryName(macOsDir);
            var bundleDir = contentsDir is null ? null : Path.GetDirectoryName(contentsDir);
            if (bundleDir is not null && bundleDir.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                return bundleDir;
            }
        }

        return Path.GetDirectoryName(hostExecutablePath);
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
}
