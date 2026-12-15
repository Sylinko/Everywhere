using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Everywhere.Navigation;
using Everywhere.ViewModels;
using Everywhere.Views;
using Everywhere.Views.Modding;
using Everywhere.Views.Pages;
using LiveMarkdown.Avalonia;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Headless Avalonia UI and end-to-end presentation tests for <see cref="ModPage"/>,
/// <see cref="ModDetailPage"/>, <see cref="ModInstallConfirmForm"/>, format-2 trust tiers,
/// SLSA build provenance, cold version shards, external icons, and signed revocations.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ModPagePresentationTests
{
    private const string AbusiveTemplate =
        "https://github.com/Sylinko/everywhere-mod-registry/issues/new?template=report-abuse.yml&mod_id={modId}&mod_version={version}";

    [AvaloniaTest]
    public async Task ModPage_Format2TrustTiersProvenanceColdShardAndRevocation_RendersExpectedPresentationAndControls()
    {
        EnsureApplicationResourcesLoaded();
        var oldLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.ZhHans;

        await using var harness = new PresentationHarness();
        var (privateKey, publicKey) = ModSignature.GenerateKeyPair();

        var officialZip = CreateFixtureZipBytes("everywhere.sample-official", "1.0.0");
        var outlook107Zip = CreateFixtureZipBytes("io.github.demo.outlook", "1.0.7");
        var outlook108Zip = CreateFixtureZipBytes("io.github.demo.outlook", "1.0.8");
        var revoked100Zip = CreateFixtureZipBytes("community.revoked", "1.0.0");

        var officialIconSvg =
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="#2563EB"/><circle cx="32" cy="32" r="16" fill="#FFFFFF"/></svg>""";
        var communityIconSvg =
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="#0D9488"/><path d="M20 22h24v20H20z" fill="#FFFFFF"/></svg>""";
        var revokedIconSvg =
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="#DC2626"/><path d="M22 22l20 20M42 22L22 42" stroke="#FFFFFF" stroke-width="6" stroke-linecap="round"/></svg>""";

        var outlookShardBytes = ModVersionCatalogFile.SerializeToUtf8Bytes(
            new ModVersionCatalog
            {
                Format = 2,
                ModId = "io.github.demo.outlook",
                Versions =
                [
                    CreateSignedVersion(
                        "io.github.demo.outlook",
                        "1.0.8",
                        "../io.github.demo.outlook-1.0.8/io.github.demo.outlook-1.0.8.zip",
                        outlook108Zip,
                        privateKey,
                        readmeRelativePath: "../io.github.demo.outlook-1.0.8/readme.en.md",
                        provenance: new ModArtifactProvenance
                        {
                            Type = "github-attestation-slsa-v1",
                            Repository = "Requiem-OvO/EverywhereMod-Outlook",
                            Commit = "abcdef0123456789abcdef0123456789abcdef01",
                            Workflow = ".github/workflows/build-release.yml",
                            VerifiedAt = 1797200000
                        }),
                    CreateSignedVersion(
                        "io.github.demo.outlook",
                        "1.0.7",
                        "../io.github.demo.outlook-1.0.7/io.github.demo.outlook-1.0.7.zip",
                        outlook107Zip,
                        privateKey,
                        readmeRelativePath: "../io.github.demo.outlook-1.0.7/readme.en.md")
                ]
            });
        var outlookShardSha = Convert.ToHexStringLower(SHA256.HashData(outlookShardBytes));
        var outlookShardUrl = $"../io.github.demo.outlook/versions.{outlookShardSha[..8]}.json";

        var unsignedIndex = new ModIndex
        {
            Format = 2,
            Id = ModManager.OfficialSourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Official Mod Registry",
                ["zh-Hans"] = "官方扩展源"
            },
            GeneratedAt = 1797200100,
            PublicKey = publicKey,
            Revocations = new ModIndexRevocationsReference
            {
                Url = "revocations.json",
                MinGeneratedAt = 1797200000
            },
            AbuseReportUrl = AbusiveTemplate,
            Metadata = new ModIndexMetadata
            {
                Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["tools"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["en"] = "Tools",
                            ["zh-Hans"] = "实用工具"
                        }
                    },
                    ["integrations"] = new()
                    {
                        Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["en"] = "Integrations",
                            ["zh-Hans"] = "第三方集成"
                        }
                    }
                }
            },
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "everywhere.sample-official",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Official Toolkit",
                        ["zh-Hans"] = "官方工具箱"
                    },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Signed first-party official mod.",
                        ["zh-Hans"] = "第一方官方签名认证扩展。"
                    },
                    Author = "Sylinko",
                    Icon = "../everywhere.sample-official-1.0.0/icon.svg",
                    License = new ModIndexLicense { Spdx = "BUSL-1.1", IsAcceptanceRequired = false },
                    Metadata = new ModIndexItemMetadata { Category = "tools" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    TotalVersionCount = 1,
                    Versions =
                    [
                        CreateSignedVersion(
                            "everywhere.sample-official",
                            "1.0.0",
                            "../everywhere.sample-official-1.0.0/everywhere.sample-official-1.0.0.zip",
                            officialZip,
                            privateKey)
                    ]
                },
                new ModIndexEntry
                {
                    Id = "io.github.demo.outlook",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Outlook Connector",
                        ["zh-Hans"] = "Outlook 邮件助手"
                    },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Community mod with SLSA provenance and cold version shard.",
                        ["zh-Hans"] = "带 SLSA 构建溯源与冷分片的社区模组。"
                    },
                    Author = "Requiem-OvO",
                    Icon = "../io.github.demo.outlook-1.0.8/icon.svg",
                    Homepage = "https://github.com/Requiem-OvO/EverywhereMod-Outlook",
                    Repository = new ModRepositoryInfo { Url = "https://github.com/Requiem-OvO/EverywhereMod-Outlook" },
                    License = new ModIndexLicense { Spdx = "MIT", IsAcceptanceRequired = false },
                    Metadata = new ModIndexItemMetadata { Category = "integrations" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.8" },
                    VersionsUrl = outlookShardUrl,
                    VersionsSha256 = outlookShardSha,
                    TotalVersionCount = 2,
                    Versions =
                    [
                        CreateSignedVersion(
                            "io.github.demo.outlook",
                            "1.0.8",
                            "../io.github.demo.outlook-1.0.8/io.github.demo.outlook-1.0.8.zip",
                            outlook108Zip,
                            privateKey,
                            readmeRelativePath: "../io.github.demo.outlook-1.0.8/readme.en.md",
                            provenance: new ModArtifactProvenance
                            {
                                Type = "github-attestation-slsa-v1",
                                Repository = "Requiem-OvO/EverywhereMod-Outlook",
                                Commit = "abcdef0123456789abcdef0123456789abcdef01",
                                Workflow = ".github/workflows/build-release.yml",
                                VerifiedAt = 1797200000
                            })
                    ]
                },
                new ModIndexEntry
                {
                    Id = "community.revoked",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Revoked Demo Mod",
                        ["zh-Hans"] = "已吊销示例模组"
                    },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Demonstrates revocation kill-switch enforcement.",
                        ["zh-Hans"] = "演示安全吊销拦截与禁用效果。"
                    },
                    Author = "BadActor",
                    Icon = "../community.revoked-1.0.0/icon.svg",
                    Metadata = new ModIndexItemMetadata { Category = "tools" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "1.0.0" },
                    TotalVersionCount = 1,
                    Versions =
                    [
                        CreateSignedVersion(
                            "community.revoked",
                            "1.0.0",
                            "../community.revoked-1.0.0/community.revoked-1.0.0.zip",
                            revoked100Zip,
                            privateKey)
                    ]
                }
            ]
        };

        var signedIndex = unsignedIndex with { Signature = ModSignature.SignIndex(unsignedIndex, privateKey) };
        var indexBytes = SerializeIndexBytes(signedIndex);
        var revocationsEmpty = SerializeRevocationsBytes(ModManager.OfficialSourceId, 1797200100, [], privateKey);
        var revocationsTriggered = SerializeRevocationsBytes(
            ModManager.OfficialSourceId,
            1797200200,
            [
                new ModRevocationEntry
                {
                    Id = "REV-2026-DEMO",
                    ModId = "community.revoked",
                    Versions = ["1.0.0"],
                    Severity = "critical",
                    Action = "disable",
                    RevokedAt = 1797200200,
                    Reason = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Malicious credential harvesting detected in v1.0.0.",
                        ["zh-Hans"] = "检测到 v1.0.0 存在凭证窃取风险，已触发安全吊销。"
                    },
                    AdvisoryUrl = "https://github.com/Sylinko/everywhere-mod-registry/security/advisories/GHSA-DEMO-0001"
                }
            ],
            privateKey);

        var isRevokedPublished = false;
        using var server = new LoopbackStaticServer(path =>
        {
            return path switch
            {
                "/releases/download/index/index.json" => ("application/json", indexBytes),
                "/releases/download/index/revocations.json" =>
                    ("application/json", isRevokedPublished ? revocationsTriggered : revocationsEmpty),
                "/releases/download/everywhere.sample-official-1.0.0/icon.svg" =>
                    ("image/svg+xml", Encoding.UTF8.GetBytes(officialIconSvg)),
                "/releases/download/everywhere.sample-official-1.0.0/everywhere.sample-official-1.0.0.zip" =>
                    ("application/zip", officialZip),
                "/releases/download/io.github.demo.outlook-1.0.8/icon.svg" =>
                    ("image/svg+xml", Encoding.UTF8.GetBytes(communityIconSvg)),
                "/releases/download/io.github.demo.outlook-1.0.8/readme.en.md" =>
                    ("text/markdown; charset=utf-8",
                        Encoding.UTF8.GetBytes("# Outlook Connector\n\nSLSA provenance verified community extension.")),
                "/releases/download/io.github.demo.outlook-1.0.8/io.github.demo.outlook-1.0.8.zip" =>
                    ("application/zip", outlook108Zip),
                "/releases/download/io.github.demo.outlook-1.0.7/io.github.demo.outlook-1.0.7.zip" =>
                    ("application/zip", outlook107Zip),
                "/releases/download/community.revoked-1.0.0/icon.svg" =>
                    ("image/svg+xml", Encoding.UTF8.GetBytes(revokedIconSvg)),
                "/releases/download/community.revoked-1.0.0/community.revoked-1.0.0.zip" =>
                    ("application/zip", revoked100Zip),
                _ when path == $"/releases/download/io.github.demo.outlook/versions.{outlookShardSha[..8]}.json" =>
                    ("application/json", outlookShardBytes),
                _ => null
            };
        });

        await using var manager = harness.CreateManager(
            officialUrl: $"{server.BaseUrl}/releases/download/index/index.json",
            officialPublicKey: publicKey);
        await manager.InitializeAsync(CancellationToken.None);

        // Install community.revoked while revocations.json is still empty.
        var installRevokedTarget = await manager.InstallAsync("community.revoked", preferredSourceId: ModManager.OfficialSourceId);
        Assert.That(installRevokedTarget.Status, Is.EqualTo(ModOperationStatus.Applied));

        // Publish revocation and refresh via ViewModel/ModPage.
        isRevokedPublished = true;

        using var uiServices = new ServiceCollection()
            .AddSingleton(manager)
            .AddSingleton<IModManager>(manager)
            .AddSingleton(Substitute.For<IModSettingsRegistry>())
            .AddSingleton(new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true })
            .AddSingleton(Substitute.For<INavigationService>())
            .AddSingleton<ModPageViewModel>()
            .BuildServiceProvider();

        var modPage = new ModPage(uiServices);
        var viewModel = modPage.ViewModel;
        var window = new TestShadWindow
        {
            Width = 1200,
            Height = 820,
            RequestedThemeVariant = ThemeVariant.Light,
            Background = Brushes.White,
            Content = modPage
        };

        try
        {
            window.Show();
            await viewModel.RefreshCatalogsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(250);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var officialItem = FindPresentation(viewModel, "everywhere.sample-official");
            var communityItem = FindPresentation(viewModel, "io.github.demo.outlook");
            var revokedItem = FindPresentation(viewModel, "community.revoked");

            var hydratedVersions = await manager.FetchAllVersionsAsync(ModManager.OfficialSourceId, "io.github.demo.outlook");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(officialItem.Verification.IsFirstPartyVerified, Is.True);
                Assert.That(officialItem.Verification.IsTrusted, Is.True);
                Assert.That(officialItem.Verification.Icon, Is.EqualTo(TablerIconKind.RosetteDiscountCheck));

                Assert.That(communityItem.Verification.IsFirstPartyVerified, Is.False);
                Assert.That(communityItem.Verification.IsTrusted, Is.False);
                Assert.That(communityItem.Verification.Icon, Is.EqualTo(TablerIconKind.Users));
                Assert.That(communityItem.IconSource, Does.StartWith($"{server.BaseUrl}/releases/download/io.github.demo.outlook-1.0.8/icon.svg"));
                Assert.That(communityItem.HasProvenance, Is.True);
                Assert.That(communityItem.ProvenanceCommitUrl, Is.EqualTo("https://github.com/Requiem-OvO/EverywhereMod-Outlook/commit/abcdef0123456789abcdef0123456789abcdef01"));
                Assert.That(communityItem.HasAbuseReportUrl, Is.True);
                Assert.That(communityItem.AbuseReportUrl, Does.Contain("mod_id=io.github.demo.outlook").And.Contain("mod_version=1.0.8"));
                Assert.That(hydratedVersions?.Select(v => v.Version), Is.EqualTo(new[] { "1.0.8", "1.0.7" }));

                Assert.That(viewModel.RevokedModsDescriptionKey, Is.Not.Null);
                Assert.That(revokedItem.IsRevoked, Is.True);
                Assert.That(revokedItem.CanToggleEnabled, Is.False);
                Assert.That(revokedItem.HasRevocationAdvisoryUrl, Is.True);
            }

            await SaveRenderAsync(window, "modpage-discover.png");
            var loadedCardIcons = modPage
                .GetVisualDescendants()
                .OfType<Image>()
                .Where(static img => img.Name == "ModIconImage" && img.Source is not null)
                .ToArray();
            Assert.That(loadedCardIcons.Length, Is.GreaterThanOrEqualTo(3));

            // Open community detail view and verify SLSA + Report Abuse controls appear in the visual tree.
            viewModel.ActiveDetailMod = communityItem;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(250);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.That(modPage.ActiveDetailView, Is.TypeOf<ModDetailPage>());
            var detailButtons = modPage.ActiveDetailView!
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(static btn => btn.IsVisible)
                .ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(detailButtons.Any(b => Equals(b.CommandParameter, communityItem.ProvenanceCommitUrl)), Is.True);
                Assert.That(detailButtons.Any(b => Equals(b.CommandParameter, communityItem.AbuseReportUrl)), Is.True);
            }

            await SaveRenderAsync(window, "modpage-detail-community.png");

            // Open revoked detail view and verify revocation notice + advisory link.
            viewModel.ActiveDetailMod = revokedItem;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(200);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var revokedButtons = modPage.ActiveDetailView!
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(static btn => btn.IsVisible)
                .ToArray();
            Assert.That(revokedButtons.Any(b => Equals(b.CommandParameter, revokedItem.RevocationAdvisoryUrl)), Is.True);
            await SaveRenderAsync(window, "modpage-detail-revoked.png");

            // Verify install confirmation UI.
            var confirmForm = new ModInstallConfirmForm(
                new ModPageViewModel.ModInstallPlanPreview(
                    HeroPackage: new ModPageViewModel.ModInstallPackageEntry(
                        Id: communityItem.Id,
                        DisplayName: communityItem.DisplayName,
                        Version: "1.0.8",
                        SourceNameKey: ModLocalizedText.CreateSourceDisplayNameKey(ModManager.OfficialSourceId),
                        IconSource: communityItem.IconSource,
                        Size: 512_000,
                        LicenseSpdx: "MIT",
                        SourceBadge: ModPageViewModel.ComputeSourceBadge(ModManager.OfficialSourceId, isSigned: true),
                        PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_CommunityOfficialFeed),
                        TrustIcon: TablerIconKind.Users,
                        TrustToolTipKey: new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed)),
                    Dependencies: [],
                    PendingLicenses: [],
                    HasUnsignedPackages: false),
                manager);
            var confirmWindow = new TestShadWindow
            {
                Width = 540,
                Height = 460,
                RequestedThemeVariant = ThemeVariant.Light,
                Background = Brushes.White,
                Content = confirmForm
            };
            try
            {
                confirmWindow.Show();
                Dispatcher.UIThread.RunJobs();
                confirmWindow.UpdateLayout();

                var visibleTexts = confirmForm
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(static tb => tb.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(tb.Text))
                    .Select(static tb => tb.Text!)
                    .ToArray();
                Assert.That(visibleTexts, Does.Contain(communityItem.DisplayName));
                Assert.That(visibleTexts, Does.Contain(communityItem.Id));
                await SaveRenderAsync(confirmWindow, "modpage-install-confirm.png");
            }
            finally
            {
                confirmWindow.Close();
            }
        }
        finally
        {
            window.Close();
            LocaleManager.CurrentLocale = oldLocale;
        }
    }

    [AvaloniaTest]
    public async Task ModDetailPage_MultiSourceSwitcherLocalZipAdoptionAndSourceChangeConfirm_RendersExpectedViews()
    {
        EnsureApplicationResourcesLoaded();
        var oldLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.ZhHans;

        await using var harness = new PresentationHarness();
        var (officialPriv, officialPub) = ModSignature.GenerateKeyPair();

        var localZip100 = CreateFixtureZipBytes("luoning.grok-oauth", "26.12.6+94ef24e");
        var remoteZip110 = CreateFixtureZipBytes("luoning.grok-oauth", "26.12.11+46dd16f");
        var officialSharedZip = CreateFixtureZipBytes("luoning.grok-oauth", "26.12.10");

        var iconSvg =
            """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="#111827"/><circle cx="32" cy="32" r="14" stroke="#F472B6" stroke-width="5" fill="none"/></svg>""";

        var indexMetadata = new ModIndexMetadata
        {
            Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
            {
                ["integrations"] = new()
                {
                    Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Integrations",
                        ["zh-Hans"] = "第三方集成"
                    }
                }
            }
        };

        var officialUnsigned = new ModIndex
        {
            Format = 2,
            Id = ModManager.OfficialSourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Official Registry",
                ["zh-Hans"] = "Everywhere 官方源"
            },
            GeneratedAt = 1797200100,
            PublicKey = officialPub,
            Metadata = indexMetadata,
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "luoning.grok-oauth",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Grok OAuth",
                        ["zh-Hans"] = "Grok OAuth 认证"
                    },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Connect Grok OAuth provider in Everywhere.",
                        ["zh-Hans"] = "通过 OAuth 方式连接 Grok 模型服务。"
                    },
                    Author = "Luoning77",
                    Icon = "../luoning.grok-oauth/icon.svg",
                    License = new ModIndexLicense { Spdx = "MIT", IsAcceptanceRequired = false },
                    Metadata = new ModIndexItemMetadata { Category = "integrations" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "26.12.10" },
                    TotalVersionCount = 1,
                    Versions =
                    [
                        CreateSignedVersion(
                            "luoning.grok-oauth",
                            "26.12.10",
                            "../luoning.grok-oauth/luoning.grok-oauth-26.12.10.zip",
                            officialSharedZip,
                            officialPriv,
                            readmeRelativePath: "../luoning.grok-oauth/readme.md")
                    ]
                }
            ]
        };

        var customIndex = new ModIndex
        {
            Format = 2,
            Id = "luoning.mods",
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = "Luoning Mods",
                ["zh-Hans"] = "Luoning77 个人源"
            },
            GeneratedAt = 1797200200,
            Metadata = indexMetadata,
            Mods =
            [
                new ModIndexEntry
                {
                    Id = "luoning.grok-oauth",
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Grok OAuth",
                        ["zh-Hans"] = "Grok OAuth 认证"
                    },
                    Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["en"] = "Connect Grok OAuth provider in Everywhere.",
                        ["zh-Hans"] = "通过 OAuth 方式连接 Grok 模型服务。"
                    },
                    Author = "Luoning77",
                    Icon = "../luoning.grok-oauth/icon.svg",
                    License = new ModIndexLicense { Spdx = "MIT", IsAcceptanceRequired = false },
                    Metadata = new ModIndexItemMetadata { Category = "integrations" },
                    Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = "26.12.11+46dd16f" },
                    TotalVersionCount = 1,
                    Versions =
                    [
                        new ModIndexVersion
                        {
                            Version = "26.12.11+46dd16f",
                            PublishedAt = 1797200200,
                            Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "../luoning.grok-oauth/readme.md" },
                            Entry = new UniversalModEntry
                            {
                                Assembly = Path.GetFileName(typeof(ModPagePresentationTests).Assembly.Location),
                                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                                Assemblies = [Path.GetFileName(typeof(ModPagePresentationTests).Assembly.Location)],
                                Framework = "net11.0",
                                ModApiVersion = "[1.0.0,2.0.0)"
                            },
                            Artifact = new ModArtifact
                            {
                                Url = "../luoning.grok-oauth/luoning.grok-oauth-26.12.11.zip",
                                Size = remoteZip110.LongLength,
                                Sha256 = Convert.ToHexStringLower(SHA256.HashData(remoteZip110))
                            }
                        }
                    ]
                }
            ]
        };

        var officialBytes = SerializeIndexBytes(officialUnsigned with { Signature = ModSignature.SignIndex(officialUnsigned, officialPriv) });
        var customBytes = SerializeIndexBytes(customIndex);

        using var server = new LoopbackStaticServer(path => path switch
        {
            "/official/index.json" => ("application/json", officialBytes),
            "/custom/index.json" => ("application/json", customBytes),
            "/official/luoning.grok-oauth/icon.svg" or "/custom/luoning.grok-oauth/icon.svg" =>
                ("image/svg+xml", Encoding.UTF8.GetBytes(iconSvg)),
            "/official/luoning.grok-oauth/readme.md" or "/custom/luoning.grok-oauth/readme.md" =>
                ("text/markdown; charset=utf-8",
                    Encoding.UTF8.GetBytes("# Grok OAuth\n\n支持通过深链一键安装、自动跟踪更新以及在多个模组源之间自由切换。")),
            "/official/luoning.grok-oauth/luoning.grok-oauth-26.12.10.zip" => ("application/zip", officialSharedZip),
            "/custom/luoning.grok-oauth/luoning.grok-oauth-26.12.11.zip" => ("application/zip", remoteZip110),
            _ => null
        });

        await using var manager = harness.CreateManager(
            officialUrl: $"{server.BaseUrl}/official/index.json",
            officialPublicKey: officialPub);
        await manager.InitializeAsync(CancellationToken.None);

        var addCustomResult = await manager.AddCustomSourceAsync(
            $"{server.BaseUrl}/custom/index.json",
            id: "luoning.mods",
            mirrors: null,
            isUntrustedConfirmed: true);
        Assert.That(addCustomResult.Status, Is.EqualTo(ModOperationStatus.Applied));

        // 1. Import older local zip version (26.12.6+94ef24e).
        var tempZipPath = Path.Combine(harness.Root, "luoning.grok-oauth-26.12.6.zip");
        await File.WriteAllBytesAsync(tempZipPath, localZip100);
        var importResult = await manager.ImportZipAsync(tempZipPath);
        Assert.That(importResult.Status, Is.EqualTo(ModOperationStatus.Applied));

        using var uiServices = new ServiceCollection()
            .AddSingleton(manager)
            .AddSingleton<IModManager>(manager)
            .AddSingleton(Substitute.For<IModSettingsRegistry>())
            .AddSingleton(new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true })
            .AddSingleton(Substitute.For<INavigationService>())
            .AddSingleton<ModPageViewModel>()
            .BuildServiceProvider();

        var modPage = new ModPage(uiServices);
        var viewModel = modPage.ViewModel;
        var window = new TestShadWindow
        {
            Width = 1120,
            Height = 760,
            RequestedThemeVariant = ThemeVariant.Dark,
            Background = new SolidColorBrush(Color.Parse("#0D0F14")),
            Content = modPage
        };

        try
        {
            window.Show();
            await viewModel.RefreshCatalogsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(250);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var localModItem = FindPresentation(viewModel, "luoning.grok-oauth");
            viewModel.ActiveDetailMod = localModItem;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(250);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.That(modPage.ActiveDetailView, Is.TypeOf<ModDetailPage>());
            var detailPage = (ModDetailPage)modPage.ActiveDetailView!;
            var visibleTexts = detailPage
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(static tb => tb.IsVisible && !string.IsNullOrWhiteSpace(tb.Text))
                .Select(static tb => tb.Text!)
                .ToArray();
            Assert.That(visibleTexts, Does.Contain(LocaleKey.ModPage_Notice_LocalZipUpdateAvailable_Title.I18N()));

            var switcherButton = detailPage
                .GetVisualDescendants()
                .OfType<Button>()
                .FirstOrDefault(static btn => btn.Name == "ModSourceSwitcherButton" && btn.IsVisible);
            if (switcherButton?.Flyout is not { } flyout)
            {
                Assert.Fail("Expected visible ModSourceSwitcherButton with attached Flyout.");
                return;
            }

            if (viewModel.ActiveDetail is ModPageViewModel.LoadedModDetailState loadedState)
            {
                Assert.That(loadedState.SourceOptions.Count, Is.GreaterThanOrEqualTo(3));
                Assert.That(loadedState.SourceOptions[0].IsCurrent, Is.True);
                Assert.That(loadedState.SourceOptions[0].SourceId, Is.EqualTo(ModStateRecord.LocalZipSourceId));
            }
            else
            {
                Assert.Fail("Expected LoadedModDetailState for localModItem.");
                return;
            }

            await SaveRenderAsync(window, "mod-detail-local-zip-adoption.png");

            // 2. Open the multi-source switcher flyout and capture the overlay.
            flyout.ShowAt(switcherButton);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(250);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            await SaveRenderAsync(window, "mod-detail-multi-source-flyout.png");
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();

            // 3. Render install confirmation dialogs in dialog chrome across scenarios and narrow width.
            async Task RenderConfirmDialogAsync(
                ModPageViewModel.ModInstallPlanPreview preview,
                string? expectedText,
                string expectedPrimaryButtonText,
                string outputFileName,
                double windowWidth = 548,
                double windowHeight = 520,
                string? expectedTitleText = null,
                bool expectUnsignedRiskHidden = false,
                IReadOnlyList<string>? extraExpectedTexts = null)
            {
                var confirmForm = new ModInstallConfirmForm(preview, manager);
                Assert.That(confirmForm.PrimaryButtonText, Is.EqualTo(expectedPrimaryButtonText));
                if (expectedTitleText is not null)
                {
                    Assert.That(confirmForm.TitleText, Is.EqualTo(expectedTitleText));
                }

                var titleBlock = new TextBlock
                {
                    Text = confirmForm.TitleText,
                    FontSize = 18,
                    FontWeight = FontWeight.Bold
                };
                DockPanel.SetDock(titleBlock, Dock.Top);

                var cancelButton = new Button
                {
                    MinWidth = 80,
                    Content = LocaleKey.Common_Cancel.I18N()
                };
                cancelButton.Classes.Add("Outline");

                var primaryButton = new Button
                {
                    MinWidth = 80,
                    Content = confirmForm.PrimaryButtonText
                };
                primaryButton.Classes.Add("Primary");

                var buttonRow = new StackPanel
                {
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    Spacing = 8,
                    Children = { cancelButton, primaryButton }
                };
                DockPanel.SetDock(buttonRow, Dock.Bottom);

                var dialogShell = new DockPanel
                {
                    Margin = new Thickness(24),
                    VerticalSpacing = 16,
                    Children = { titleBlock, buttonRow, confirmForm }
                };

                var confirmWindow = new TestShadWindow
                {
                    Width = windowWidth,
                    Height = windowHeight,
                    RequestedThemeVariant = ThemeVariant.Dark,
                    Background = new SolidColorBrush(Color.Parse("#0D0F14")),
                    Content = dialogShell
                };
                try
                {
                    confirmWindow.Show();
                    Dispatcher.UIThread.RunJobs();
                    confirmWindow.UpdateLayout();

                    var confirmTexts = confirmForm
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(static tb => tb.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(tb.Text))
                        .Select(static tb => tb.Text!)
                        .ToArray();
                    if (expectedText is not null)
                    {
                        Assert.That(confirmTexts, Does.Contain(expectedText));
                    }

                    if (extraExpectedTexts is not null)
                    {
                        foreach (var extra in extraExpectedTexts)
                        {
                            Assert.That(confirmTexts, Does.Contain(extra));
                        }
                    }

                    if (expectUnsignedRiskHidden)
                    {
                        Assert.That(confirmTexts, Does.Not.Contain(LocaleKey.ModPage_ConfirmInstall_UnsignedRiskLine.I18N()));
                    }

                    await SaveRenderAsync(confirmWindow, outputFileName);
                }
                finally
                {
                    confirmWindow.Close();
                }
            }

            var unsignedSourceChangePreview = new ModPageViewModel.ModInstallPlanPreview(
                HeroPackage: new ModPageViewModel.ModInstallPackageEntry(
                    Id: "luoning.grok-oauth",
                    DisplayName: "Grok OAuth 认证",
                    Version: "26.12.11+46dd16f",
                    SourceNameKey: new DirectLocaleKey("Luoning77 个人源"),
                    Size: 884_000,
                    SourceBadge: ModPageViewModel.ComputeSourceBadge("luoning.custom", isSigned: false),
                    PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_ThirdParty),
                    TrustIcon: TablerIconKind.ShieldExclamation,
                    TrustToolTipKey: new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Verification_UnsignedSource,
                        new DirectLocaleKey("Luoning77 个人源")),
                    IsTrustWarning: true,
                    PreviousVersion: "26.12.6+94ef24e",
                    PreviousSourceNameKey: ModLocalizedText.CreateSourceDisplayNameKey(ModStateRecord.LocalZipSourceId)),
                Dependencies: [],
                PendingLicenses: [],
                HasUnsignedPackages: true,
                NewSourceNotice: new ModPageViewModel.ModInstallNewSourceNotice(
                    $"{server.BaseUrl}/custom/index.json",
                    IsSigned: false));

            await RenderConfirmDialogAsync(
                unsignedSourceChangePreview,
                expectedText: LocaleKey.ModPage_ConfirmInstall_UnsignedRiskLine.I18N(),
                expectedPrimaryButtonText: LocaleKey.ModPage_ConfirmInstall_SwitchSourceButton.I18N(),
                outputFileName: "mod-confirm-source-change.png");

            await RenderConfirmDialogAsync(
                new ModPageViewModel.ModInstallPlanPreview(
                    HeroPackage: new ModPageViewModel.ModInstallPackageEntry(
                        Id: "luoning.grok-oauth",
                        DisplayName: "Grok OAuth 认证",
                        Version: "26.12.10",
                        SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                        Size: 842_000,
                        SourceBadge: ModPageViewModel.ComputeSourceBadge(ModManager.OfficialSourceId, isSigned: true),
                        PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Community),
                        TrustIcon: TablerIconKind.Users,
                        TrustToolTipKey: new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed),
                        PreviousVersion: "26.12.6+94ef24e",
                        PreviousSourceNameKey: ModLocalizedText.CreateSourceDisplayNameKey(ModStateRecord.LocalZipSourceId)),
                    Dependencies: [],
                    PendingLicenses: [],
                    HasUnsignedPackages: false),
                expectedText: null,
                expectedPrimaryButtonText: LocaleKey.ModPage_ConfirmInstall_SwitchSourceButton.I18N(),
                outputFileName: "mod-confirm-subscribed-switch.png",
                expectUnsignedRiskHidden: true);

            var heroMitLicense = new ModPageViewModel.ModInstallLicenseEntry(
                "luoning.grok-oauth",
                "MIT",
                "Grok OAuth 认证 v26.12.12（MIT）",
                ModManager.OfficialSourceId,
                "license.txt");
            var depApacheLicense = new ModPageViewModel.ModInstallLicenseEntry(
                "everywhere.oauth-core",
                "Apache-2.0",
                "Everywhere OAuth Core v1.4.0（Apache-2.0）",
                "luoning.custom",
                "apache-license.txt");

            await RenderConfirmDialogAsync(
                new ModPageViewModel.ModInstallPlanPreview(
                    HeroPackage: new ModPageViewModel.ModInstallPackageEntry(
                        Id: "luoning.grok-oauth",
                        DisplayName: "Grok OAuth 认证",
                        Version: "26.12.12",
                        SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                        Size: 912_000,
                        LicenseSpdx: "MIT",
                        SourceBadge: ModPageViewModel.ComputeSourceBadge(ModManager.OfficialSourceId, isSigned: true),
                        PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Community),
                        TrustIcon: TablerIconKind.Users,
                        TrustToolTipKey: new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed),
                        PreviousVersion: "26.12.10"),
                    Dependencies:
                    [
                        new ModPageViewModel.ModInstallDependencyEntry(
                            Id: "everywhere.oauth-core",
                            DisplayName: "Everywhere OAuth Core",
                            IconSource: null,
                            SourceNameKey: new DirectLocaleKey("Luoning77 个人源"),
                            VersionLabel: "v1.4.0",
                            PreviousVersionLabel: null,
                            Action: ModPageViewModel.ModInstallDependencyAction.Install,
                            IsTrustWarning: true,
                            License: depApacheLicense),
                        new ModPageViewModel.ModInstallDependencyEntry(
                            Id: "everywhere.http-toolkit",
                            DisplayName: "Everywhere HTTP Toolkit",
                            IconSource: null,
                            SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                            VersionLabel: "v2.1.0",
                            PreviousVersionLabel: "v2.0.1",
                            Action: ModPageViewModel.ModInstallDependencyAction.Update,
                            IsTrustWarning: false,
                            License: null),
                        new ModPageViewModel.ModInstallDependencyEntry(
                            Id: "everywhere.token-store",
                            DisplayName: "Everywhere Token Store",
                            IconSource: null,
                            SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                            VersionLabel: "v1.0.2",
                            PreviousVersionLabel: null,
                            Action: ModPageViewModel.ModInstallDependencyAction.Enable,
                            IsTrustWarning: false,
                            License: null)
                    ],
                    PendingLicenses: [heroMitLicense, depApacheLicense],
                    HasUnsignedPackages: false),
                expectedText: LocaleKey.ModPage_ConfirmInstall_DependenciesLabel.I18N(),
                expectedPrimaryButtonText: LocaleKey.ModPage_ConfirmInstall_UpdateButton.I18N(),
                outputFileName: "mod-confirm-update-context.png",
                windowHeight: 640,
                expectedTitleText: LocaleKey.ModPage_ConfirmInstall_Title_Update.I18N(),
                expectUnsignedRiskHidden: true,
                extraExpectedTexts:
                [
                    "MIT",
                    LocaleKey.ModPage_ConfirmInstall_LicenseConsentHint.I18N(),
                    "Luoning77 个人源"
                ]);

            await RenderConfirmDialogAsync(
                unsignedSourceChangePreview,
                expectedText: LocaleKey.ModPage_ConfirmInstall_UnsignedRiskLine.I18N(),
                expectedPrimaryButtonText: LocaleKey.ModPage_ConfirmInstall_SwitchSourceButton.I18N(),
                outputFileName: "mod-confirm-narrow.png",
                windowWidth: 380,
                windowHeight: 580);

            var manyDeps = Enumerable.Range(1, 9)
                .Select(static i => new ModPageViewModel.ModInstallDependencyEntry(
                    Id: $"everywhere.dep.{i}",
                    DisplayName: $"Everywhere Dependency Module {i}",
                    IconSource: null,
                    SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                    VersionLabel: $"v1.{i}.0",
                    PreviousVersionLabel: null,
                    Action: ModPageViewModel.ModInstallDependencyAction.Install,
                    IsTrustWarning: false,
                    License: null))
                .ToArray();

            await RenderConfirmDialogAsync(
                new ModPageViewModel.ModInstallPlanPreview(
                    HeroPackage: new ModPageViewModel.ModInstallPackageEntry(
                        Id: "luoning.grok-oauth",
                        DisplayName: "Grok OAuth 认证",
                        Version: "26.12.12",
                        SourceNameKey: new DirectLocaleKey("Everywhere 官方源"),
                        Size: 912_000,
                        SourceBadge: ModPageViewModel.ComputeSourceBadge(ModManager.OfficialSourceId, isSigned: true),
                        PublisherBadgeKey: new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Community),
                        TrustIcon: TablerIconKind.Users,
                        TrustToolTipKey: new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed)),
                    Dependencies: manyDeps,
                    PendingLicenses: [],
                    HasUnsignedPackages: false),
                expectedText: LocaleKey.ModPage_ConfirmInstall_DependenciesLabel.I18N(),
                expectedPrimaryButtonText: LocaleKey.ModPage_InstallButton_Content.I18N(),
                outputFileName: "mod-confirm-many-deps.png",
                windowHeight: 620);
        }
        finally
        {
            window.Close();
            LocaleManager.CurrentLocale = oldLocale;
        }
    }

    [AvaloniaTest]
    public async Task ModPage_RealRegistryFormat2Dist_VerifiesCrossLanguageSignatureAndRendersDiscover()
    {
        var distDir = Environment.GetEnvironmentVariable("EVERYWHERE_E2E_REGISTRY_DIST");
        var publicKey = Environment.GetEnvironmentVariable("EVERYWHERE_E2E_REGISTRY_PUBKEY")?.Trim();
        if (string.IsNullOrWhiteSpace(distDir) || !Directory.Exists(distDir) || string.IsNullOrWhiteSpace(publicKey))
        {
            Assert.Ignore("Set EVERYWHERE_E2E_REGISTRY_DIST and EVERYWHERE_E2E_REGISTRY_PUBKEY to run the cross-repo registry E2E test.");
            return;
        }

        EnsureApplicationResourcesLoaded();
        var oldLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.ZhHans;

        var siteDir = Path.Combine(distDir, "site");
        var releaseAssetsDir = Path.Combine(siteDir, "release-assets");

        using var server = new LoopbackStaticServer(requestPath =>
        {
            const string prefix = "/releases/download/";
            if (!requestPath.StartsWith(prefix, StringComparison.Ordinal)) return null;

            var rest = requestPath[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash <= 0) return null;

            var tag = Uri.UnescapeDataString(rest[..slash]);
            var fileName = Uri.UnescapeDataString(rest[(slash + 1)..]);
            var candidate = tag == "index"
                ? Path.Combine(siteDir, fileName)
                : Path.Combine(releaseAssetsDir, tag, fileName);
            if (!File.Exists(candidate)) return null;

            return (GuessMimeType(fileName), File.ReadAllBytes(candidate));
        });

        await using var harness = new PresentationHarness(hostVersion: "1.0.0-canary.20261208.36");
        await using var manager = harness.CreateManager(
            officialUrl: $"{server.BaseUrl}/releases/download/index/index.json",
            officialPublicKey: publicKey);
        await manager.InitializeAsync(CancellationToken.None);

        using var uiServices = new ServiceCollection()
            .AddSingleton(manager)
            .AddSingleton<IModManager>(manager)
            .AddSingleton(Substitute.For<IModSettingsRegistry>())
            .AddSingleton(new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true })
            .AddSingleton(Substitute.For<INavigationService>())
            .AddSingleton<ModPageViewModel>()
            .BuildServiceProvider();

        var modPage = new ModPage(uiServices);
        var viewModel = modPage.ViewModel;
        var window = new TestShadWindow
        {
            Width = 1280,
            Height = 900,
            RequestedThemeVariant = ThemeVariant.Light,
            Background = Brushes.White,
            Content = modPage
        };

        try
        {
            window.Show();
            await viewModel.RefreshCatalogsCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(350);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var officialSpeech = FindPresentation(viewModel, "everywhere.speech");
            var communityOutlook = FindPresentation(viewModel, "io.github.requiem-ovo.outlook");
            var communityCircle = FindPresentation(viewModel, "atlasfish.circle-capture");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.CatalogErrorSummary, Is.Null.Or.Empty);
                Assert.That(officialSpeech.Verification.IsFirstPartyVerified, Is.True);
                Assert.That(officialSpeech.Verification.Icon, Is.EqualTo(TablerIconKind.RosetteDiscountCheck));

                Assert.That(communityOutlook.Verification.IsFirstPartyVerified, Is.False);
                Assert.That(communityOutlook.Verification.Icon, Is.EqualTo(TablerIconKind.Users));
                Assert.That(communityOutlook.IconSource, Is.Not.Null.And.Not.StartsWith("data:"));
                Assert.That(communityOutlook.HasAbuseReportUrl, Is.True);

                Assert.That(communityCircle.Verification.IsFirstPartyVerified, Is.False);
                Assert.That(communityCircle.Verification.Icon, Is.EqualTo(TablerIconKind.Users));
                Assert.That(communityCircle.IconSource, Does.StartWith($"{server.BaseUrl}/"));
            }

            await SaveRenderAsync(window, "modpage-real-registry-discover.png");

            viewModel.ActiveDetailMod = communityOutlook;
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(300);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.That(modPage.ActiveDetailView, Is.TypeOf<ModDetailPage>());
            await SaveRenderAsync(window, "modpage-real-registry-outlook-detail.png");
        }
        finally
        {
            window.Close();
            LocaleManager.CurrentLocale = oldLocale;
        }
    }

    private static ModPageViewModel.ModItemPresentation FindPresentation(ModPageViewModel viewModel, string modId)
    {
        var installed = viewModel.InstalledSection.Items.FirstOrDefault(item => string.Equals(item.Id, modId, StringComparison.Ordinal));
        if (installed is not null) return installed;

        foreach (var section in viewModel.CategorySections)
        {
            var found = section.Items.FirstOrDefault(item => string.Equals(item.Id, modId, StringComparison.Ordinal));
            if (found is not null) return found;
        }

        throw new AssertionException($"Mod '{modId}' was not found in ModPageViewModel sections.");
    }

    private static void EnsureApplicationResourcesLoaded()
    {
        PluginIconImageLoader.ConfigureSvgSecurity();
        AsyncImageLoader.DefaultDecoders =
        [
            SvgImageDecoder.Shared,
            DefaultBitmapDecoder.Shared
        ];

        var application = Application.Current ?? throw new InvalidOperationException("Avalonia headless application is not initialized.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        EnsureStyleLoaded(application, "avares://LiveMarkdown.Avalonia/Styles.axaml");
        EnsureStyleLoaded(application, "avares://Everywhere.Core/Assets/Styles.axaml");
        EnsureResourceDictionaryLoaded(application, "avares://Everywhere.Core/Assets/Resources.axaml");
        EnsureResourceDictionaryLoaded(application, "avares://Everywhere.Core/Assets/DataTemplates.axaml");
    }

    private static void EnsureStyleLoaded(Application application, string uriText)
    {
        var uri = new Uri(uriText);
        if (application.Styles.OfType<Avalonia.Markup.Xaml.Styling.StyleInclude>().Any(include => include.Source == uri))
        {
            return;
        }

        application.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(uri) { Source = uri });
    }

    private static void EnsureResourceDictionaryLoaded(Application application, string uriText)
    {
        var uri = new Uri(uriText);
        if (application.Resources.MergedDictionaries
            .OfType<Avalonia.Markup.Xaml.Styling.MergeResourceInclude>()
            .Any(include => include.Source == uri))
        {
            return;
        }

        application.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.MergeResourceInclude(uri) { Source = uri });
    }

    private static async Task SaveRenderAsync(Window window, string fileName)
    {
        if (Environment.GetEnvironmentVariable("EVERYWHERE_RENDER_OUTPUT") is not { Length: > 0 } directory)
        {
            return;
        }

        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Task.Delay(350);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Directory.CreateDirectory(directory);
        using var bitmap = window.CaptureRenderedFrame() ?? throw new AssertionException("The window did not produce a rendered frame.");
        bitmap.Save(Path.Combine(directory, fileName), new PngBitmapEncoderOptions());
    }

    private static ModIndexVersion CreateSignedVersion(
        string modId,
        string version,
        string artifactUrl,
        byte[] zipBytes,
        string privateKey,
        string? readmeRelativePath = null,
        ModArtifactProvenance? provenance = null)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        return new ModIndexVersion
        {
            Version = version,
            PublishedAt = 1797200000,
            Readme = readmeRelativePath is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = readmeRelativePath },
            Entry = new UniversalModEntry
            {
                Assembly = Path.GetFileName(typeof(ModPagePresentationTests).Assembly.Location),
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [Path.GetFileName(typeof(ModPagePresentationTests).Assembly.Location)],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)"
            },
            Provenance = provenance,
            Artifact = new ModArtifact
            {
                Url = artifactUrl,
                Size = zipBytes.LongLength,
                Sha256 = sha,
                Signature = ModSignature.SignArtifact(modId, version, sha, zipBytes.LongLength, privateKey)
            }
        };
    }

    private static byte[] SerializeIndexBytes(ModIndex signedIndex)
    {
        using var ms = new MemoryStream();
        ModIndexFile.Write(ms, signedIndex);
        return ms.ToArray();
    }

    private static byte[] SerializeRevocationsBytes(
        string sourceId,
        long generatedAt,
        ModRevocationEntry[] entries,
        string privateKey)
    {
        var signed = ModRevocationListFile.Sign(
            new ModRevocationList
            {
                Id = sourceId,
                GeneratedAt = generatedAt,
                Revocations = entries
            },
            privateKey);
        var tempPath = Path.Combine(Path.GetTempPath(), $"mod-page-rev-{Guid.NewGuid():N}.json");
        try
        {
            ModRevocationListFile.Write(tempPath, signed);
            return File.ReadAllBytes(tempPath);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    private static byte[] CreateFixtureZipBytes(string id, string version)
    {
        var staging = Path.Combine(Path.GetTempPath(), "Everywhere.ModPageTests.Pkg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var assemblyLocation = typeof(ModPagePresentationTests).Assembly.Location;
            var assemblyFileName = Path.GetFileName(assemblyLocation);
            File.Copy(assemblyLocation, Path.Combine(staging, assemblyFileName), overwrite: true);

            var manifest = new ModManifest
            {
                Id = id,
                Version = version,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
                Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Presentation fixture" },
                Entry = new UniversalModEntry
                {
                    Assembly = assemblyFileName,
                    Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                    Assemblies = [assemblyFileName],
                    Framework = "net11.0",
                    ModApiVersion = "[1.0.0,2.0.0)"
                }
            };
            ModManifestFile.Write(staging, manifest);

            using var memory = new MemoryStream();
            ZipFile.CreateFromDirectory(staging, memory);
            return memory.ToArray();
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static string GuessMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".json" => "application/json",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".md" => "text/markdown; charset=utf-8",
        ".zip" => "application/zip",
        _ => "text/plain; charset=utf-8"
    };

    public sealed class TestShadWindow : ShadWindow;

    private sealed class PresentationHarness : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Everywhere.ModPagePresentation.Tests", Guid.NewGuid().ToString("N"));

        private readonly HostServiceContainer _services;
        private readonly HostAssemblyCatalog _catalog;
        private readonly ModHostEnvironment _host;

        public PresentationHarness(string hostVersion = "0.9.0")
        {
            Directory.CreateDirectory(Root);
            _services = new HostServiceContainer(new ServiceCollection().AddSingleton<IList<string>>(_ => new List<string>()));
            _host = new ModHostEnvironment("win-x64", hostVersion, "1.0.0", "net11.0");

            var selfLocation = typeof(ModPagePresentationTests).Assembly.Location;
            var hostPaths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                .Append(typeof(Porta.Pty.IPtyConnection).Assembly.Location)
                .Where(path => !string.Equals(path, selfLocation, StringComparison.OrdinalIgnoreCase) && IsManagedAssembly(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            _catalog = new HostAssemblyCatalog(hostPaths);
        }

        public ModManager CreateManager(string officialUrl, string officialPublicKey) =>
            new(
                _services,
                new ModManagerOptions
                {
                    StateFilePath = Path.Combine(Root, "state", ModStateStore.DefaultFileName),
                    PackageStoreDirectory = Path.Combine(Root, "cache", "packages"),
                    DataDirectory = Path.Combine(Root, "data"),
                    StagingDirectory = Path.Combine(Root, "cache", "staging"),
                    HttpCacheDirectory = Path.Combine(Root, "cache", "http"),
                    HostEnvironment = _host,
                    HostAssemblyCatalog = _catalog,
                    OfficialSourceUrl = officialUrl,
                    OfficialSourceMirrors = string.Empty,
                    OfficialSourcePublicKey = officialPublicKey,
                    BootStabilizationDelay = TimeSpan.Zero,
                    EngineOptions = new ModEngineOptions
                    {
                        CollectionAttempts = 20,
                        CollectionDelay = TimeSpan.FromMilliseconds(25)
                    }
                });

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }

        private static bool IsManagedAssembly(string path)
        {
            try
            {
                AssemblyName.GetAssemblyName(path);
                return true;
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }
    }

    private sealed class LoopbackStaticServer : IDisposable
    {
        public string BaseUrl { get; }

        private readonly HttpListener _listener;
        private readonly Func<string, (string ContentType, byte[] Bytes)?> _resolver;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public LoopbackStaticServer(Func<string, (string ContentType, byte[] Bytes)?> resolver)
        {
            _resolver = resolver;
            var port = AllocateFreePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener = new HttpListener();
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loopTask = Task.Run(() => ServeAsync(_cts.Token));
        }

        private async Task ServeAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                try
                {
                    var path = context.Request.Url?.AbsolutePath ?? "/";
                    if (_resolver(path) is { } asset)
                    {
                        context.Response.StatusCode = 200;
                        context.Response.ContentType = asset.ContentType;
                        context.Response.ContentLength64 = asset.Bytes.LongLength;
                        await context.Response.OutputStream.WriteAsync(asset.Bytes, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        context.Response.StatusCode = 404;
                    }
                }
                catch
                {
                    // Best-effort response closure on request abort.
                }
                finally
                {
                    context.Response.OutputStream.Close();
                }
            }
        }

        private static int AllocateFreePort()
        {
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Close();
            _loopTask.GetAwaiter().GetResult();
            _cts.Dispose();
        }
    }
}
