using Everywhere.Configuration;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Testing;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ViewModels;
using Everywhere.Views.Modding;
using NSubstitute;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Verifies parsing, normalization, and strict HTTPS security boundaries for
/// <c>sylinko-everywhere://mods/add-source</c> protocol URLs.
/// </summary>
public sealed class ModSourceDeepLinkTests
{
    /// <summary>
    /// Valid deep links normalize custom identifiers, split and deduplicate HTTPS mirrors,
    /// and integrate cleanly with <see cref="AddModSourceForm.ParseMirrors"/>.
    /// </summary>
    [Test]
    public void TryParse_ValidDeepLinkWithIdAndMirrors_NormalizesAndDeduplicates()
    {
        var rawUrl =
            "SYLINKO-EVERYWHERE://MODS/add-source/" +
            "?url=https%3A%2F%2Fmods.example.com%2Freleases%2Fdownload%2Findex%2Findex.json" +
            "&id=Acme.Community" +
            "&mirror=https%3A%2F%2Fmirror1.example.com%2Findex.json" +
            "&mirrors=https%3A%2F%2Fmirror2.example.com%2Findex.json%2Chttps%3A%2F%2FMIRROR1.example.com%2Findex.json";

        var ok = ModSourceDeepLink.TryParse(rawUrl, out var request);

        Assert.That(ok, Is.True);
        if (request is null)
        {
            Assert.Fail("Expected a parsed ModSourceDeepLinkRequest.");
            return;
        }

        Assert.Multiple(() =>
        {
            Assert.That(request.Url, Is.EqualTo("https://mods.example.com/releases/download/index/index.json"));
            Assert.That(request.CustomId, Is.EqualTo("acme.community"));
            Assert.That(
                request.Mirrors,
                Is.EqualTo(
                    [
                        "https://mirror1.example.com/index.json",
                        "https://mirror2.example.com/index.json"
                    ]));
            Assert.That(
                AddModSourceForm.ParseMirrors(string.Join(", ", request.Mirrors ?? [])),
                Is.EqualTo(request.Mirrors));
        });
    }

    /// <summary>
    /// Non-source routes, non-HTTPS URLs, embedded credentials, local paths, reserved identifiers,
    /// invalid mirrors, and oversized inputs are rejected without throwing.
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
    public void TryParse_InvalidOrUnsafeInputs_ReturnsFalse(string? rawUrl)
    {
        var ok = ModSourceDeepLink.TryParse(rawUrl, out var request);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.False);
            Assert.That(request, Is.Null);
        });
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

        Assert.Multiple(() =>
        {
            Assert.That(ModSourceDeepLink.TryParse(tooManyMirrorsUrl, out _), Is.False);
            Assert.That(ModSourceDeepLink.TryParse(oversizedUrl, out _), Is.False);
        });
    }

    /// <summary>
    /// Verifies that <see cref="ModPageViewModel"/> stores, notifies, consumes once, and re-notifies
    /// pending deep-link requests on the UI thread without holding View or <c>TopLevel</c> state.
    /// </summary>
    [Test]
    public async Task RequestAndConsumePendingAddSourceDeepLink_UpdatesAndClearsPendingStateWithNotifications()
    {
        var mockModManager = Substitute.For<IModManager>();
        mockModManager.LaunchMode.Returns(ModLaunchMode.Normal);
        mockModManager.SafeModeReason.Returns(ModSafeModeReason.None);
        mockModManager.QuarantinedModIds.Returns([]);
        mockModManager.RestartDiagnostics.Returns([]);
        mockModManager.StartupDiagnostics.Returns([]);
        mockModManager.Sources.Returns([]);
        mockModManager.InstalledMods.Returns([]);

        await ModTestHost.RunAsync(async host =>
        {
            await host.DrainUIAsync();
            using var viewModel = new ModPageViewModel(mockModManager, Substitute.For<IModSettingsRegistry>());
            await host.DrainUIAsync();

            var changeCount = 0;
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ModPageViewModel.PendingAddSourceDeepLink))
                {
                    changeCount++;
                }
            };

            var request = new ModSourceDeepLinkRequest("https://example.com/index.json", "acme.source", null);
            viewModel.RequestAddSourceFromDeepLink(request);
            Assert.That(viewModel.PendingAddSourceDeepLink, Is.EqualTo(request));
            Assert.That(changeCount, Is.EqualTo(1));

            var consumed = viewModel.ConsumePendingAddSourceDeepLink();
            Assert.That(consumed, Is.EqualTo(request));
            Assert.That(viewModel.PendingAddSourceDeepLink, Is.Null);
            Assert.That(changeCount, Is.EqualTo(2));
            Assert.That(viewModel.ConsumePendingAddSourceDeepLink(), Is.Null);

            viewModel.RequestAddSourceFromDeepLink(request);
            Assert.That(viewModel.PendingAddSourceDeepLink, Is.EqualTo(request));
            Assert.That(changeCount, Is.EqualTo(3));
        });
    }
}
