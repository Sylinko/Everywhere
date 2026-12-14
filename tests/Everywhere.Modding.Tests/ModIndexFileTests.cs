using System.Text.Json.Nodes;
using Everywhere.Modding.Packaging;

namespace Everywhere.Modding.Tests;

/// <summary>
/// Verifies format-1 static repository index parsing, validation rules, and multi-channel asset URL resolution.
/// </summary>
public sealed class ModIndexFileTests
{
    private const string SampleSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private string _root = "";

    /// <summary>
    /// Creates an isolated workspace for temporary index files.
    /// </summary>
    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "Everywhere.ModIndex.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// Cleans up the test directory.
    /// </summary>
    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// Signed indexes round-trip universal and per-platform entries, skip future fields, and resolve GitHub/Gitee release paths.
    /// </summary>
    [Test]
    public void Read_SignedMultiChannelIndex_ValidatesAndResolvesAssets()
    {
        var (privateKeyPem, publicKey) = ModSignature.GenerateKeyPair();
        var indexPath = Path.Combine(_root, ModIndexFile.FileName);
        var inlineSvg = $"data:image/svg+xml;base64,{Convert.ToBase64String("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8)}";

        var unsigned = new ModIndex
        {
            Format = 1,
            Id = "everywhere.official",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Official Repository",
                ["zh-hans"] = "官方扩展源"
            },
            GeneratedAt = 1790476800,
            PublicKey = publicKey,
            Mirrors =
            [
                "https://gitee.com/Sylinko/Everywhere-Mods/releases/download/index/index.json",
                "http://mirror.local/index.json"
            ],
            Metadata = new ModIndexMetadata
            {
                Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["search"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Search" }
                    }
                },
                Labels = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["verified"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Verified" }
                    }
                },
                SortKeys = new Dictionary<string, ModIndexSortKeyDeclaration>(StringComparer.Ordinal)
                {
                    ["downloads"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Downloads" },
                        Order = "desc"
                    }
                }
            },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "everywhere.everything",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Everything" },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Fast file search." },
                    Author = "Sylinko",
                    Icon = inlineSvg,
                    License = new ModIndexLicense { Spdx = "BUSL-1.1", IsAcceptanceRequired = false },
                    Metadata = new ModIndexItemMetadata
                    {
                        Category = "search",
                        Labels = ["verified"],
                        Keywords = ["file", "ntfs"],
                        SortValues = new Dictionary<string, double?>(StringComparer.Ordinal) { ["downloads"] = 5000 }
                    },
                    IsDefaultEnabled = true,
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stable"] = "1.0.0",
                        ["v1.x"] = "1.0.0"
                    },
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "1.0.0",
                            PublishedAt = 1790476800,
                            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["en"] = "https://docs.example.com/everything?lang=en#usage"
                            },
                            Entry = new PlatformModEntry
                            {
                                Variants =
                                [
                                    new ModPlatformVariant
                                    {
                                        Platform = "win-x64",
                                        Assembly = "Everything.dll",
                                        Type = "Everywhere.Mods.Everything.EverythingMod",
                                        Framework = "net11.0-windows10.0.19041.0",
                                        ModApiVersion = "[1.0.0,2.0.0)",
                                        HostVersion = "[1.0.0]",
                                        Assemblies = ["Everything.dll"]
                                    }
                                ]
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "../everywhere.everything-1.0.0/everywhere.everything-1.0.0.zip",
                                Size = 4096,
                                Sha256 = SampleSha256,
                                Signature = ModSignature.SignArtifact("everywhere.everything", "1.0.0", SampleSha256, 4096, privateKeyPem)
                            }
                        }
                    ]
                },
                new ModIndexEntry
                {
                    Id = "community.avatar",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Avatar Demo" },
                    Icon = "https://avatars.example.com/u/42?v=4",
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "1.0.0",
                            PublishedAt = 1790476800,
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Avatar.dll",
                                Type = "Avatar.Entry",
                                Framework = "net11.0",
                                ModApiVersion = "[1.0.0,2.0.0)",
                                Assemblies = ["Avatar.dll"]
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "packages/community.avatar/1.0.0/community.avatar-1.0.0.zip",
                                Size = 2048,
                                Sha256 = SampleSha256,
                                Signature = ModSignature.SignArtifact("community.avatar", "1.0.0", SampleSha256, 2048, privateKeyPem)
                            }
                        }
                    ]
                }
            ]
        };

        var signed = unsigned with { Signature = ModSignature.SignIndex(unsigned, privateKeyPem) };
        ModIndexFile.Write(indexPath, signed);

        // Future optional properties on index nodes must be ignored cleanly for forward compatibility.
        var document = JsonNode.Parse(File.ReadAllText(indexPath))?.AsObject()
            ?? throw new AssertionException("Missing generated index.");
        document["futureField"] = "ignored";
        File.WriteAllText(indexPath, document.ToJsonString());

        var githubUri = new Uri("https://github.com/Sylinko/Everywhere-Mods/releases/download/index/index.json");
        var giteeUri = new Uri("https://gitee.com/Sylinko/Everywhere-Mods/releases/download/index/index.json");
        var loaded = ModIndexFile.Read(indexPath, githubUri);

        var artifactRef = loaded.Mods[0].Versions[0].Artifact.Url;
        Assert.Multiple(() =>
        {
            Assert.That(loaded.Mods[0].IsDefaultEnabled, Is.True);
            Assert.That(loaded.Mods[0].Versions[0].Entry, Is.TypeOf<PlatformModEntry>());
            Assert.That(
                ModIndexFile.ResolveAssetUri(githubUri, artifactRef).AbsoluteUri,
                Is.EqualTo(
                    "https://github.com/Sylinko/Everywhere-Mods/releases/download/everywhere.everything-1.0.0/everywhere.everything-1.0.0.zip"));
            Assert.That(
                ModIndexFile.ResolveAssetUri(giteeUri, artifactRef).AbsoluteUri,
                Is.EqualTo(
                    "https://gitee.com/Sylinko/Everywhere-Mods/releases/download/everywhere.everything-1.0.0/everywhere.everything-1.0.0.zip"));
        });
    }

    /// <summary>
    /// Undeclared taxonomy references, oversized inline icons, bad signatures, and unsafe URL schemes are rejected.
    /// </summary>
    [Test]
    public void Validate_InvalidMetadataOrSecurityViolations_ThrowsModValidationException()
    {
        var (privateKeyPem, publicKey) = ModSignature.GenerateKeyPair();
        var artifactSignature = ModSignature.SignArtifact("acme.example", "1.0.0", SampleSha256, 1024, privateKeyPem);
        var baseline = new ModIndex
        {
            Format = 1,
            Id = "community.test",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Community" },
            GeneratedAt = 1790476800,
            PublicKey = publicKey,
            Metadata = new ModIndexMetadata
            {
                Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["tools"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Tools" }
                    }
                },
                SortKeys = new Dictionary<string, ModIndexSortKeyDeclaration>(StringComparer.Ordinal)
                {
                    ["stars"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Stars" },
                        Order = "desc"
                    }
                }
            },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "acme.example",
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "1.0.0",
                            PublishedAt = 1790476800,
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Acme.dll",
                                Type = "Acme.Entry",
                                Framework = "net11.0",
                                ModApiVersion = "[1.0.0,2.0.0)",
                                Assemblies = ["Acme.dll"]
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "packages/acme.example/1.0.0/acme.example-1.0.0.zip",
                                Size = 1024,
                                Sha256 = SampleSha256,
                                Signature = artifactSignature
                            }
                        }
                    ]
                }
            ]
        };

        var signed = baseline with { Signature = ModSignature.SignIndex(baseline, privateKeyPem) };

        Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Mods = [signed.Mods[0] with { Metadata = new ModIndexItemMetadata { Category = "missing" } }]
            }));

        var oversizedIcon = $"data:image/png;base64,{Convert.ToBase64String(new byte[ModIndexFile.MaxInlineIconBytes + 1])}";
        Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Mods = [signed.Mods[0] with { Icon = oversizedIcon }]
            }));

        Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Mods = [signed.Mods[0] with { Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "9.9.9" } }]
            }));

        Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Mods =
                [
                    signed.Mods[0] with
                    {
                        Metadata = new ModIndexItemMetadata
                        {
                            SortValues = new Dictionary<string, double?>(StringComparer.Ordinal) { ["stars"] = double.NaN }
                        }
                    }
                ]
            }));

        Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Signature = null
            }));

        var httpsIndex = new Uri("https://mods.example/index.json");
        var fileIndex = new Uri("file:///C:/mods/index.json");
        Assert.Multiple(() =>
        {
            Assert.That(
                ModIndexFile.ResolveAssetUri(httpsIndex, "http://mirror.example/mod.zip?v=1#top").AbsoluteUri,
                Is.EqualTo("http://mirror.example/mod.zip?v=1#top"));
            Assert.That(
                ModIndexFile.ResolveAssetUri(fileIndex, "packages/mod.zip").AbsoluteUri,
                Is.EqualTo("file:///C:/mods/packages/mod.zip"));
            Assert.Throws<ModValidationException>(() => ModIndexFile.ResolveAssetUri(httpsIndex, "file:///C:/mod.zip"));
            Assert.Throws<ModValidationException>(() => ModIndexFile.ResolveAssetUri(httpsIndex, "javascript:alert(1)"));
            Assert.Throws<ModValidationException>(() => ModIndexFile.ResolveAssetUri(httpsIndex, "//evil.example/mod.zip"));
            Assert.Throws<ModValidationException>(() => ModIndexFile.ResolveAssetUri(httpsIndex, "https://user:pass@example.com/mod.zip"));
            Assert.Throws<ModValidationException>(() => ModIndexFile.ResolveAssetUri(fileIndex, "javascript:alert(1)"));
        });
    }

    /// <summary>
    /// Format-2 indexes sign raw JSON DOMs preserving unknown future fields, explicit nulls, and UTF-8 text while catching any tamper.
    /// </summary>
    [Test]
    public void Read_Format2SignedRawJsonWithFutureFieldsAndNullSortValues_VerifiesAndDetectsTampering()
    {
        var (privateKeyPem, publicKey) = ModSignature.GenerateKeyPair();
        var unsigned = new ModIndex
        {
            Format = 2,
            Id = "everywhere.official",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Official Feed",
                ["zh-hans"] = "官方模组源"
            },
            GeneratedAt = 1795300000,
            PublicKey = publicKey,
            Revocations = new ModIndexRevocationsReference
            {
                Url = "revocations.json",
                MinGeneratedAt = 1795300000
            },
            AbuseReportUrl = "https://github.com/Sylinko/everywhere-mod-registry/issues/new?mod={modId}&version={version}",
            Metadata = new ModIndexMetadata
            {
                SortKeys = new Dictionary<string, ModIndexSortKeyDeclaration>(StringComparer.Ordinal)
                {
                    ["downloads"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Downloads" },
                        Order = "desc"
                    }
                }
            },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "acme.format2",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Format 2", ["zh-hans"] = "二号格式" },
                    Icon = "../acme.format2-2.0.0/icon.svg",
                    Metadata = new ModIndexItemMetadata
                    {
                        SortValues = new Dictionary<string, double?>(StringComparer.Ordinal) { ["downloads"] = null }
                    },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "2.0.0" },
                    VersionsUrl = "../acme.format2/versions.a1b2c3d4.json",
                    VersionsSha256 = SampleSha256,
                    TotalVersionCount = 3,
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "2.0.0",
                            PublishedAt = 1795300000,
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Acme.dll",
                                Type = "Acme.Entry",
                                Framework = "net11.0",
                                ModApiVersion = "[1.0.0,2.0.0)",
                                Assemblies = ["Acme.dll"]
                            },
                            Provenance = new ModArtifactProvenance
                            {
                                Type = "github-attestation-slsa-v1",
                                Repository = "acme/everywhere-mod",
                                Commit = "0123456789abcdef0123456789abcdef01234567",
                                Workflow = ".github/workflows/release.yml",
                                VerifiedAt = 1795300000
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "../acme.format2-2.0.0/acme.format2-2.0.0.zip",
                                Size = 4096,
                                Sha256 = SampleSha256,
                                Signature = ModSignature.SignArtifact("acme.format2", "2.0.0", SampleSha256, 4096, privateKeyPem)
                            }
                        }
                    ]
                }
            ]
        };

        var tempPath = Path.Combine(_root, "base-v2.json");
        var baseSigned = unsigned with { Signature = ModSignature.SignIndex(unsigned, privateKeyPem) };
        ModIndexFile.Write(tempPath, baseSigned);
        var dom = JsonNode.Parse(File.ReadAllBytes(tempPath))?.AsObject()
            ?? throw new AssertionException("Missing serialized format-2 index.");
        dom["futureExtension"] = new JsonObject
        {
            ["label"] = "扩展字段",
            ["reserved"] = null
        };
        var rawUnsignedBytes = System.Text.Encoding.UTF8.GetBytes(dom.ToJsonString());
        dom["signature"] = ModSignature.SignRawJson("everywhere-mod-index-v2\n", rawUnsignedBytes, privateKeyPem);

        var finalPath = Path.Combine(_root, ModIndexFile.FileName);
        File.WriteAllText(finalPath, dom.ToJsonString());

        var indexUri = new Uri("https://github.com/Sylinko/everywhere-mod-registry/releases/download/index/index.json");
        var loaded = ModIndexFile.Read(finalPath, indexUri);

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Format, Is.EqualTo(2));
            Assert.That(loaded.Revocations?.MinGeneratedAt, Is.EqualTo(1795300000));
            Assert.That(loaded.AbuseReportUrl, Does.Contain("{modId}"));
            Assert.That(loaded.Mods[0].TotalVersionCount, Is.EqualTo(3));
            Assert.That(loaded.Mods[0].Metadata.SortValues.ContainsKey("downloads"), Is.True);
            Assert.That(loaded.Mods[0].Metadata.SortValues["downloads"], Is.Null);
            Assert.That(loaded.Mods[0].Versions[0].Provenance?.Commit, Is.EqualTo("0123456789abcdef0123456789abcdef01234567"));
        });

        // Modifying even an unmapped future field invalidates the v2 signature.
        dom["futureExtension"]!["label"] = "tampered";
        File.WriteAllText(finalPath, dom.ToJsonString());
        var tamperError = Assert.Throws<ModValidationException>(() => ModIndexFile.Read(finalPath, indexUri));
        Assert.That(tamperError?.Code, Is.EqualTo("InvalidSignature"));
    }

    /// <summary>
    /// Format-2 validation rejects inline data URIs, inconsistent shard fields, unsafe abuse URLs, and malformed provenance.
    /// </summary>
    [Test]
    public void Validate_Format2Rules_RejectsInlineIconsInvalidShardsUnsafeUrlsAndMalformedProvenance()
    {
        var (privateKeyPem, publicKey) = ModSignature.GenerateKeyPair();
        var artifactSig = ModSignature.SignArtifact("acme.v2", "1.0.0", SampleSha256, 1024, privateKeyPem);
        var baseline = new ModIndex
        {
            Format = 2,
            Id = "community.v2",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Community v2" },
            GeneratedAt = 1795300000,
            PublicKey = publicKey,
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "acme.v2",
                    Icon = "../acme.v2-1.0.0/icon.png",
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    TotalVersionCount = 1,
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "1.0.0",
                            PublishedAt = 1795300000,
                            Entry = new UniversalModEntry
                            {
                                Assembly = "Acme.dll",
                                Type = "Acme.Entry",
                                Framework = "net11.0",
                                ModApiVersion = "[1.0.0,2.0.0)",
                                Assemblies = ["Acme.dll"]
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "../acme.v2-1.0.0/acme.v2-1.0.0.zip",
                                Size = 1024,
                                Sha256 = SampleSha256,
                                Signature = artifactSig
                            }
                        }
                    ]
                }
            ]
        };
        var signed = baseline with { Signature = ModSignature.SignIndex(baseline, privateKeyPem) };
        ModIndexFile.Validate(signed, new Uri("https://example.com/releases/download/index/index.json"));

        var inlineSvg = $"data:image/svg+xml;base64,{Convert.ToBase64String("<svg/>"u8)}";
        var inlineIconError = Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with { Mods = [signed.Mods[0] with { Icon = inlineSvg }] }));
        var shardError = Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with { Mods = [signed.Mods[0] with { VersionsUrl = "../acme.v2/versions.json", VersionsSha256 = null }] }));
        var totalCountError = Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with { Mods = [signed.Mods[0] with { TotalVersionCount = 0 }] }));
        var abuseError = Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with { AbuseReportUrl = "http://insecure.example/report" }));
        var provenanceError = Assert.Throws<ModValidationException>(() => ModIndexFile.Validate(
            signed with
            {
                Mods =
                [
                    signed.Mods[0] with
                    {
                        Versions =
                        [
                            signed.Mods[0].Versions[0] with
                            {
                                Provenance = new ModArtifactProvenance
                                {
                                    Type = "github-attestation-slsa-v1",
                                    Repository = "invalid-slug",
                                    Commit = "not-a-sha",
                                    Workflow = "../escape.yml",
                                    VerifiedAt = 1
                                }
                            }
                        ]
                    }
                ]
            }));

        Assert.Multiple(() =>
        {
            Assert.That(inlineIconError?.Code, Is.EqualTo("InvalidIcon"));
            Assert.That(shardError?.Code, Is.EqualTo("InvalidModVersion"));
            Assert.That(totalCountError?.Code, Is.EqualTo("InvalidModVersion"));
            Assert.That(abuseError?.Code, Is.EqualTo("InvalidUrl"));
            Assert.That(provenanceError?.Code, Is.EqualTo("InvalidProvenance"));
        });
    }

    /// <summary>
    /// Revocation lists enforce ECDSA P-256 signatures, reject tampering or key mismatches, and match targets by mod, version, or SHA-256.
    /// </summary>
    [Test]
    public void ModRevocationListFile_SignVerifyAndFindMatching_EnforcesSignaturesAndMatchesRules()
    {
        var (privateKeyPem, publicKey) = ModSignature.GenerateKeyPair();
        var (_, wrongPublicKey) = ModSignature.GenerateKeyPair();
        var list = ModRevocationListFile.Sign(
            new ModRevocationList
            {
                Id = "everywhere.official",
                GeneratedAt = 1795300100,
                Revocations =
                [
                    new ModRevocationEntry
                    {
                        Id = "REV-2026-001",
                        ModId = "bad.mod",
                        Versions = ["1.2.0", "1.3.0"],
                        Severity = "critical",
                        Action = "disable",
                        RevokedAt = 1795300050,
                        Reason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Malicious update" },
                        AdvisoryUrl = "https://github.com/Sylinko/everywhere-mod-registry/security/advisories/GHSA-1111"
                    },
                    new ModRevocationEntry
                    {
                        Id = "REV-2026-002",
                        Sha256 = [SampleSha256],
                        Severity = "high",
                        Action = "warn",
                        RevokedAt = 1795300090,
                        Reason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Corrupted archive" }
                    }
                ]
            },
            privateKeyPem);

        var path = Path.Combine(_root, ModRevocationListFile.FileName);
        ModRevocationListFile.Write(path, list);
        var rawBytes = File.ReadAllBytes(path);
        var loaded = ModRevocationListFile.Read(
            rawBytes,
            expectedId: "everywhere.official",
            trustedPublicKey: publicKey,
            isSignatureRequired: true);

        Assert.Multiple(() =>
        {
            Assert.That(loaded.FindMatching("bad.mod", "1.2.0", requiredAction: "disable")?.Id, Is.EqualTo("REV-2026-001"));
            Assert.That(loaded.FindMatching("bad.mod", "1.1.0", requiredAction: "disable"), Is.Null);
            Assert.That(loaded.FindMatching("other.mod", "1.0.0", SampleSha256.ToUpperInvariant(), requiredAction: "warn")?.Id, Is.EqualTo("REV-2026-002"));
            Assert.That(loaded.FindMatching("other.mod", "1.0.0", SampleSha256, requiredAction: "disable"), Is.Null);
        });

        var wrongKeyError = Assert.Throws<ModValidationException>(() =>
            ModRevocationListFile.Read(rawBytes, expectedId: "everywhere.official", trustedPublicKey: wrongPublicKey, isSignatureRequired: true));
        Assert.That(wrongKeyError?.Code, Is.EqualTo("PublicKeyMismatch"));

        var tamperedJson = File.ReadAllText(path).Replace("Malicious update", "Harmless note", StringComparison.Ordinal);
        var tamperError = Assert.Throws<ModValidationException>(() =>
            ModRevocationListFile.Read(
                System.Text.Encoding.UTF8.GetBytes(tamperedJson),
                expectedId: "everywhere.official",
                trustedPublicKey: publicKey,
                isSignatureRequired: true));
        Assert.That(tamperError?.Code, Is.EqualTo("InvalidSignature"));
    }

    /// <summary>
    /// Verifies allowed icon extensions and query/fragment stripping in <see cref="ModIndexFile.TryGetIconMimeType"/>.
    /// </summary>
    [TestCase("icons/mod.svg", true, "image/svg+xml")]
    [TestCase("../mod-1.0.0/ICON.PNG?v=1#frag", true, "image/png")]
    [TestCase("icon.jpg", true, "image/jpeg")]
    [TestCase("icon.JPEG", true, "image/jpeg")]
    [TestCase("icon.webp", true, "image/webp")]
    [TestCase("icon.gif", false, null)]
    [TestCase("icon.ico", false, null)]
    [TestCase("icon.html", false, null)]
    [TestCase("", false, null)]
    public void TryGetIconMimeType_ResolvesAllowedExtensionsAndRejectsOthers(
        string reference,
        bool expectedSuccess,
        string? expectedMimeType)
    {
        var ok = ModIndexFile.TryGetIconMimeType(reference, out var mimeType);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.EqualTo(expectedSuccess));
            Assert.That(mimeType, Is.EqualTo(expectedMimeType));
        });
    }
}
