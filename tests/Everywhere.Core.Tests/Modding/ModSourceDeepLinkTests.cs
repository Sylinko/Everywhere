using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Management;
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

        var openOk = ModDeepLink.TryParse(openUrl, out var openRequest);
        var installOk = ModDeepLink.TryParse(installUrl, out var installRequest);

        Assert.That(openOk, Is.True);
        Assert.That(installOk, Is.True);
        if (openRequest is not ModOpenDeepLinkRequest open || installRequest is not ModInstallDeepLinkRequest install)
        {
            Assert.Fail("Expected parsed ModOpenDeepLinkRequest and ModInstallDeepLinkRequest.");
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
            Assert.That(install.ToNavigationRoute(), Does.StartWith("ModPage/install/acme.weather?sourceUrl="));
            Assert.That(install.ToNavigationRoute(), Does.Contain("version=1.2.0"));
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

            var item = viewModel.InstalledSection.Items.Single();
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
}
