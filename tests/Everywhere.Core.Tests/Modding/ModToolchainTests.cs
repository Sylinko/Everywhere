using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Everywhere.Common;
using Everywhere.Modding.Toolchain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Verifies <see cref="DotNetSdkRequirement"/>, <see cref="DotNetSdkToolchain"/>, and <see cref="ModProjectBuilder"/> diagnostics.
/// </summary>
public sealed class ModToolchainTests
{
    private string _tempDir = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "Everywhere.Modding.Toolchain.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Test]
    public void DefaultRequirement_MatchesRepositoryGlobalJson()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "global.json")))
        {
            dir = dir.Parent;
        }

        Assert.That(dir, Is.Not.Null, "Could not locate repository global.json.");
        if (dir is null) return;

        var parsed = DotNetSdkRequirement.FromGlobalJson(File.ReadAllText(Path.Combine(dir.FullName, "global.json")));
        Assert.That(DotNetSdkRequirement.Default, Is.EqualTo(parsed));
    }

    [Test]
    public void IsSatisfiedBy_EnforcesRollForwardAndPrereleaseRules()
    {
        var latestPatch = new DotNetSdkRequirement("11.0.100", false, DotNetRollForwardPolicy.LatestPatch);
        Assert.Multiple(() =>
        {
            Assert.That(latestPatch.IsSatisfiedBy("11.0.100"), Is.True);
            Assert.That(latestPatch.IsSatisfiedBy("11.0.105"), Is.True);
            Assert.That(latestPatch.IsSatisfiedBy("11.0.200"), Is.False);
            Assert.That(latestPatch.IsSatisfiedBy("11.0.101-preview.1"), Is.False);
            Assert.That(latestPatch.IsSatisfiedBy("10.0.100"), Is.False);
            Assert.That(latestPatch.IsSatisfiedBy("12.0.100"), Is.False);
        });

        var disable = new DotNetSdkRequirement("11.0.100", false, DotNetRollForwardPolicy.Disable);
        Assert.Multiple(() =>
        {
            Assert.That(disable.IsSatisfiedBy("11.0.100"), Is.True);
            Assert.That(disable.IsSatisfiedBy("11.0.101"), Is.False);
        });

        var latestFeature = new DotNetSdkRequirement("11.0.100", false, DotNetRollForwardPolicy.LatestFeature);
        Assert.That(latestFeature.SelectBestVersion(["11.0.100", "11.0.205", "11.1.100"]), Is.EqualTo("11.0.205"));
    }

    [Test]
    public async Task TryFindLocalSdkAsync_FindsLocalSdkAndHonorsExplicitRootOrder()
    {
        var mockRoot = Path.Combine(_tempDir, "explicit-sdk");
        Directory.CreateDirectory(Path.Combine(mockRoot, "sdk", "11.0.199"));
        var mockExe = Path.Combine(mockRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        await File.WriteAllBytesAsync(mockExe, []);

        var toolchain = CreateToolchain(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var explicitResult = await toolchain.TryFindLocalSdkAsync(
            new DotNetSdkProbeOptions(
                ExplicitDotNetRoot: mockRoot,
                ManagedCacheDirectory: Path.Combine(_tempDir, "empty-cache")));

        Assert.That(explicitResult, Is.Not.Null);
        if (explicitResult is null) return;

        Assert.Multiple(() =>
        {
            Assert.That(explicitResult.Source, Is.EqualTo(DotNetSdkSource.Explicit));
            Assert.That(explicitResult.SdkVersion, Is.EqualTo("11.0.199"));
            Assert.That(explicitResult.DotNetRoot, Is.EqualTo(mockRoot));
        });

        var systemSdk = await toolchain.TryFindLocalSdkAsync(
            new DotNetSdkProbeOptions(ManagedCacheDirectory: Path.Combine(_tempDir, "empty-cache")));
        Assert.That(systemSdk, Is.Not.Null);
        if (systemSdk is null) return;

        Assert.That(DotNetSdkRequirement.Default.IsSatisfiedBy(systemSdk.SdkVersion), Is.True);
    }

    [Test]
    public async Task EnsureSdkAsync_DownloadsVerifiesExtractsAndReusesManagedCache()
    {
        var ext = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        var archiveBytes = OperatingSystem.IsWindows()
            ? CreateSyntheticSdkZip("11.0.109")
            : CreateSyntheticSdkTarGz("11.0.109");
        var sha512 = Convert.ToHexString(SHA512.HashData(archiveBytes));
        var rid = DotNetSdkToolchain.GetCurrentSdkRid();
        var metadataJson = $$"""
            {
              "releases": [
                {
                  "sdks": [
                    {
                      "version": "11.0.109",
                      "files": [
                        {
                          "name": "dotnet-sdk-11.0.109-{{rid}}.{{ext}}",
                          "rid": "{{rid}}",
                          "url": "https://sdk-mirror.test/dotnet-sdk-11.0.109.{{ext}}",
                          "hash": "{{sha512}}"
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var downloadCalls = 0;
        var toolchain = CreateToolchain(request =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("releases.json", StringComparison.Ordinal) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(metadataJson, Encoding.UTF8, "application/json")
                };
            }

            Interlocked.Increment(ref downloadCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes)
            };
        });

        var managedCache = Path.Combine(_tempDir, "managed-cache");
        var explicitEmpty = Path.Combine(_tempDir, "nonexistent");
        var requirement = new DotNetSdkRequirement("11.0.109", false, DotNetRollForwardPolicy.Disable);
        var options = new DotNetSdkProbeOptions(
            ExplicitDotNetRoot: explicitEmpty,
            ManagedCacheDirectory: managedCache,
            Requirement: requirement,
            ReleaseMetadataBaseUri: new Uri("https://sdk-mirror.test/metadata/"));

        var installed = await toolchain.EnsureSdkAsync(options);
        Assert.Multiple(() =>
        {
            Assert.That(installed.Source, Is.EqualTo(DotNetSdkSource.ManagedCache));
            Assert.That(installed.SdkVersion, Is.EqualTo("11.0.109"));
            Assert.That(File.Exists(installed.DotNetExecutablePath), Is.True);
            Assert.That(downloadCalls, Is.EqualTo(1));
        });

        // Second call must reuse cached SDK without hitting the downloader again.
        var cached = await toolchain.EnsureSdkAsync(options);
        Assert.Multiple(() =>
        {
            Assert.That(cached.DotNetRoot, Is.EqualTo(installed.DotNetRoot));
            Assert.That(downloadCalls, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task EnsureSdkAsync_RejectsTamperedArchiveDigest()
    {
        var archiveBytes = OperatingSystem.IsWindows()
            ? CreateSyntheticSdkZip("11.0.109")
            : CreateSyntheticSdkTarGz("11.0.109");
        var wrongHash = Convert.ToHexString(SHA512.HashData("tampered"u8.ToArray()));
        var rid = DotNetSdkToolchain.GetCurrentSdkRid();
        var ext = OperatingSystem.IsWindows() ? "zip" : "tar.gz";

        var metadataJson = $$"""
            {
              "releases": [
                {
                  "sdks": [
                    {
                      "version": "11.0.109",
                      "files": [
                        {
                          "name": "dotnet-sdk-11.0.109-{{rid}}.{{ext}}",
                          "rid": "{{rid}}",
                          "url": "https://sdk-mirror.test/bad-sdk.{{ext}}",
                          "hash": "{{wrongHash}}"
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var toolchain = CreateToolchain(request =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("releases.json", StringComparison.Ordinal) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(metadataJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(archiveBytes)
            };
        });

        var options = new DotNetSdkProbeOptions(
            ManagedCacheDirectory: Path.Combine(_tempDir, "bad-cache"),
            Requirement: new DotNetSdkRequirement("11.0.109", false, DotNetRollForwardPolicy.Disable),
            ReleaseMetadataBaseUri: new Uri("https://sdk-mirror.test/metadata/"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await toolchain.EnsureSdkAsync(options));
        Assert.That(Directory.Exists(Path.Combine(_tempDir, "bad-cache", "11.0.109")), Is.False);
    }

    [Test]
    public void ModProjectBuilder_ParsesSarifAndMsBuildDiagnostics()
    {
        const string sarif = """
            {
              "version": "2.1.0",
              "runs": [
                {
                  "results": [
                    {
                      "ruleId": "CS1002",
                      "level": "error",
                      "message": { "text": "; expected" },
                      "locations": [
                        {
                          "physicalLocation": {
                            "artifactLocation": { "uri": "file:///C:/Mod/Mod.cs" },
                            "region": { "startLine": 12, "startColumn": 28 }
                          }
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var sarifDiags = ModProjectBuilder.ParseSarifDocument(sarif);
        Assert.That(sarifDiags, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(sarifDiags[0].Severity, Is.EqualTo(ModDiagnosticSeverity.Error));
            Assert.That(sarifDiags[0].Code, Is.EqualTo("CS1002"));
            Assert.That(sarifDiags[0].Line, Is.EqualTo(12));
            Assert.That(sarifDiags[0].Column, Is.EqualTo(28));
        });

        var textDiags = ModProjectBuilder.ParseTextDiagnostics("Views/Main.axaml(4,5): error AVLN2000: Unable to resolve control [C:\\Mod\\Mod.csproj]");
        Assert.That(textDiags, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(textDiags[0].Severity, Is.EqualTo(ModDiagnosticSeverity.Error));
            Assert.That(textDiags[0].Code, Is.EqualTo("AVLN2000"));
            Assert.That(textDiags[0].FilePath, Is.EqualTo("Views/Main.axaml"));
            Assert.That(textDiags[0].Line, Is.EqualTo(4));
        });
    }

    private static DotNetSdkToolchain CreateToolchain(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var httpFactory = new StubHttpClientFactory(new StubHttpHandler(handler));
        var downloader = new FileDownloadService(httpFactory, NullLogger<FileDownloadService>.Instance);
        return new DotNetSdkToolchain(downloader, httpFactory, NullLogger<DotNetSdkToolchain>.Instance);
    }

    private static byte[] CreateSyntheticSdkZip(string version)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var exe = zip.CreateEntry(OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            using (var writer = exe.Open())
            {
                writer.Write("stub"u8);
            }

            var sdkMarker = zip.CreateEntry($"sdk/{version}/.version");
            using var markerWriter = sdkMarker.Open();
            markerWriter.Write(Encoding.UTF8.GetBytes(version));
        }

        return ms.ToArray();
    }

    private static byte[] CreateSyntheticSdkTarGz(string version)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            var exeEntry = new PaxTarEntry(TarEntryType.RegularFile, "dotnet")
            {
                DataStream = new MemoryStream("stub"u8.ToArray())
            };
            tar.WriteEntry(exeEntry);

            var versionEntry = new PaxTarEntry(TarEntryType.RegularFile, $"sdk/{version}/.version")
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(version))
            };
            tar.WriteEntry(versionEntry);
        }

        return ms.ToArray();
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
