using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Verifies multi-platform package merging through the real SDK CLI and host loading path.
/// </summary>
public sealed class ModMergerTests
{
    private string _root = "";
    private string _repository = "";
    private string _configuration = "";

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "Everywhere.Modding.Merge.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new AssertionException("Cannot identify the test build configuration.");
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory.FullName, "Everywhere.slnx")))
        {
            directory = directory.Parent ?? throw new AssertionException("Cannot locate the repository.");
        }

        _repository = directory.FullName;
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task Merge_PlatformPackages_ProducesDeterministicMultiVariantPackageAndLoadsInModEngine()
    {
        var currentRid = RuntimeInformation.RuntimeIdentifier;
        var currentPlatform = currentRid == "win-x64" ? "win-x64" : currentRid;
        var secondaryPlatform = currentPlatform == "win-x64" ? "linux-x64" : "win-x64";

        var firstZip = await CreatePlatformZipAsync(
            "input-first",
            currentPlatform,
            nativeFileContent: "native-current",
            extraManagedContent: null);
        var secondZip = await CreatePlatformZipAsync(
            "input-second",
            secondaryPlatform,
            nativeFileContent: "native-secondary",
            extraManagedContent: "foreign-managed-dll");

        var mergedZipA = Path.Combine(_root, "out-a", "fixture.merged-1.0.0.zip");
        var mergedZipB = Path.Combine(_root, "out-b", "fixture.merged-1.0.0.zip");

        var mergeA = await RunSdkAsync("merge", mergedZipA, firstZip, secondZip);
        Assert.That(mergeA.ExitCode, Is.Zero, mergeA.Output);
        var mergeB = await RunSdkAsync("merge", mergedZipB, secondZip, firstZip);
        Assert.That(mergeB.ExitCode, Is.Zero, mergeB.Output);

        using (var resultDoc = JsonDocument.Parse(mergeA.StdOut.Trim()))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(resultDoc.RootElement.GetProperty("code").GetString(), Is.EqualTo("PackageCreated"));
                Assert.That(resultDoc.RootElement.GetProperty("path").GetString(), Is.EqualTo(mergedZipA));
            }
        }

        // Different input ordering must produce byte-for-byte identical archives.
        var hashA = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(mergedZipA)));
        var hashB = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(mergedZipB)));
        Assert.That(hashA, Is.EqualTo(hashB));

        var unpacked = Path.Combine(_root, "unpacked-merged");
        await ZipFile.ExtractToDirectoryAsync(mergedZipA, unpacked);
        var manifest = ModManifestFile.Read(unpacked);

        Assert.That(manifest.Entry, Is.TypeOf<PlatformModEntry>());
        var platformEntry = (PlatformModEntry)manifest.Entry;
        Assert.That(platformEntry.Variants.Select(v => v.Platform), Is.EqualTo(new[] { currentPlatform, secondaryPlatform }.Order(StringComparer.Ordinal)));

        var selectedCurrent = ModPlatformSelector.Select(manifest, currentRid);
        var selectedSecondary = ModPlatformSelector.Select(manifest, secondaryPlatform);
        Assert.That(selectedCurrent, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(selectedCurrent!.Assembly, Is.EqualTo($"platforms/{currentPlatform}/ModFixture.B.dll"));
            Assert.That(selectedCurrent.Assemblies, Does.Contain($"platforms/{currentPlatform}/fr/ModFixture.B.resources.dll"));
            Assert.That(File.Exists(Path.Combine(unpacked, "platforms", currentPlatform, "ModFixture.B.deps.json")), Is.True);
            Assert.That(selectedSecondary, Is.Not.Null);
            Assert.That(selectedSecondary!.Assembly, Is.EqualTo($"platforms/{secondaryPlatform}/ModFixture.B.dll"));
            Assert.That(File.Exists(Path.Combine(unpacked, "runtimes", currentPlatform, "native", "fixture_native.bin")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "runtimes", secondaryPlatform, "native", "fixture_native.bin")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "README.md")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "LICENSE")), Is.True);
        }

        // Verify the merged package also passes index generation and loads in ModEngine.
        var indexSpecPath = Path.Combine(_root, "index-spec.json");
        var indexPath = Path.Combine(_root, "repo", "index.json");
        await File.WriteAllTextAsync(
            indexSpecPath,
            $$"""
              {
                "format": 1,
                "id": "merge-test",
                "title": { "en": "Merge Test" },
                "layout": "directory",
                "packages": [
                  { "path": "{{mergedZipA.Replace("\\", "\\\\")}}" }
                ]
              }
              """);
        var indexResult = await RunSdkAsync("build-index", indexSpecPath, indexPath);
        Assert.That(indexResult.ExitCode, Is.Zero, indexResult.Output);

        var events = new List<string>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Action<string>>(_ => message => events.Add(message));
        services.AddTransient(_ => "resources");
        services.AddSingleton(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        services.AddSingleton<Action<object>>(_ => _ => { });
        await using var container = new HostServiceContainer(services);
        var engine = new ModEngine(
            new HostAssemblyCatalog([typeof(ILogger<>).Assembly.Location]),
            container,
            new ModEngineOptions
            {
                CallbackTimeout = TimeSpan.FromMilliseconds(300),
                CollectionAttempts = 12,
                CollectionDelay = TimeSpan.FromMilliseconds(10)
            });

        var applyResult = await engine.ApplyAsync(
        [
            new ModDefinition(
                new ModInstallation
                {
                    InstallationId = "merged-1",
                    Directory = unpacked,
                    Manifest = manifest
                },
                Path.Combine(_root, "mod-data", manifest.Id),
                currentRid,
                "1.0.0",
                "1.0.0",
                "net11.0")
        ]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applyResult.Status, Is.EqualTo(ModApplyStatus.Applied), string.Join(Environment.NewLine, applyResult.Diagnostics));
            Assert.That(engine.Mods.Single().State, Is.EqualTo(ModState.Active));
            Assert.That(events, Does.Contain("resource:French"));
            Assert.That(events, Does.Contain("resource:Neutral"));
        }

        await engine.ApplyAsync([]);
    }

    [Test]
    public async Task Merge_SinglePlatformPackage_NormalizesIdempotently()
    {
        var singleZip = await CreatePlatformZipAsync("single", "win-x64", "win-native", extraManagedContent: null);
        var mergedZip = Path.Combine(_root, "single-merged.zip");

        var result = await RunSdkAsync("merge", mergedZip, singleZip);
        Assert.That(result.ExitCode, Is.Zero, result.Output);

        var unpacked = Path.Combine(_root, "unpacked-single");
        await ZipFile.ExtractToDirectoryAsync(mergedZip, unpacked);
        var manifest = ModManifestFile.Read(unpacked);
        var variant = ((PlatformModEntry)manifest.Entry).Variants.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(variant.Platform, Is.EqualTo("win-x64"));
            Assert.That(variant.Assembly, Is.EqualTo("platforms/win-x64/ModFixture.B.dll"));
            Assert.That(File.Exists(Path.Combine(unpacked, "platforms", "win-x64", "ModFixture.B.dll")), Is.True);
        }
    }

    [Test]
    public async Task Merge_AlreadyMergedPackageWithNewPlatform_DoesNotDoublePrefix()
    {
        var winZip = await CreatePlatformZipAsync("win", "win-x64", "win-native", extraManagedContent: null);
        var macZip = await CreatePlatformZipAsync("mac", "osx-arm64", "mac-native", extraManagedContent: null);
        var linuxZip = await CreatePlatformZipAsync("linux", "linux-x64", "linux-native", extraManagedContent: null);

        var partialMerged = Path.Combine(_root, "partial.zip");
        var fullMerged = Path.Combine(_root, "full.zip");

        Assert.That((await RunSdkAsync("merge", partialMerged, winZip, macZip)).ExitCode, Is.Zero);
        var secondMerge = await RunSdkAsync("merge", fullMerged, partialMerged, linuxZip);
        Assert.That(secondMerge.ExitCode, Is.Zero, secondMerge.Output);

        var unpacked = Path.Combine(_root, "unpacked-incremental");
        await ZipFile.ExtractToDirectoryAsync(fullMerged, unpacked);
        var manifest = ModManifestFile.Read(unpacked);
        var variants = ((PlatformModEntry)manifest.Entry).Variants;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variants.Select(v => v.Platform), Is.EqualTo(new[] { "linux-x64", "osx-arm64", "win-x64" }));
            Assert.That(
                variants.Select(v => v.Assembly),
                Is.EqualTo(new[]
                {
                    "platforms/linux-x64/ModFixture.B.dll",
                    "platforms/osx-arm64/ModFixture.B.dll",
                    "platforms/win-x64/ModFixture.B.dll"
                }));
            Assert.That(Directory.Exists(Path.Combine(unpacked, "platforms", "win-x64", "platforms")), Is.False);
        }
    }

    [Test]
    public async Task Merge_ConflictingMetadataOrDuplicatePlatform_FailsWithValidationCode()
    {
        var winA = await CreatePlatformZipAsync("win-a", "win-x64", "native-a", extraManagedContent: null);
        var winB = await CreatePlatformZipAsync("win-b", "win-x64", "native-b", extraManagedContent: null);
        var linuxOtherAuthor = await CreatePlatformZipAsync("linux-other", "linux-x64", "native-l", extraManagedContent: null, author: "Other Author");

        var duplicateOut = Path.Combine(_root, "dup.zip");
        var duplicateResult = await RunSdkAsync("merge", duplicateOut, winA, winB);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(duplicateResult.ExitCode, Is.EqualTo(1));
            Assert.That(duplicateResult.StdErr, Does.Contain("\"DuplicatePlatform\""));
        }

        var conflictOut = Path.Combine(_root, "conflict.zip");
        var conflictResult = await RunSdkAsync("merge", conflictOut, winA, linuxOtherAuthor);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(conflictResult.ExitCode, Is.EqualTo(1));
            Assert.That(conflictResult.StdErr, Does.Contain("\"MetadataConflict\""));
        }
    }

    [Test]
    public async Task Merge_SharedContentAssets_PreservedAtPackageRootAndRejectsConflicts()
    {
        var winZip = await CreatePlatformZipAsync(
            "content-win",
            "win-x64",
            "win-native",
            extraManagedContent: null,
            extraFiles: new Dictionary<string, string> { ["Assets/data.json"] = "{\"ok\":true}" });
        var linuxSame = await CreatePlatformZipAsync(
            "content-linux-same",
            "linux-x64",
            "linux-native",
            extraManagedContent: null,
            extraFiles: new Dictionary<string, string> { ["Assets/data.json"] = "{\"ok\":true}" });
        var linuxDifferent = await CreatePlatformZipAsync(
            "content-linux-diff",
            "linux-x64",
            "linux-native",
            extraManagedContent: null,
            extraFiles: new Dictionary<string, string> { ["Assets/data.json"] = "{\"ok\":false}" });

        var mergedOut = Path.Combine(_root, "content-merged.zip");
        var okResult = await RunSdkAsync("merge", mergedOut, winZip, linuxSame);
        Assert.That(okResult.ExitCode, Is.Zero, okResult.Output);

        var unpacked = Path.Combine(_root, "unpacked-content");
        await ZipFile.ExtractToDirectoryAsync(mergedOut, unpacked);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(unpacked, "Assets", "data.json")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "platforms", "win-x64", "Assets", "data.json")), Is.False);
            Assert.That(File.Exists(Path.Combine(unpacked, "platforms", "linux-x64", "Assets", "data.json")), Is.False);
        }

        var conflictOut = Path.Combine(_root, "content-conflict.zip");
        var conflictResult = await RunSdkAsync("merge", conflictOut, winZip, linuxDifferent);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(conflictResult.ExitCode, Is.EqualTo(1));
            Assert.That(conflictResult.StdErr, Does.Contain("\"PackagePathConflict\""));
        }
    }

    [Test]
    public async Task Merge_CustomLayoutMultiVariantPackage_PreservesDeclaredVariantPaths()
    {
        var customStage = Path.Combine(_root, "custom-multi-stage");
        Directory.CreateDirectory(Path.Combine(customStage, "custom", "win"));
        Directory.CreateDirectory(Path.Combine(customStage, "custom", "mac"));
        var fixturesDirectory = Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures");
        File.Copy(Path.Combine(fixturesDirectory, "ModFixture.B.dll"), Path.Combine(customStage, "custom", "win", "ModFixture.B.dll"));
        File.Copy(Path.Combine(fixturesDirectory, "ModFixture.B.dll"), Path.Combine(customStage, "custom", "mac", "ModFixture.B.dll"));
        await File.WriteAllTextAsync(Path.Combine(customStage, "README.md"), "# Merged Mod");
        await File.WriteAllTextAsync(Path.Combine(customStage, "LICENSE"), "MIT");

        var multiManifest = new ModManifest
        {
            Id = "fixture.merged",
            Version = "1.0.0",
            Author = "Sylinko Inc.",
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Merged Fixture" },
            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "README.md" },
            License = new ModLicense { Spdx = "MIT", File = "LICENSE" },
            Entry = new PlatformModEntry
            {
                Variants =
                [
                    new ModPlatformVariant
                    {
                        Platform = "win-x64",
                        Assembly = "custom/win/ModFixture.B.dll",
                        Type = "ModFixture.Entry",
                        Framework = "net11.0",
                        ModApiVersion = "[1.0,2.0)",
                        Assemblies = ["custom/win/ModFixture.B.dll"]
                    },
                    new ModPlatformVariant
                    {
                        Platform = "osx-arm64",
                        Assembly = "custom/mac/ModFixture.B.dll",
                        Type = "ModFixture.Entry",
                        Framework = "net11.0",
                        ModApiVersion = "[1.0,2.0)",
                        Assemblies = ["custom/mac/ModFixture.B.dll"]
                    }
                ]
            }
        };
        ModManifestFile.Write(customStage, multiManifest);

        var linuxZip = await CreatePlatformZipAsync("custom-linux", "linux-x64", "linux-native", extraManagedContent: null);
        var mergedOut = Path.Combine(_root, "custom-merged.zip");
        var result = await RunSdkAsync("merge", mergedOut, customStage, linuxZip);
        Assert.That(result.ExitCode, Is.Zero, result.Output);

        var unpacked = Path.Combine(_root, "unpacked-custom");
        await ZipFile.ExtractToDirectoryAsync(mergedOut, unpacked);
        var manifest = ModManifestFile.Read(unpacked);
        var variants = ((PlatformModEntry)manifest.Entry).Variants;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variants.Select(v => v.Platform), Is.EqualTo(new[] { "linux-x64", "osx-arm64", "win-x64" }));
            Assert.That(
                variants.Select(v => v.Assembly),
                Is.EqualTo(new[]
                {
                    "platforms/linux-x64/ModFixture.B.dll",
                    "custom/mac/ModFixture.B.dll",
                    "custom/win/ModFixture.B.dll"
                }));
            Assert.That(File.Exists(Path.Combine(unpacked, "custom", "win", "ModFixture.B.dll")), Is.True);
            Assert.That(File.Exists(Path.Combine(unpacked, "custom", "mac", "ModFixture.B.dll")), Is.True);
        }
    }

    [Test]
    public async Task Merge_ArchiveWithDuplicateEntryOrBackslashPath_FailsValidation()
    {
        var validZip = await CreatePlatformZipAsync("dup-base", "win-x64", "native", extraManagedContent: null);
        var linuxZip = await CreatePlatformZipAsync("dup-linux", "linux-x64", "native", extraManagedContent: null);

        var duplicateZip = Path.Combine(_root, "duplicate-entry.zip");
        File.Copy(validZip, duplicateZip);
        using (var archive = ZipFile.Open(duplicateZip, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("README.md");
            using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("duplicate");
        }

        var duplicateResult = await RunSdkAsync("merge", Path.Combine(_root, "out-dup.zip"), duplicateZip, linuxZip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(duplicateResult.ExitCode, Is.EqualTo(1));
            Assert.That(duplicateResult.StdErr, Does.Contain("\"DuplicatePackagePath\""));
        }

        var backslashZip = Path.Combine(_root, "backslash-entry.zip");
        File.Copy(validZip, backslashZip);
        using (var archive = ZipFile.Open(backslashZip, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("Assets\\bad.txt");
            using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("invalid");
        }

        var backslashResult = await RunSdkAsync("merge", Path.Combine(_root, "out-bs.zip"), backslashZip, linuxZip);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(backslashResult.ExitCode, Is.EqualTo(1));
            Assert.That(backslashResult.StdErr, Does.Contain("\"InvalidPackagePath\""));
        }
    }

    private async Task<string> CreatePlatformZipAsync(
        string name,
        string platform,
        string nativeFileContent,
        string? extraManagedContent,
        string author = "Sylinko Inc.",
        IReadOnlyDictionary<string, string>? extraFiles = null
    )
    {
        var staging = Path.Combine(_root, "stage-" + name);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(Path.Combine(staging, "fr"));
        Directory.CreateDirectory(Path.Combine(staging, "runtimes", platform, "native"));

        var fixturesDirectory = Path.Combine(TestContext.CurrentContext.TestDirectory, "fixtures");
        var entryPath = Path.Combine(staging, "ModFixture.B.dll");
        if (extraManagedContent is null)
        {
            File.Copy(Path.Combine(fixturesDirectory, "ModFixture.B.dll"), entryPath);
        }
        else
        {
            await File.WriteAllTextAsync(entryPath, extraManagedContent);
        }

        await File.WriteAllTextAsync(Path.Combine(staging, "ModFixture.B.deps.json"), "{}");
        File.Copy(
            Path.Combine(fixturesDirectory, "ModFixture.B.resources.dll"),
            Path.Combine(staging, "fr", "ModFixture.B.resources.dll"));
        await File.WriteAllTextAsync(Path.Combine(staging, "README.md"), "# Merged Mod");
        await File.WriteAllTextAsync(Path.Combine(staging, "LICENSE"), "MIT");
        await File.WriteAllTextAsync(
            Path.Combine(staging, "runtimes", platform, "native", "fixture_native.bin"),
            nativeFileContent);
        if (extraFiles is not null)
        {
            foreach (var (relativePath, content) in extraFiles)
            {
                var fullPath = Path.Combine(staging, relativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllTextAsync(fullPath, content);
            }
        }

        var manifest = new ModManifest
        {
            Id = "fixture.merged",
            Version = "1.0.0",
            Author = author,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Merged Fixture"
            },
            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "README.md"
            },
            License = new ModLicense
            {
                Spdx = "MIT",
                File = "LICENSE"
            },
            Entry = new PlatformModEntry
            {
                Variants =
                [
                    new ModPlatformVariant
                    {
                        Platform = platform,
                        Assembly = "ModFixture.B.dll",
                        Type = "ModFixture.Entry",
                        Framework = "net11.0",
                        ModApiVersion = "[1.0,2.0)",
                        Assemblies = ["ModFixture.B.dll", "fr/ModFixture.B.resources.dll"]
                    }
                ]
            }
        };
        ModManifestFile.Write(staging, manifest);

        var zipPath = Path.Combine(_root, $"fixture.merged-1.0.0-{name}.zip");
        ZipFile.CreateFromDirectory(staging, zipPath);
        return zipPath;
    }

    private async Task<(int ExitCode, string StdOut, string StdErr, string Output)> RunSdkAsync(params string[] arguments)
    {
        var sdkDll = Path.Combine(_repository, "src", "Everywhere.Modding.Sdk", "bin", _configuration, "net11.0", "Everywhere.Modding.Sdk.dll");
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(sdkDll);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new AssertionException("Failed to start Everywhere.Modding.Sdk.");
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;
        return (process.ExitCode, stdOut, stdErr, stdOut + Environment.NewLine + stdErr);
    }
}
