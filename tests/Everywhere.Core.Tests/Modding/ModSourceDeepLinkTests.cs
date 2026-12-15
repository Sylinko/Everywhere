using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Testing;
using Everywhere.Navigation;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ViewModels;
using Everywhere.Views.Modding;
using NSubstitute;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Verifies parsing, normalization, route conversion, and strict HTTPS security boundaries for
/// <c>sylinko-everywhere://mods/...</c> protocol URLs, as well as missing-source notices on <see cref="ModPageViewModel"/>.
/// </summary>
public sealed class ModSourceDeepLinkTests
{
    /// <summary>
    /// Valid <c>add-source</c> deep links normalize custom identifiers, split and deduplicate HTTPS mirrors,
    /// emit canonical internal navigation routes, and integrate cleanly with <see cref="AddModSourceForm.ParseMirrors"/>.
    /// </summary>
    [Test]
    public void TryParse_ValidAddSourceDeepLink_NormalizesAndBuildsNavigationRoute()
    {
        var rawUrl =
            "SYLINKO-EVERYWHERE://MODS/add-source/" +
            "?url=https%3A%2F%2Fmods.example.com%2Freleases%2Fdownload%2Findex%2Findex.json" +
            "&id=Acme.Community" +
            "&mirror=https%3A%2F%2Fmirror1.example.com%2Findex.json" +
            "&mirrors=https%3A%2F%2Fmirror2.example.com%2Findex.json%2Chttps%3A%2F%2FMIRROR1.example.com%2Findex.json";

        var ok = ModDeepLink.TryParse(rawUrl, out var request);

        Assert.That(ok, Is.True);
        if (request is not ModAddSourceDeepLinkRequest addRequest)
        {
            Assert.Fail("Expected a parsed ModAddSourceDeepLinkRequest.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(addRequest.Url, Is.EqualTo("https://mods.example.com/releases/download/index/index.json"));
            Assert.That(addRequest.CustomId, Is.EqualTo("acme.community"));
            Assert.That(
                addRequest.Mirrors,
                Is.EqualTo(
                    [
                        "https://mirror1.example.com/index.json",
                        "https://mirror2.example.com/index.json"
                    ]));
            Assert.That(
                AddModSourceForm.ParseMirrors(string.Join(", ", addRequest.Mirrors ?? [])),
                Is.EqualTo(addRequest.Mirrors));
            Assert.That(addRequest.ToNavigationRoute(), Does.StartWith("ModPage/add-source?url="));
            Assert.That(addRequest.ToNavigationRoute(), Does.Contain("id=acme.community"));
        }
    }

    /// <summary>
    /// Valid <c>open/&lt;modId&gt;</c> and <c>install/&lt;modId&gt;</c> deep links normalize identifiers,
    /// validate optional fallback HTTPS source + mirrors + SemVer versions, and build canonical navigation routes.
    /// </summary>
    [Test]
    public void TryParse_ValidOpenAndInstallDeepLinks_NormalizeAndBuildNavigationRoutes()
    {
        var openUrl =
            "sylinko-everywhere://mods/open/Acme.Weather" +
            "?sourceUrl=https%3A%2F%2Fmods.example.com%2Findex.json" +
            "&mirror=https%3A%2F%2Fcdn.example.com%2Findex.json";
        var installUrl =
            "sylinko-everywhere://mods/install/Acme.Weather" +
            "?sourceUrl=https%3A%2F%2Fmods.example.com%2Findex.json" +
            "&version=1.2.0";
        var channelUrl =
            "sylinko-everywhere://mods/install/Acme.Weather" +
            "?sourceUrl=https%3A%2F%2Fmods.example.com%2Findex.json" +
            "&channel=Canary";

        var openOk = ModDeepLink.TryParse(openUrl, out var openRequest);
        var installOk = ModDeepLink.TryParse(installUrl, out var installRequest);
        var channelOk = ModDeepLink.TryParse(channelUrl, out var channelRequest);

        Assert.That(openOk, Is.True);
        Assert.That(installOk, Is.True);
        Assert.That(channelOk, Is.True);
        if (openRequest is not ModOpenDeepLinkRequest open ||
            installRequest is not ModInstallDeepLinkRequest install ||
            channelRequest is not ModInstallDeepLinkRequest channelInstall)
        {
            Assert.Fail("Expected parsed ModOpenDeepLinkRequest and ModInstallDeepLinkRequest instances.");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(open.ModId, Is.EqualTo("acme.weather"));
            Assert.That(open.SourceUrl, Is.EqualTo("https://mods.example.com/index.json"));
            Assert.That(open.Mirrors, Is.EqualTo(["https://cdn.example.com/index.json"]));
            Assert.That(open.ToNavigationRoute(), Does.StartWith("ModPage/open/acme.weather?sourceUrl="));

            Assert.That(install.ModId, Is.EqualTo("acme.weather"));
            Assert.That(install.SourceUrl, Is.EqualTo("https://mods.example.com/index.json"));
            Assert.That(install.Version, Is.EqualTo("1.2.0"));
            Assert.That(install.Channel, Is.Null);
            Assert.That(install.ToNavigationRoute(), Does.StartWith("ModPage/install/acme.weather?sourceUrl="));
            Assert.That(install.ToNavigationRoute(), Does.Contain("version=1.2.0"));

            Assert.That(channelInstall.ModId, Is.EqualTo("acme.weather"));
            Assert.That(channelInstall.Version, Is.Null);
            Assert.That(channelInstall.Channel, Is.EqualTo("canary"));
            Assert.That(channelInstall.ToNavigationRoute(), Does.Contain("channel=canary"));
        }
    }

    /// <summary>
    /// Unknown actions, non-HTTPS URLs, embedded credentials, mirrors without sourceUrl, local paths,
    /// reserved identifiers, invalid mod IDs, and invalid SemVer parameters are rejected without throwing.
    /// </summary>
    [TestCase(null)]
    [TestCase("")]
    [TestCase("sylinko-everywhere://callback?code=oauth123")]
    [TestCase("https://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/other?url=https%3A%2F%2Fexample.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/add-source")]
    [TestCase("sylinko-everywhere://mods/add-source?url=http%3A%2F%2Fexample.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/add-source?url=file%3A%2F%2F%2FC%3A%2Fmods%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/add-source?url=C%3A%5Cmods")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fuser%3Apass%40example.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&id=official")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&id=builtin")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&id=bad%20id!")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&mirror=http%3A%2F%2Fmirror.example.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&mirror=https%3A%2F%2Fu%3Ap%40mirror.example.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/open")]
    [TestCase("sylinko-everywhere://mods/open/bad%20mod%20id!")]
    [TestCase("sylinko-everywhere://mods/open/acme.mod?mirror=https%3A%2F%2Fmirror.example.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/open/acme.mod?sourceUrl=http%3A%2F%2Fexample.com%2Findex.json")]
    [TestCase("sylinko-everywhere://mods/install/acme.mod?version=not-a-semver")]
    [TestCase("sylinko-everywhere://mods/install/acme.mod?channel=bad%20channel!")]
    [TestCase("sylinko-everywhere://mods/install/acme.mod?channel=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [TestCase("sylinko-everywhere://mods/install/acme.mod?version=1.0.0&channel=canary")]
    [TestCase("sylinko-everywhere://mods/install/acme.mod?sourceUrl=https%3A%2F%2Fu%3Ap%40example.com%2Findex.json")]
    public void TryParse_InvalidOrUnsafeInputs_ReturnsFalse(string? rawUrl)
    {
        var ok = ModDeepLink.TryParse(rawUrl, out var request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(request, Is.Null);
        }
    }

    /// <summary>
    /// Rejects deep links carrying more than eight distinct mirrors or exceeding the activation URL budget.
    /// </summary>
    [Test]
    public void TryParse_ExcessiveMirrorsOrLength_ReturnsFalse()
    {
        var nineMirrors = string.Join(
            "&",
            Enumerable.Range(1, 9).Select(i => $"mirror={Uri.EscapeDataString($"https://m{i}.example.com/index.json")}"));
        var tooManyMirrorsUrl = $"sylinko-everywhere://mods/add-source?url=https%3A%2F%2Fexample.com%2Findex.json&{nineMirrors}";
        var oversizedUrl = "sylinko-everywhere://mods/add-source?url=" +
            Uri.EscapeDataString("https://example.com/" + new string('a', UrlCallbackActivationRequest.MaximumUrlLength));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModDeepLink.TryParse(tooManyMirrorsUrl, out _), Is.False);
            Assert.That(ModDeepLink.TryParse(oversizedUrl, out _), Is.False);
        }
    }

    /// <summary>
    /// Verifies that <see cref="ModPageViewModel"/> adds a warning notice when an installed remote mod's
    /// originating source is no longer present in <see cref="IModManager.Sources"/>.
    /// </summary>
    [Test]
    public async Task ModItemPresentation_WhenOriginatingRemoteSourceIsMissing_EmitsMissingSourceNotice()
    {
        var mockModManager = Substitute.For<IModManager>();
        mockModManager.LaunchMode.Returns(ModLaunchMode.Normal);
        mockModManager.SafeModeReason.Returns(ModSafeModeReason.None);
        mockModManager.QuarantinedModIds.Returns([]);
        mockModManager.RevokedModIds.Returns([]);
        mockModManager.RestartDiagnostics.Returns([]);
        mockModManager.StartupDiagnostics.Returns([]);
        mockModManager.Sources.Returns([]);
        mockModManager.InstalledMods.Returns(
        [
            new ModSummary
            {
                Id = "acme.orphan-source",
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Orphan Source Mod" },
                Version = "1.0.0",
                SourceId = "deleted.community.feed",
                IsEnabled = true,
                State = ModState.Active
            }
        ]);

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            var item = viewModel.Discover.InstalledSection.Items.Single();
            var expectedTitle = new DynamicLocaleKey(LocaleKey.ModPage_Notice_MissingSource_Title).ToString();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(item.Notices, Has.Count.EqualTo(1));
                Assert.That(item.Notices[0].IsError, Is.False);
                Assert.That(item.Notices[0].TitleKey.ToString(), Is.EqualTo(expectedTitle));
                Assert.That(item.Notices[0].SummaryKey.ToString(), Does.Contain("deleted.community.feed"));
            }
        });
    }

    /// <summary>
    /// Verifies that opening an unsubscribed remote deep link immediately clears any prior detail view,
    /// enters <see cref="LoadingModDetailState"/>, survives background catalog rebuilds,
    /// and transitions to <see cref="LoadedModDetailState"/> with remote README and preview notice.
    /// </summary>
    [Test]
    public async Task OpenDeepLink_UnsubscribedSource_ShowsSkeletonClearsPriorDetailSurvivesRebuildAndLoadsRemotePreview()
    {
        const string sourceUrl = "https://mods.example.com/index.json";
        const string remoteModId = "acme.remote-demo";
        const string existingModId = "acme.installed";
        const string expectedReadme = "# Remote Demo\n\nLoaded without subscribing.";

        var probeTcs = new TaskCompletionSource<ModRemoteSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockModManager = CreateMockModManager(existingModId);
        mockModManager
            .ProbeRemoteSourceAsync(sourceUrl, Arg.Any<string[]?>(), Arg.Any<CancellationToken>())
            .Returns(_ => probeTcs.Task);

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            viewModel.ActiveDetailMod = viewModel.FindItem(existingModId);
            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadedModDetailState>());

            var context = NavigationContext.Create(
                $"ModPage/open/{remoteModId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}",
                ["open", remoteModId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl]
                });

            var navigationTask = viewModel.OnNavigatedToAsync(context, CancellationToken.None);

            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadingModDetailState>());
            Assert.That(viewModel.ActiveDetail!.TargetModId, Is.EqualTo(remoteModId));
            Assert.That(viewModel.ActiveDetailMod, Is.Null);

            // Background catalog/state updates must not wipe the in-flight loading state.
            mockModManager.StateChanged += Raise.Event<EventHandler>(mockModManager, EventArgs.Empty);
            await host.DrainUIAsync();
            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadingModDetailState>());

            probeTcs.SetResult(CreateSuccessProbeResult(sourceUrl, remoteModId, isSigned: false, expectedReadme));
            await navigationTask;
            await host.DrainUIAsync();

            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadedModDetailState>());
            var loaded = (LoadedModDetailState)viewModel.ActiveDetail!;

            // Subsequent tracked catalog rebuilds must preserve the active ephemeral remote preview.
            mockModManager.StateChanged += Raise.Event<EventHandler>(mockModManager, EventArgs.Empty);
            await host.DrainUIAsync();
            Assert.That(viewModel.ActiveDetail, Is.SameAs(loaded));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(loaded.Mod.Id, Is.EqualTo(remoteModId));
                Assert.That(loaded.Mod.IsEphemeral, Is.True);
                Assert.That(loaded.Mod.CanInstall, Is.True);
                Assert.That(loaded.ReadmeMarkdown, Is.EqualTo(expectedReadme));
                Assert.That(loaded.MetadataFields.Count, Is.GreaterThanOrEqualTo(3));
                Assert.That(loaded.Mod.Notices, Has.Count.EqualTo(1));
                Assert.That(
                    loaded.Mod.Notices[0].TitleKey.ToString(),
                    Is.EqualTo(new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_Title).ToString()));
                Assert.That(loaded.Mod.Notices[0].SummaryKey.ToString(), Does.Contain(sourceUrl));
            }
        });
    }

    /// <summary>
    /// Verifies that navigating back while probing an unsubscribed remote source cancels the loading state token cleanly.
    /// </summary>
    [Test]
    public async Task OpenDeepLink_WhenNavigatedBackDuringLoading_CancelsInFlightProbe()
    {
        const string sourceUrl = "https://mods.example.com/slow-index.json";
        const string remoteModId = "acme.slow-mod";

        var observedToken = CancellationToken.None;
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeTcs = new TaskCompletionSource<ModRemoteSourceProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var mockModManager = CreateMockModManager("acme.installed");
        mockModManager
            .ProbeRemoteSourceAsync(sourceUrl, Arg.Any<string[]?>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                observedToken = callInfo.ArgAt<CancellationToken>(2);
                probeStarted.TrySetResult();
                return probeTcs.Task;
            });

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            var openContext = NavigationContext.Create(
                $"ModPage/open/{remoteModId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}",
                ["open", remoteModId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl]
                });

            var navigationTask = viewModel.OnNavigatedToAsync(openContext, CancellationToken.None);
            await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(observedToken.IsCancellationRequested, Is.False);

            await viewModel.OnNavigatedToAsync(NavigationContext.Empty, CancellationToken.None);
            Assert.That(viewModel.ActiveDetail, Is.Null);
            Assert.That(observedToken.IsCancellationRequested, Is.True);

            probeTcs.TrySetCanceled(observedToken);
            await navigationTask;
            Assert.That(viewModel.ActiveDetail, Is.Null);
        });
    }

    /// <summary>
    /// Verifies that a failed remote preview probe enters <see cref="FailedModDetailState"/>
    /// with technical details and recovers into <see cref="LoadedModDetailState"/> when retried.
    /// </summary>
    [Test]
    public async Task OpenDeepLink_UnsubscribedSource_TransitionsToFailedStateAndRecoversOnRetry()
    {
        const string sourceUrl = "https://mods.example.com/flaky-index.json";
        const string remoteModId = "acme.flaky-mod";

        var attempt = 0;
        var mockModManager = CreateMockModManager("acme.installed");
        mockModManager
            .ProbeRemoteSourceAsync(sourceUrl, Arg.Any<string[]?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                attempt++;
                return attempt == 1
                    ? Task.FromResult(
                        new ModRemoteSourceProbeResult
                        {
                            IsSuccess = false,
                            NormalizedUrl = sourceUrl,
                            ErrorMessage = "HTTP 503 Service Unavailable"
                        })
                    : Task.FromResult(CreateSuccessProbeResult(sourceUrl, remoteModId, isSigned: true, "# Flaky Mod"));
            });

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            var context = NavigationContext.Create(
                $"ModPage/open/{remoteModId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}",
                ["open", remoteModId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl]
                });

            await viewModel.OnNavigatedToAsync(context, CancellationToken.None);
            await host.DrainUIAsync();

            Assert.That(viewModel.ActiveDetail, Is.TypeOf<FailedModDetailState>());
            var failed = (FailedModDetailState)viewModel.ActiveDetail!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(failed.CanRetry, Is.True);
                Assert.That(failed.TechnicalDetail, Is.EqualTo("HTTP 503 Service Unavailable"));
                Assert.That(failed.DescriptionKey.ToString(), Does.Contain(sourceUrl));
            }

            await failed.RetryCommand!.ExecuteAsync(null);
            await host.DrainUIAsync();

            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadedModDetailState>());
            var loaded = (LoadedModDetailState)viewModel.ActiveDetail!;
            Assert.That(loaded.Mod.Id, Is.EqualTo(remoteModId));
            Assert.That(loaded.ReadmeMarkdown, Is.EqualTo("# Flaky Mod"));
        });
    }

    /// <summary>
    /// Verifies that an install deep link targeting an unsubscribed <c>sourceUrl</c> still probes the remote source
    /// even when the mod is already installed locally (regression check for Sylinko/Everywhere#567).
    /// </summary>
    [Test]
    public async Task InstallDeepLink_LocalZipWithUnsubscribedSourceUrl_ProbesRemoteSourceInsteadOfShortCircuiting()
    {
        const string modId = "luoning.grok-oauth";
        const string sourceUrl = "https://mods.example.com/custom-index.json";

        var mockModManager = CreateMockModManager(modId, version: "26.12.6", sourceId: ModStateRecord.LocalZipSourceId);
        mockModManager
            .ProbeRemoteSourceAsync(sourceUrl, Arg.Any<string[]?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(CreateSuccessProbeResult(sourceUrl, modId, isSigned: false, "# Grok OAuth")));

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            var context = NavigationContext.Create(
                $"ModPage/install/{modId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}",
                ["install", modId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl]
                });

            await viewModel.OnNavigatedToAsync(context, CancellationToken.None);
            await host.DrainUIAsync();

            await mockModManager.Received(1).ProbeRemoteSourceAsync(sourceUrl, Arg.Any<string[]?>(), Arg.Any<CancellationToken>());
            if (viewModel.ActiveDetail is not LoadedModDetailState loaded)
            {
                Assert.Fail("Expected LoadedModDetailState for remote preview.");
                return;
            }
            Assert.That(loaded.Mod.IsEphemeral, Is.True);
        });
    }

    /// <summary>
    /// Verifies that an install deep link without a <c>version</c> parameter plans an upgrade when the subscribed
    /// source offers a newer version, and skips planning when already at the equivalent normalized SemVer (ignoring build metadata).
    /// </summary>
    [Test]
    public async Task InstallDeepLink_SubscribedSourceWithoutVersion_UpgradesWhenOutdatedAndSkipsWhenEquivalentWithBuildMetadata()
    {
        const string modId = "luoning.grok-oauth";
        const string sourceId = "luoning.mods";
        const string sourceUrl = "https://mods.example.com/luoning-index.json";

        var index = CreateSimpleCatalogIndex(sourceId, "Luoning Mods", modId, "26.12.11+46dd16f");
        var sourceInfo = new ModSourceInfo
        {
            Id = sourceId,
            Url = sourceUrl,
            IsEnabled = true
        };

        var installedSummary = new ModSummary
        {
            Id = modId,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Grok OAuth" },
            Version = "26.12.6+94ef24e",
            SourceId = ModStateRecord.LocalZipSourceId,
            IsEnabled = true,
            State = ModState.Active
        };

        var mockModManager = CreateMockModManager(modId, "26.12.6+94ef24e", ModStateRecord.LocalZipSourceId);
        mockModManager.Sources.Returns([sourceInfo]);
        mockModManager.InstalledMods.Returns([installedSummary]);
        mockModManager.FetchCatalogsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns([new ModSourceCatalogSnapshot(sourceInfo, index, Error: null)]);
        mockModManager.PlanInstallAsync(
                modId,
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>())
            .Returns(new ModOperationResult { Status = ModOperationStatus.ConfirmationRequired, Message = "confirm-upgrade" });

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await viewModel.RefreshCatalogsCommand.ExecuteAsync(null);
            await host.DrainUIAsync();

            var installContext = NavigationContext.Create(
                $"ModPage/install/{modId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}",
                ["install", modId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl]
                });

            await viewModel.OnNavigatedToAsync(installContext, CancellationToken.None);
            await host.DrainUIAsync();

            await mockModManager.Received(1).PlanInstallAsync(
                modId,
                sourceId,
                versionRange: null,
                channel: "stable",
                Arg.Any<CancellationToken>());

            // Simulate already installed at 26.12.11+46dd16f from luoning.mods; normalized version=26.12.11 must short-circuit as latest.
            mockModManager.ClearReceivedCalls();
            mockModManager.InstalledMods.Returns(
            [
                new ModSummary
                {
                    Id = modId,
                    Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Grok OAuth" },
                    Version = "26.12.11+46dd16f",
                    SourceId = sourceId,
                    IsEnabled = true,
                    State = ModState.Active
                }
            ]);
            mockModManager.StateChanged += Raise.Event<EventHandler>(mockModManager, EventArgs.Empty);
            await host.DrainUIAsync();

            var exactNormalizedContext = NavigationContext.Create(
                $"ModPage/install/{modId}?sourceUrl={Uri.EscapeDataString(sourceUrl)}&version=26.12.11",
                ["install", modId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sourceUrl"] = [sourceUrl],
                    ["version"] = ["26.12.11"]
                });
            await viewModel.OnNavigatedToAsync(exactNormalizedContext, CancellationToken.None);
            await host.DrainUIAsync();

            await mockModManager.DidNotReceive().PlanInstallAsync(
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// Verifies that mods listed across multiple subscribed sources stay visible under every matching source filter,
    /// expose selectable options on <see cref="LoadedModDetailState"/>, and keep Option A invariants
    /// for locally imported archives (detail-only Info adoption banner without polluting list update counts or corner warnings).
    /// </summary>
    [Test]
    public async Task MultiSourceCatalog_PreservesAllSourcesForFilteringSwitchingAndLocalZipInfoNotice()
    {
        const string sharedModId = "acme.shared";
        const string localZipModId = "acme.sideloaded";

        var sourceA = new ModSourceInfo { Id = "official", Url = "https://official.example.com/index.json", IsEnabled = true };
        var sourceB = new ModSourceInfo { Id = "custom.feed", Url = "https://custom.example.com/index.json", IsEnabled = true };

        var indexA = CreateSimpleCatalogIndex(sourceA.Id, "Official", sharedModId, "1.0.0", extraModId: localZipModId, extraVersion: "2.0.0");
        var indexB = CreateSimpleCatalogIndex(sourceB.Id, "Custom Feed", sharedModId, "1.2.0");

        var mockModManager = CreateMockModManager(sharedModId, "1.2.0", sourceB.Id);
        mockModManager.Sources.Returns([sourceA, sourceB]);
        mockModManager.InstalledMods.Returns(
        [
            new ModSummary
            {
                Id = sharedModId,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Shared Mod" },
                Version = "1.2.0",
                SourceId = sourceB.Id,
                IsEnabled = true,
                State = ModState.Active
            },
            new ModSummary
            {
                Id = localZipModId,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Sideloaded Mod" },
                Version = "1.0.0",
                SourceId = ModStateRecord.LocalZipSourceId,
                IsEnabled = true,
                State = ModState.Active
            }
        ]);
        mockModManager.FetchCatalogsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(
            [
                new ModSourceCatalogSnapshot(sourceA, indexA, Error: null),
                new ModSourceCatalogSnapshot(sourceB, indexB, Error: null)
            ]);

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await viewModel.RefreshCatalogsCommand.ExecuteAsync(null);
            await host.DrainUIAsync();

            if (viewModel.FindItem(sharedModId) is not { } sharedItem ||
                viewModel.FindItem(localZipModId) is not { } localZipItem)
            {
                Assert.Fail("Expected sharedModId and localZipModId presentations.");
                return;
            }

            using (Assert.EnterMultipleScope())
            {
                // Installed from custom.feed must bind CatalogSource to custom.feed rather than first-seen official.
                Assert.That(sharedItem.CatalogSource?.Id, Is.EqualTo(sourceB.Id));
                Assert.That(sharedItem.CatalogVersion?.Version, Is.EqualTo("1.2.0"));

                // Option A: LocalZip gets detail-only Info guidance, NOT HasUpdate or Warning corner badge.
                Assert.That(localZipItem.HasUpdate, Is.False);
                Assert.That(localZipItem.CornerBadge?.Kind, Is.EqualTo(ModCornerBadgeKind.Active));
                Assert.That(localZipItem.Notices, Has.Count.EqualTo(1));
                Assert.That(localZipItem.Notices[0].IsInfo, Is.True);
                Assert.That(localZipItem.Notices[0].HasAction, Is.True);
                Assert.That(localZipItem.Notices[0].TargetSourceId, Is.EqualTo(sourceA.Id));
            }

            // Mod present in both sources remains visible when filtering by either source.
            viewModel.Discover.SelectedSourceFilter = viewModel.Discover.SourceFilterItems.Single(o => o.Key == sourceA.Id);
            await host.DrainUIAsync();
            Assert.That(viewModel.Discover.CategorySections.SelectMany(s => s.Items).Any(i => i.Id == sharedModId), Is.True);

            viewModel.Discover.SelectedSourceFilter = viewModel.Discover.SourceFilterItems.Single(o => o.Key == sourceB.Id);
            await host.DrainUIAsync();
            Assert.That(viewModel.Discover.CategorySections.SelectMany(s => s.Items).Any(i => i.Id == sharedModId), Is.True);

            viewModel.ActiveDetailMod = sharedItem;
            await host.DrainUIAsync();
            if (viewModel.ActiveDetail is not LoadedModDetailState loaded)
            {
                Assert.Fail("Expected LoadedModDetailState for shared item.");
                return;
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(loaded.CanSwitchSource, Is.True);
                Assert.That(loaded.SourceOptions.Select(static o => o.SourceId), Is.EqualTo(new[] { sourceB.Id, sourceA.Id }));
                Assert.That(loaded.SourceOptions[0].IsCurrent, Is.True);
            }
        });
    }

    // Reproduces the real bug where installed mods could not be opened while the initial catalog skeleton was shown.
    [Test]
    public async Task ViewLoaded_WhenInitialCatalogFetchPending_InstalledModDetailOpensImmediately()
    {
        const string installedModId = "acme.installed";
        var catalogTcs = new TaskCompletionSource<IReadOnlyList<ModSourceCatalogSnapshot>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var mockModManager = CreateMockModManager(installedModId);
        mockModManager
            .FetchCatalogsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ => catalogTcs.Task);

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            var loadTask = viewModel.ViewLoaded(CancellationToken.None);
            Assert.That(loadTask.IsCompleted, Is.True);
            await loadTask;
            Assert.That(viewModel.IsInitialCatalogLoading, Is.True);

            var context = NavigationContext.Create(
                $"ModPage/{installedModId}",
                [installedModId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase));
            await viewModel.OnNavigatedToAsync(context, CancellationToken.None);

            Assert.That(viewModel.ActiveDetailMod, Is.Not.Null);
            Assert.That(viewModel.ActiveDetailMod!.Id, Is.EqualTo(installedModId));
            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadedModDetailState>());

            catalogTcs.SetResult([]);
            await host.DrainUIAsync();
            Assert.That(viewModel.IsInitialCatalogLoading, Is.False);
        });
    }

    // Protects the unified non-blocking mod-open contract: opening an unknown mod during initial catalog loading
    // (or cold-start deep link without sourceUrl) must immediately enter LoadingModDetailState (detail skeleton),
    // transition to FailedModDetailState with Retry when catalog fetch fails offline, and recover on Retry.
    [Test]
    public async Task OpenModDetail_WhenUnknownDuringInitialSkeleton_EntersLoadingThenFailedWithRetryAndRecovers()
    {
        const string installedModId = "acme.installed";
        const string catalogModId = "everywhere.live2d";
        var officialSource = new ModSourceInfo
        {
            Id = ModManager.OfficialSourceId,
            Url = "https://official.example.com/index.json",
            IsEnabled = true
        };

        var initialCatalogTcs = new TaskCompletionSource<IReadOnlyList<ModSourceCatalogSnapshot>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var fetchCallCount = 0;
        var mockModManager = CreateMockModManager(installedModId);
        mockModManager.Sources.Returns([officialSource]);
        mockModManager
            .FetchCatalogsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref fetchCallCount);
                if (call == 1)
                {
                    return initialCatalogTcs.Task;
                }

                var index = CreateSimpleCatalogIndex(officialSource.Id, "Everywhere Official", catalogModId, "1.3.0");
                return Task.FromResult<IReadOnlyList<ModSourceCatalogSnapshot>>(
                [
                    new ModSourceCatalogSnapshot(officialSource, index, Error: null)
                ]);
            });

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(
                mockModManager,
                Substitute.For<IModSettingsRegistry>(),
                new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
                Substitute.For<INavigationService>());
            await host.DrainUIAsync();

            await viewModel.ViewLoaded(CancellationToken.None);
            Assert.That(viewModel.IsInitialCatalogLoading, Is.True);

            var plainRouteContext = NavigationContext.Create(
                $"ModPage/{catalogModId}",
                [catalogModId],
                new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase));
            var navTask = viewModel.OnNavigatedToAsync(plainRouteContext, CancellationToken.None);

            // Must enter LoadingModDetailState immediately without waiting for initialCatalogTcs.
            Assert.That(viewModel.ActiveDetail, Is.TypeOf<LoadingModDetailState>());
            Assert.That(viewModel.ActiveDetail!.TargetModId, Is.EqualTo(catalogModId));

            // Simulate offline failure on initial catalog fetch.
            initialCatalogTcs.SetResult(
            [
                new ModSourceCatalogSnapshot(officialSource, Index: null, Error: "Network unreachable")
            ]);
            await navTask;
            await host.DrainUIAsync();

            if (viewModel.ActiveDetail is not FailedModDetailState failed)
            {
                Assert.Fail("Expected FailedModDetailState when initial catalog fetch fails offline.");
                return;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failed.CanRetry, Is.True);
                Assert.That(failed.TechnicalDetail, Does.Contain("Network unreachable"));
            }

            // Clicking Retry forces a catalog refresh and resolves into LoadedModDetailState.
            await failed.RetryCommand!.ExecuteAsync(null);
            await host.DrainUIAsync();

            if (viewModel.ActiveDetail is not LoadedModDetailState loaded)
            {
                Assert.Fail("Expected LoadedModDetailState after Retry succeeds.");
                return;
            }

            Assert.That(loaded.Mod.Id, Is.EqualTo(catalogModId));
            Assert.That(loaded.Mod.Version, Is.EqualTo("1.3.0"));
        });
    }

    private static ModIndex CreateSimpleCatalogIndex(
        string sourceId,
        string title,
        string modId,
        string version,
        string? extraModId = null,
        string? extraVersion = null)
    {
        ModIndexEntry BuildEntry(string id, string ver) => new()
        {
            Id = id,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Test mod." },
            Author = "Tester",
            Metadata = new ModIndexItemMetadata { Category = "tools" },
            Channels = new Dictionary<string, string>(StringComparer.Ordinal) { ["stable"] = ver },
            Versions =
            [
                new ModIndexVersion
                {
                    Version = ver,
                    PublishedAt = 1797200000,
                    Artifact = new ModArtifact
                    {
                        Url = $"https://mods.example.com/{id}-{ver}.zip",
                        Size = 1024,
                        Sha256 = "0123456789abcdef"
                    },
                    Entry = new UniversalModEntry
                    {
                        Assembly = "Acme.Test.dll",
                        Type = "Acme.Test.Entry",
                        Assemblies = ["Acme.Test.dll"],
                        Framework = "net11.0",
                        ModApiVersion = "[1.0.0,2.0.0)"
                    }
                }
            ]
        };

        var mods = extraModId is not null && extraVersion is not null
            ? new[] { BuildEntry(modId, version), BuildEntry(extraModId, extraVersion) }
            : [BuildEntry(modId, version)];

        return new ModIndex
        {
            Format = 2,
            Id = sourceId,
            Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = title },
            Metadata = new ModIndexMetadata
            {
                Categories = new Dictionary<string, ModIndexDeclaration>(StringComparer.Ordinal)
                {
                    ["tools"] = new() { Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Tools" } }
                }
            },
            Mods = mods
        };
    }

    private static IModManager CreateMockModManager(
        string installedModId,
        string version = "1.0.0",
        string sourceId = "builtin")
    {
        var mockModManager = Substitute.For<IModManager>();
        mockModManager.LaunchMode.Returns(ModLaunchMode.Normal);
        mockModManager.SafeModeReason.Returns(ModSafeModeReason.None);
        mockModManager.QuarantinedModIds.Returns([]);
        mockModManager.RevokedModIds.Returns([]);
        mockModManager.RestartDiagnostics.Returns([]);
        mockModManager.StartupDiagnostics.Returns([]);
        mockModManager.Sources.Returns([]);
        mockModManager.InstalledMods.Returns(
        [
            new ModSummary
            {
                Id = installedModId,
                Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Installed Mod" },
                Version = version,
                SourceId = sourceId,
                IsEnabled = true,
                State = ModState.Active
            }
        ]);
        return mockModManager;
    }

    private static ModRemoteSourceProbeResult CreateSuccessProbeResult(
        string sourceUrl,
        string modId,
        bool isSigned,
        string readmeMarkdown)
    {
        var entry = new ModIndexEntry
        {
            Id = modId,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Remote Demo Mod" },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Previewed remote mod." },
            Author = "Acme",
            Versions =
            [
                new ModIndexVersion
                {
                    Version = "1.2.3",
                    PublishedAt = 1797200000,
                    Readme = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "readme.md" },
                    Artifact = new ModArtifact
                    {
                        Url = "https://mods.example.com/acme.remote-demo-1.2.3.zip",
                        Size = 1024,
                        Sha256 = "abc"
                    },
                    Entry = new UniversalModEntry
                    {
                        Assembly = "Acme.RemoteDemo.dll",
                        Type = "Acme.RemoteDemo.ModEntry",
                        Assemblies = ["Acme.RemoteDemo.dll"],
                        Framework = "net11.0",
                        ModApiVersion = "[1.0.0,2.0.0)"
                    }
                }
            ]
        };

        return new ModRemoteSourceProbeResult
        {
            IsSuccess = true,
            NormalizedUrl = sourceUrl,
            SuggestedSourceId = "mods.example.com",
            IsSigned = isSigned,
            ActiveIndexUri = new Uri(sourceUrl),
            DocumentReader = (docRef, _) => Task.FromResult<string?>(string.Equals(docRef, "readme.md", StringComparison.Ordinal) ? readmeMarkdown : null),
            Index = new ModIndex
            {
                Format = 2,
                Id = "mods.example.com",
                Title = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Acme Remote Feed" },
                Mods = [entry]
            }
        };
    }
}
