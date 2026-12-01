using System.Net;
using System.Text.Json;
using Everywhere.Common;

namespace Everywhere.Core.Tests.Common.SoftwareUpdate;

[TestFixture]
public sealed class DownloadServiceReleaseSourceTests
{
    [TestCase(UpdateChannel.Stable, "v99.0.0")]
    [TestCase(UpdateChannel.Canary, "v99.0.0-canary.1")]
    public async Task ReleaseDetails_WhenResolvingLatestAndExactTag_PreservesRoutingAndAssetIdentity(UpdateChannel channel, string tag)
    {
        using var factory = new ReleaseClientFactory(JsonSerializer.Serialize(new
        {
            tag_name = tag,
            published_at = "2026-10-29T00:00:00Z",
            assets = new[] { new { name = "package.zip", digest = "digest", size = 123 } }
        }));
        var source = new TestDownloadServiceReleaseSource(factory);

        var latest = await source.GetReleaseAsync(channel, null, CancellationToken.None);
        var exact = await source.GetReleaseAsync(channel, latest.Tag, CancellationToken.None);
        var recovered = source.ResolveAsset(channel, latest.Tag,
            new UpdateAssetMetadata(latest.Asset.Name, latest.Asset.Digest, latest.Asset.Size));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exact, Is.EqualTo(latest));
            Assert.That(recovered, Is.EqualTo(latest.Asset));
            Assert.That(latest.Asset.ProxyDownloadUrl,
                Is.EqualTo($"https://download.sylinko.com/download?product=everywhere&os=Test&channel={channel}&type=test&version={tag}"));
            Assert.That(latest.Asset.DirectDownloadUrl,
                Is.EqualTo($"https://github.com/Sylinko/Everywhere/releases/download/{tag}/package.zip"));
            Assert.That(factory.Requests, Is.EqualTo(new[]
            {
                ($"https://download.sylinko.com/api?product=everywhere&channel={channel}", true),
                ($"https://download.sylinko.com/api?product=everywhere&channel={channel}&version={tag}", false)
            }));
        }
    }

    [Test]
    public async Task ReleaseDetails_WhenExactTagDiffers_RejectsInconsistentRelease()
    {
        using var factory = new ReleaseClientFactory("""{"tag_name":"v99.0.0"}""");
        var source = new TestDownloadServiceReleaseSource(factory);

        await Assert.ThrowsAsync<SoftwareUpdateConsistencyException>(() =>
            source.GetReleaseAsync(UpdateChannel.Stable, "v98.0.0", CancellationToken.None));
    }

    [Test]
    public async Task History_WhenRowsAreIncompatible_KeepsOnlyMatchingChannelAndVersion()
    {
        using var factory = new ReleaseClientFactory(JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            product = "everywhere",
            channel = "Stable",
            releases = new[]
            {
                HistoryRow("99.0.0", "v99.0.0", "Stable"),
                HistoryRow("98.0.0", "v97.0.0", "Stable"),
                HistoryRow("99.0.1-canary.1", "v99.0.1-canary.1", "Canary")
            }
        }));
        var source = new TestDownloadServiceReleaseSource(factory);

        var history = await source.GetHistoryAsync(UpdateChannel.Stable, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(history.Select(release => release.Tag), Is.EqualTo(new[] { "v99.0.0" }));
            Assert.That(history.Single().Notes, Is.EqualTo("Release notes"));
            Assert.That(factory.Requests.Single(),
                Is.EqualTo(("https://download.sylinko.com/versions?product=everywhere&channel=Stable&limit=50", true)));
        }
    }

    [TestCase(2, "everywhere", "Stable")]
    [TestCase(1, "another-product", "Stable")]
    [TestCase(1, "everywhere", "Canary")]
    public async Task History_WhenEnvelopeDoesNotMatchRequest_RejectsResponse(int schemaVersion, string product, string channel)
    {
        using var factory = new ReleaseClientFactory(JsonSerializer.Serialize(new { schemaVersion, product, channel, releases = new object[0] }));
        var source = new TestDownloadServiceReleaseSource(factory);

        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetHistoryAsync(UpdateChannel.Stable, CancellationToken.None));
    }

    private static object HistoryRow(string version, string tagName, string channel)
    {
        return new
        {
            version,
            tagName,
            channel,
            publishedAt = "2026-10-29T00:00:00Z",
            releaseUrl = $"https://github.com/Sylinko/Everywhere/releases/tag/{tagName}",
            releaseNotes = "Release notes"
        };
    }

    private sealed class ReleaseClientFactory(string json) : HttpMessageHandler, IHttpClientFactory
    {
        public List<(string Url, bool HasNoCache)> Requests { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.RequestUri?.AbsoluteUri ?? string.Empty, request.Headers.CacheControl?.NoCache == true));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}