using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Everywhere.Modding.Hosting.Installation;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Exercises embedded streams, local directory sources, Happy-Eyeballs HTTP mirror racing, ETag caching, and hash/signature enforcement.
/// </summary>
public sealed class ModRepositorySourceTests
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
    /// Embedded sources verify ECDSA P-256 index + artifact signatures and import directly into ModPackageStore via streams.
    /// </summary>
    [Test]
    public async Task EmbeddedModSource_SignedStreamResources_VerifiesTrustAndImportsIntoPackageStore()
    {
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var packageBytes = CreatePackageBytes("acme.embedded", "1.0.0", "embedded-payload");
        var indexBytes = CreateSignedIndexBytes(
            sourceId: "native",
            modId: "acme.embedded",
            version: "1.0.0",
            artifactUrl: "packages/acme.embedded-1.0.0.zip",
            packageBytes: packageBytes,
            privateKey: privateKey,
            publicKey: publicKey);

        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["index.json"] = indexBytes,
            ["packages/acme.embedded-1.0.0.zip"] = packageBytes,
            ["details/acme.embedded/README.md"] = Encoding.UTF8.GetBytes("# Embedded Guide")
        };

        var source = new EmbeddedModSource(
            "native",
            path => resources.TryGetValue(path, out var bytes) ? new MemoryStream(bytes, writable: false) : null,
            isSignatureRequired: true,
            trustedPublicKey: publicKey);

        var index = await source.FetchIndexAsync();
        Assert.That(index.Mods.Single().Id, Is.EqualTo("acme.embedded"));
        Assert.That(await source.ReadTextDocumentAsync("details/acme.embedded/README.md"), Is.EqualTo("# Embedded Guide"));

        var store = new ModPackageStore(Path.Combine(_root, "runtime"), Path.Combine(_root, "data"), Path.Combine(_root, "staging"));
        await using (var artifactStream = await source.OpenArtifactAsync("acme.embedded", index.Mods[0].Versions[0]))
        {
            var installed = await store.ImportAsync(artifactStream);
            Assert.That(File.ReadAllText(Path.Combine(installed.Directory, "Entry.dll")), Is.EqualTo("embedded-payload"));
        }

        // Reject pinned key mismatch.
        var (_, wrongPublicKey) = ModSignature.GenerateKeyPair();
        var wrongKeySource = new EmbeddedModSource(
            "native",
            path => resources.TryGetValue(path, out var bytes) ? new MemoryStream(bytes, writable: false) : null,
            isSignatureRequired: true,
            trustedPublicKey: wrongPublicKey);
        var mismatch = await Assert.ThrowsAsync<ModValidationException>(async () => await wrongKeySource.FetchIndexAsync());
        Assert.That(mismatch?.Code, Is.EqualTo("PublicKeyMismatch"));

        // Reject tampered archive bytes with matching size? Flip 1 byte while keeping exact size.
        resources["packages/acme.embedded-1.0.0.zip"][^1] ^= 0xFF;
        var hashError =
            await Assert.ThrowsAsync<ModValidationException>(async () => await source.OpenArtifactAsync("acme.embedded", index.Mods[0].Versions[0]));
        Assert.That(hashError?.Code, Is.EqualTo("ArtifactHashMismatch"));
    }

    /// <summary>
    /// Slow primary triggers Happy-Eyeballs staggered mirror race; relative release-layout URLs resolve against the winner.
    /// </summary>
    [Test]
    public async Task HttpModSource_SlowPrimaryAndFastMirror_RacesEndpointsAndResolvesRelativeUrlAgainstWinner()
    {
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var packageBytes = CreatePackageBytes("acme.remote", "1.2.0", "from-gitee-mirror");
        var indexBytes = CreateSignedIndexBytes(
            sourceId: "official",
            modId: "acme.remote",
            version: "1.2.0",
            artifactUrl: "../v1.2.0/acme.remote-1.2.0.zip",
            packageBytes: packageBytes,
            privateKey: privateKey,
            publicKey: publicKey);

        var handler = new FakeHttpHandler(async (request, token) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.StartsWith("https://github.example/", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }

            if (url == "https://gitee.example/repo/latest/index.json")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) };
                response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                return response;
            }

            if (url == "https://gitee.example/repo/v1.2.0/acme.remote-1.2.0.zip")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(packageBytes) };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new HttpClient(handler);
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "official",
                PrimaryIndexUri = new Uri("https://github.example/repo/latest/index.json"),
                MirrorIndexUris = [new Uri("https://gitee.example/repo/latest/index.json")],
                CacheDirectory = Path.Combine(_root, "http-cache"),
                IsSignatureRequired = true,
                TrustedPublicKey = publicKey,
                StaggerDelay = TimeSpan.FromMilliseconds(20)
            });

        var index = await source.FetchIndexAsync();
        Assert.That(index.Mods.Single().Id, Is.EqualTo("acme.remote"));

        await using var artifactStream = await source.OpenArtifactAsync("acme.remote", index.Mods[0].Versions[0]);
        var store = new ModPackageStore(Path.Combine(_root, "runtime"), Path.Combine(_root, "data"), Path.Combine(_root, "staging"));
        var installed = await store.ImportAsync(artifactStream);
        Assert.That(File.ReadAllText(Path.Combine(installed.Directory, "Entry.dll")), Is.EqualTo("from-gitee-mirror"));
        Assert.That(handler.RequestedUrls, Does.Contain("https://gitee.example/repo/v1.2.0/acme.remote-1.2.0.zip"));
    }

    /// <summary>
    /// Fast primary completes before the mirror stagger timer fires, avoiding redundant mirror traffic.
    /// </summary>
    [Test]
    public async Task HttpModSource_FastPrimary_CancelsStaggeredMirrorBeforeRequest()
    {
        var packageBytes = CreatePackageBytes("acme.fast", "1.0.0", "fast");
        var indexBytes = CreateUnsignedIndexBytes("custom", "acme.fast", "1.0.0", "acme.fast.zip", packageBytes);

        var handler = new FakeHttpHandler((request, _) =>
        {
            if (request.RequestUri?.Host == "primary.example")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) });
            }

            throw new AssertionException("Mirror should not have been contacted when primary answered before stagger delay.");
        });

        using var client = new HttpClient(handler);
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "custom",
                PrimaryIndexUri = new Uri("https://primary.example/index.json"),
                MirrorIndexUris = [new Uri("https://mirror.example/index.json")],
                StaggerDelay = TimeSpan.FromMilliseconds(400)
            });

        var index = await source.FetchIndexAsync();
        Assert.That(index.Mods.Single().Id, Is.EqualTo("acme.fast"));
        Assert.That(handler.RequestedUrls, Is.EqualTo(new[] { "https://primary.example/index.json" }));
    }

    /// <summary>
    /// Concurrent refreshes coalesce onto a single request and persisted ETags honor 304 Not Modified responses.
    /// </summary>
    [Test]
    public async Task HttpModSource_ETagNotModifiedAndConcurrentRequests_ReusesDiskCacheAndDeduplicates()
    {
        var packageBytes = CreatePackageBytes("acme.cached", "1.0.0", "cached");
        var indexBytes = CreateUnsignedIndexBytes("cached", "acme.cached", "1.0.0", "acme.cached.zip", packageBytes);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (request, token) =>
        {
            if (request.Headers.IfNoneMatch.Any(tag => tag.Tag == "\"etag-1\""))
            {
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            }

            await gate.Task.WaitAsync(token);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(indexBytes) };
            response.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            return response;
        });

        var cacheDir = Path.Combine(_root, "etag-cache");
        using var client = new HttpClient(handler);
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "cached",
                PrimaryIndexUri = new Uri("https://cache.example/index.json"),
                CacheDirectory = cacheDir
            });

        var task1 = source.FetchIndexAsync();
        var task2 = source.FetchIndexAsync();
        gate.SetResult();
        var results = await Task.WhenAll(task1, task2);
        Assert.That(results[0].Mods.Single().Id, Is.EqualTo("acme.cached"));
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(1));

        // Simulate fresh process with warm disk ETag cache receiving 304 Not Modified.
        var restartedSource = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "cached",
                PrimaryIndexUri = new Uri("https://cache.example/index.json"),
                CacheDirectory = cacheDir
            });
        var cachedIndex = await restartedSource.FetchIndexAsync();
        Assert.That(cachedIndex.Mods.Single().Id, Is.EqualTo("acme.cached"));
        Assert.That(handler.RequestedUrls.Count, Is.EqualTo(2));
    }

    /// <summary>
    /// Rejects streams exceeding declared artifact byte size and cleans up any temporary download file.
    /// </summary>
    [Test]
    public async Task HttpModSource_OversizedPayload_AbortsAtDeclaredSizeAndDeletesTempFile()
    {
        var packageBytes = CreatePackageBytes("acme.huge", "1.0.0", "small");
        var indexBytes = CreateUnsignedIndexBytes("huge", "acme.huge", "1.0.0", "huge.zip", packageBytes);
        var oversizedBytes = packageBytes.Concat(new byte[1024]).ToArray();

        var handler = new FakeHttpHandler((request, _) =>
        {
            var payload = request.RequestUri!.AbsolutePath.EndsWith("index.json", StringComparison.Ordinal)
                ? indexBytes
                : oversizedBytes;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        });

        var cacheDir = Path.Combine(_root, "size-cache");
        using var client = new HttpClient(handler);
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "huge",
                PrimaryIndexUri = new Uri("https://huge.example/index.json"),
                CacheDirectory = cacheDir
            });

        var index = await source.FetchIndexAsync();
        var error = await Assert.ThrowsAsync<ModValidationException>(async () =>
            await source.OpenArtifactAsync("acme.huge", index.Mods[0].Versions[0]));
        Assert.That(error?.Code, Is.EqualTo("ArtifactSizeMismatch"));
        Assert.That(Directory.GetFiles(Path.Combine(cacheDir, "downloads")), Is.Empty);
    }

    /// <summary>
    /// Verifies local directory source release-layout relative URIs and README reading limits.
    /// </summary>
    [Test]
    public async Task LocalDirectoryModSource_ReleaseLayoutAndReadme_ValidatesAndReadsBoundedText()
    {
        var repoDir = Path.Combine(_root, "local-repo", "latest");
        var tagDir = Path.Combine(_root, "local-repo", "v1.0.0");
        Directory.CreateDirectory(repoDir);
        Directory.CreateDirectory(tagDir);

        var packageBytes = CreatePackageBytes("acme.local", "1.0.0", "local-bytes");
        await File.WriteAllBytesAsync(Path.Combine(tagDir, "acme.local.zip"), packageBytes);
        await File.WriteAllTextAsync(Path.Combine(tagDir, "README.md"), "# Local README");
        var indexBytes = CreateUnsignedIndexBytes("local", "acme.local", "1.0.0", "../v1.0.0/acme.local.zip", packageBytes);
        await File.WriteAllBytesAsync(Path.Combine(repoDir, ModIndexFile.FileName), indexBytes);

        var source = new LocalDirectoryModSource("local", repoDir);
        var index = await source.FetchIndexAsync();
        Assert.That(await source.ReadTextDocumentAsync("../v1.0.0/README.md"), Is.EqualTo("# Local README"));
        Assert.That(await source.ReadTextDocumentAsync("../v1.0.0/MISSING.md"), Is.Null);

        await using var stream = await source.OpenArtifactAsync("acme.local", index.Mods[0].Versions[0]);
        var store = new ModPackageStore(Path.Combine(_root, "runtime"), Path.Combine(_root, "data"), Path.Combine(_root, "staging"));
        var installed = await store.ImportAsync(stream);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(installed.Directory, "Entry.dll")), Is.EqualTo("local-bytes"));
    }

    /// <summary>
    /// Verifies content-addressed cold shard caching and self-healing retry (refreshing index + cache-busting query) on 404 or hash mismatch.
    /// </summary>
    [Test]
    public async Task HttpModSource_FetchVersionsAsync_CachesBySha256AndSelfHealsOnStaleIndexOrCdn404()
    {
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var oldPkg = CreatePackageBytes("acme.shard", "1.0.0", "old");
        var newPkg = CreatePackageBytes("acme.shard", "2.0.0", "new");
        var olderPkg = CreatePackageBytes("acme.shard", "0.9.0", "older");

        var staleShardBytes = CreateSignedVersionCatalogBytes(
            "acme.shard",
            [("1.0.0", "https://cdn.example/1.0.0.zip", oldPkg), ("0.9.0", "https://cdn.example/0.9.0.zip", olderPkg)],
            privateKey);
        var staleShardSha = Convert.ToHexStringLower(SHA256.HashData(staleShardBytes));

        var freshShardBytes = CreateSignedVersionCatalogBytes(
            "acme.shard",
            [("2.0.0", "https://cdn.example/2.0.0.zip", newPkg), ("1.0.0", "https://cdn.example/1.0.0.zip", oldPkg), ("0.9.0", "https://cdn.example/0.9.0.zip", olderPkg)],
            privateKey);
        var freshShardSha = Convert.ToHexStringLower(SHA256.HashData(freshShardBytes));

        var staleIndexBytes = CreateSignedShardedFormat2IndexBytes(
            "official",
            "acme.shard",
            "1.0.0",
            "../acme.shard-1.0.0/acme.shard.zip",
            oldPkg,
            $"../acme.shard/versions.{staleShardSha[..8]}.json",
            staleShardSha,
            totalVersionCount: 2,
            generatedAt: 100,
            privateKey,
            publicKey);

        var freshIndexBytes = CreateSignedShardedFormat2IndexBytes(
            "official",
            "acme.shard",
            "2.0.0",
            "../acme.shard-2.0.0/acme.shard.zip",
            newPkg,
            $"../acme.shard/versions.{freshShardSha[..8]}.json",
            freshShardSha,
            totalVersionCount: 3,
            generatedAt: 200,
            privateKey,
            publicKey);

        var indexServedCount = 0;
        var shardRequests = new List<HttpRequestMessage>();
        var handler = new FakeHttpHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == "https://repo.example/releases/download/index/index.json")
            {
                indexServedCount++;
                var payload = indexServedCount == 1 ? staleIndexBytes : freshIndexBytes;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
            }

            if (url.Contains($"/acme.shard/versions.{staleShardSha[..8]}.json", StringComparison.Ordinal))
            {
                // Simulate old sha8 deleted after concurrent publish -> triggers 404 self-heal.
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (url.StartsWith($"https://repo.example/releases/download/acme.shard/versions.{freshShardSha[..8]}.json", StringComparison.Ordinal))
            {
                shardRequests.Add(request);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(freshShardBytes) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new HttpClient(handler);
        var cacheDir = Path.Combine(_root, "shard-cache");
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "official",
                PrimaryIndexUri = new Uri("https://repo.example/releases/download/index/index.json"),
                CacheDirectory = cacheDir,
                IsSignatureRequired = true,
                TrustedPublicKey = publicKey
            });

        var initialIndex = await source.FetchIndexAsync();
        Assert.That(initialIndex.Mods[0].VersionsSha256, Is.EqualTo(staleShardSha));

        // FetchVersionsAsync hits 404 on stale sha8, refreshes index.json -> finds fresh sha8 + ?v= query & no-cache -> succeeds!
        var catalog = await source.FetchVersionsAsync(initialIndex.Mods[0]);
        Assert.That(catalog, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(catalog!.Versions.Select(v => v.Version), Is.EqualTo(new[] { "2.0.0", "1.0.0", "0.9.0" }));
            Assert.That(indexServedCount, Is.EqualTo(2));
            Assert.That(shardRequests, Has.Count.EqualTo(1));
            Assert.That(shardRequests[0].RequestUri?.Query, Does.Contain($"v={freshShardSha[..8]}"));
            Assert.That(shardRequests[0].Headers.CacheControl?.NoCache, Is.True);
        });

        // Second FetchVersionsAsync with fresh metadata hits content-addressed disk cache with zero new HTTP calls.
        var freshIndex = await source.FetchIndexAsync();
        var totalUrlsBefore = handler.RequestedUrls.Count;
        var cachedCatalog = await source.FetchVersionsAsync(freshIndex.Mods[0]);
        Assert.That(cachedCatalog, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(cachedCatalog!.Versions.Length, Is.EqualTo(3));
            Assert.That(handler.RequestedUrls.Count, Is.EqualTo(totalUrlsBefore));
        });
    }

    /// <summary>
    /// Verifies signed revocation verification, mandatory 404 rejection, and monotonic generatedAt anti-rollback checks,
    /// plus signed index generatedAt rollback protection and embedded icon asset reads.
    /// </summary>
    [Test]
    public async Task HttpAndEmbeddedSources_RevocationsRollbackAndAssetReads_EnforcesSecurityInvariants()
    {
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();
        var packageBytes = CreatePackageBytes("acme.sec", "1.0.0", "sec");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(packageBytes));

        var index200 = CreateSignedFormat2WithRevocationsBytes(
            "official",
            "acme.sec",
            "1.0.0",
            packageBytes,
            indexGeneratedAt: 200,
            revocationsUrl: "revocations.json",
            revocationsMinGeneratedAt: 200,
            privateKey,
            publicKey);
        var index100 = CreateSignedFormat2WithRevocationsBytes(
            "official",
            "acme.sec",
            "1.0.0",
            packageBytes,
            indexGeneratedAt: 100,
            revocationsUrl: "revocations.json",
            revocationsMinGeneratedAt: 100,
            privateKey,
            publicKey);

        var revocations150 = SignRevocationsBytes("official", generatedAt: 150, privateKey);
        var revocations250 = SignRevocationsBytes("official", generatedAt: 250, privateKey);
        var revocations210 = SignRevocationsBytes("official", generatedAt: 210, privateKey);

        var serveRollbackIndex = false;
        var revocationMode = "missing";
        var handler = new FakeHttpHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.EndsWith("/index.json", StringComparison.Ordinal))
            {
                var bytes = serveRollbackIndex ? index100 : index200;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }

            if (url.EndsWith("/revocations.json", StringComparison.Ordinal))
            {
                return revocationMode switch
                {
                    "missing" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)),
                    "stale" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(revocations150) }),
                    "valid" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(revocations250) }),
                    "rollback" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(revocations210) }),
                    _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
                };
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var client = new HttpClient(handler);
        var source = new HttpModSource(
            client,
            new HttpModSourceOptions
            {
                Id = "official",
                PrimaryIndexUri = new Uri("https://repo.example/index/index.json"),
                CacheDirectory = Path.Combine(_root, "rev-cache"),
                IsSignatureRequired = true,
                TrustedPublicKey = publicKey
            });

        var index = await source.FetchIndexAsync();
        Assert.That(source.ActiveIndexUri?.AbsoluteUri, Is.EqualTo("https://repo.example/index/index.json"));

        // 1. 404-stripping rejection when index declares revocations.
        var missingErr = await Assert.ThrowsAsync<ModValidationException>(async () => await source.FetchRevocationsAsync(index));
        Assert.That(missingErr?.Code, Is.EqualTo("MissingRevocations"));

        // 2. GeneratedAt < index.Revocations.MinGeneratedAt rejection.
        revocationMode = "stale";
        var staleErr = await Assert.ThrowsAsync<ModValidationException>(async () => await source.FetchRevocationsAsync(index));
        Assert.That(staleErr?.Code, Is.EqualTo("StaleRevocations"));

        // 3. Valid signed revocations succeeds.
        revocationMode = "valid";
        var loadedRevocations = await source.FetchRevocationsAsync(index);
        Assert.That(loadedRevocations?.GeneratedAt, Is.EqualTo(250));

        // 4. Monotonic rollback on revocations (< cached 250) rejected even if >= minGeneratedAt.
        revocationMode = "rollback";
        var rollbackErr = await Assert.ThrowsAsync<ModValidationException>(async () =>
            await source.FetchRevocationsAsync(index, shouldForceRefresh: true));
        Assert.That(rollbackErr?.Code, Is.EqualTo("StaleRevocations"));

        // 5. Signed index rollback rejected.
        serveRollbackIndex = true;
        var indexRollbackErr = await Assert.ThrowsAsync<ModValidationException>(async () =>
            await source.FetchIndexAsync(shouldForceRefresh: true));
        Assert.That(indexRollbackErr?.Code, Is.EqualTo("StaleIndex"));

        // 6. EmbeddedModSource reads bounded icon assets cleanly.
        var iconBytes = "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray();
        var embeddedResources = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["icons/acme.sec.svg"] = iconBytes
        };
        var embedded = new EmbeddedModSource(
            "builtin",
            path => embeddedResources.TryGetValue(path, out var data) ? new MemoryStream(data, writable: false) : null,
            isSignatureRequired: false);
        var readIcon = await embedded.ReadAssetBytesAsync("icons/acme.sec.svg", 1024);
        var missingIcon = await embedded.ReadAssetBytesAsync("icons/missing.svg", 1024);
        Assert.Multiple(() =>
        {
            Assert.That(readIcon, Is.EqualTo(iconBytes));
            Assert.That(missingIcon, Is.Null);
        });
        _ = sha256;
    }

    private static byte[] CreateSignedVersionCatalogBytes(
        string modId,
        (string Version, string ArtifactUrl, byte[] PackageBytes)[] items,
        string privateKey)
    {
        var versions = items.Select(item =>
        {
            var sha = Convert.ToHexStringLower(SHA256.HashData(item.PackageBytes));
            return new ModIndexVersion
            {
                Version = item.Version,
                PublishedAt = 1795300000,
                Entry = new UniversalModEntry
                {
                    Assembly = "Entry.dll",
                    Type = "Sample.Entry",
                    Framework = "net11.0",
                    ModApiVersion = "[1.0,2.0)",
                    Assemblies = ["Entry.dll"]
                },
                Artifact = new ModArtifact
                {
                    Url = item.ArtifactUrl,
                    Size = item.PackageBytes.LongLength,
                    Sha256 = sha,
                    Signature = ModSignature.SignArtifact(modId, item.Version, sha, item.PackageBytes.LongLength, privateKey)
                }
            };
        }).ToArray();

        return ModVersionCatalogFile.SerializeToUtf8Bytes(
            new ModVersionCatalog
            {
                Format = 2,
                ModId = modId,
                Versions = versions
            });
    }

    private static byte[] CreateSignedShardedFormat2IndexBytes(
        string sourceId,
        string modId,
        string inlineVersion,
        string artifactUrl,
        byte[] packageBytes,
        string versionsUrl,
        string versionsSha256,
        int totalVersionCount,
        long generatedAt,
        string privateKey,
        string publicKey)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(packageBytes));
        var unsigned = new ModIndex
        {
            Format = 2,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = sourceId },
            GeneratedAt = generatedAt,
            PublicKey = publicKey,
            Mods =
            [
                new ModIndexEntry
                {
                    Id = modId,
                    VersionsUrl = versionsUrl,
                    VersionsSha256 = versionsSha256,
                    TotalVersionCount = totalVersionCount,
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = inlineVersion,
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Entry.dll",
                                Type = "Sample.Entry",
                                Framework = "net11.0",
                                ModApiVersion = "[1.0,2.0)",
                                Assemblies = ["Entry.dll"]
                            },
                            Artifact = new ModArtifact
                            {
                                Url = artifactUrl,
                                Size = packageBytes.LongLength,
                                Sha256 = sha,
                                Signature = ModSignature.SignArtifact(modId, inlineVersion, sha, packageBytes.LongLength, privateKey)
                            }
                        }
                    ]
                }
            ]
        };

        var signed = unsigned with { Signature = ModSignature.SignIndex(unsigned, privateKey) };
        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, signed);
        return ms.ToArray();
    }

    private static byte[] CreateSignedFormat2WithRevocationsBytes(
        string sourceId,
        string modId,
        string version,
        byte[] packageBytes,
        long indexGeneratedAt,
        string revocationsUrl,
        long revocationsMinGeneratedAt,
        string privateKey,
        string publicKey)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(packageBytes));
        var unsigned = new ModIndex
        {
            Format = 2,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = sourceId },
            GeneratedAt = indexGeneratedAt,
            PublicKey = publicKey,
            Revocations = new ModIndexRevocationsReference
            {
                Url = revocationsUrl,
                MinGeneratedAt = revocationsMinGeneratedAt
            },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = modId,
                    Versions =
                    [
                        new ModIndexVersion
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
                            Artifact = new ModArtifact
                            {
                                Url = "packages/acme.sec-1.0.0.zip",
                                Size = packageBytes.LongLength,
                                Sha256 = sha,
                                Signature = ModSignature.SignArtifact(modId, version, sha, packageBytes.LongLength, privateKey)
                            }
                        }
                    ]
                }
            ]
        };

        var signed = unsigned with { Signature = ModSignature.SignIndex(unsigned, privateKey) };
        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, signed);
        return ms.ToArray();
    }

    private static byte[] SignRevocationsBytes(string sourceId, long generatedAt, string privateKey)
    {
        var signed = ModRevocationListFile.Sign(
            new ModRevocationList
            {
                Id = sourceId,
                GeneratedAt = generatedAt,
                Revocations =
                [
                    new ModRevocationEntry
                    {
                        Id = "REV-2026-TEST",
                        ModId = "acme.sec",
                        Versions = ["1.0.0"],
                        Severity = "critical",
                        Action = "disable",
                        RevokedAt = generatedAt,
                        Reason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Revoked" }
                    }
                ]
            },
            privateKey);
        var path = Path.Combine(Path.GetTempPath(), $"rev-{Guid.NewGuid():N}.json");
        try
        {
            ModRevocationListFile.Write(path, signed);
            return File.ReadAllBytes(path);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static byte[] CreateSignedIndexBytes(
        string sourceId,
        string modId,
        string version,
        string artifactUrl,
        byte[] packageBytes,
        string privateKey,
        string publicKey
    )
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(packageBytes));
        var artifactSig = ModSignature.SignArtifact(modId, version, sha256, packageBytes.LongLength, privateKey);
        var unsigned = BuildIndex(sourceId, modId, version, artifactUrl, packageBytes.LongLength, sha256, publicKey, artifactSig);
        var indexSig = ModSignature.SignIndex(unsigned, privateKey);
        var signed = unsigned with { Signature = indexSig };

        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, signed);
        return ms.ToArray();
    }

    private static byte[] CreateUnsignedIndexBytes(
        string sourceId,
        string modId,
        string version,
        string artifactUrl,
        byte[] packageBytes
    )
    {
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(packageBytes));
        var index = BuildIndex(sourceId, modId, version, artifactUrl, packageBytes.LongLength, sha256, publicKey: null, artifactSig: null);
        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, index);
        return ms.ToArray();
    }

    private static ModIndex BuildIndex(
        string sourceId,
        string modId,
        string version,
        string artifactUrl,
        long size,
        string sha256,
        string? publicKey,
        string? artifactSig
    )
    {
        return new ModIndex
        {
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = sourceId },
            PublicKey = publicKey,
            Mods =
            [
                new ModIndexEntry
                {
                    Id = modId,
                    Versions =
                    [
                        new ModIndexVersion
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
                            Artifact = new ModArtifact
                            {
                                Url = artifactUrl,
                                Size = size,
                                Sha256 = sha256,
                                Signature = artifactSig
                            }
                        }
                    ]
                }
            ]
        };
    }

    private static byte[] CreatePackageBytes(string modId, string version, string payload)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = archive.CreateEntry(ModManifestFile.FileName).Open())
            {
                manifest.Write(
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

            using (var dll = archive.CreateEntry("Entry.dll").Open())
            {
                dll.Write(Encoding.UTF8.GetBytes(payload));
            }
        }

        return stream.ToArray();
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        internal ConcurrentQueue<string> RequestedUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Enqueue(request.RequestUri?.AbsoluteUri ?? string.Empty);
            return responder(request, cancellationToken);
        }
    }
}
