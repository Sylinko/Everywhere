using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Everywhere.Common;
using ZLinq;

namespace Everywhere.Linux.Common;

/// <summary>
/// Discovers Linux releases while leaving installation to the terminal package manager.
/// </summary>
public sealed class LinuxUpdateReleaseSource(IHttpClientFactory httpClientFactory) : IUpdateReleaseSource
{
    /// <summary>
    /// Identifies the official download service hosting release metadata.
    /// </summary>
    public const string UpdateServiceBaseUrl = "https://download.sylinko.com";

    /// <summary>
    /// Identifies the official application release source.
    /// </summary>
    public const string ReleaseRepository = "Sylinko/Everywhere";

    private static string OsIdentifier => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "Linux-x64",
        Architecture.Arm64 => "Linux-arm64",
        _ => throw new PlatformNotSupportedException("No Everywhere package is published for this architecture.")
    };

    /// <inheritdoc />
    public async Task<SoftwareUpdateMetadata> GetReleaseAsync(UpdateChannel channel, string? fullTag, CancellationToken cancellationToken)
    {
        var releases = await GetReleasesAsync(channel, cancellationToken);
        var release = fullTag is null
            ? releases.MaxBy(item => item.Metadata.Version)
            : releases.FirstOrDefault(item => item.Metadata.Tag == fullTag);
        return release?.Metadata ?? throw new SoftwareUpdateConsistencyException("No compatible published Linux release was found.");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SoftwareUpdateRelease>> GetHistoryAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        var releases = await GetReleasesAsync(channel, cancellationToken);
        return releases.AsValueEnumerable()
            .Select(release => new SoftwareUpdateRelease(
                release.Metadata.Tag,
                release.Metadata.PublishedAt,
                release.ReleaseUri,
                release.Notes))
            .ToArray();
    }

    /// <inheritdoc />
    public SoftwareUpdateMetadata.UpdateAsset ResolveAsset(UpdateChannel channel, string tag, UpdateAssetMetadata asset)
    {
        var url = $"https://github.com/{ReleaseRepository}/releases/download/{tag}/{asset.Name}";
        return new SoftwareUpdateMetadata.UpdateAsset(asset.Name, asset.Digest, asset.Size, url, url);
    }

    private async Task<IReadOnlyList<PublishedRelease>> GetReleasesAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        using var client = httpClientFactory.CreateClient();
        var releases = new List<PublishedRelease>();
        SemanticVersion? latestVersion = null;

        var requestUrl = $"{UpdateServiceBaseUrl}/releases?product=everywhere&channel={Uri.EscapeDataString(channel.ToString().ToLowerInvariant())}";
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        request.Headers.UserAgent.ParseAdd("Everywhere-Linux-Updater");

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Expected a release array.");
        }

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draftProperty) && draftProperty.GetBoolean())
            {
                continue;
            }

            var tag = item.GetProperty("tag_name").GetString();
            if (tag is null || !SemanticVersion.TryParse(tag.TrimStart('v'), out var version) || version.Channel != channel)
            {
                continue;
            }

            var isPrerelease = item.TryGetProperty("prerelease", out var prereleaseProperty) && prereleaseProperty.GetBoolean();
            if (isPrerelease != (channel != UpdateChannel.Stable))
            {
                continue;
            }

            if (latestVersion is null || version > latestVersion)
            {
                latestVersion = version;
            }

            var assetName = $"Everywhere-{OsIdentifier}-v{version}.tar.zst";
            var assets = item.GetProperty("assets")
                .EnumerateArray()
                .AsValueEnumerable()
                .Where(asset =>
                    asset.GetProperty("name").GetString() == assetName
                    && (!asset.TryGetProperty("state", out var stateProperty) || stateProperty.GetString() == "uploaded"))
                .ToArray();
            if (assets.Length != 1)
            {
                continue;
            }

            var asset = assets[0];
            var url = $"https://github.com/{ReleaseRepository}/releases/download/{tag}/{assetName}";
            if (asset.GetProperty("browser_download_url").GetString() != url)
            {
                throw new InvalidDataException("Release asset URL differs from the selected source.");
            }

            var size = asset.GetProperty("size").GetInt64();
            if (size <= 0)
            {
                throw new InvalidDataException("Release asset is empty.");
            }

            // Discovery never executes this archive. The terminal validates the native package's digest.
            var digest = asset.TryGetProperty("digest", out var digestValue) ? digestValue.GetString() ?? string.Empty : string.Empty;
            var metadata = new SoftwareUpdateMetadata(
                channel,
                tag,
                version,
                item.GetProperty("published_at").GetDateTimeOffset(),
                ResolveAsset(channel, tag, new UpdateAssetMetadata(assetName, digest, size)));
            var notes = item.TryGetProperty("body", out var body) ? body.GetString() ?? string.Empty : string.Empty;
            releases.Add(
                new PublishedRelease(
                    metadata,
                    new Uri($"https://github.com/{ReleaseRepository}/releases/tag/{tag}"),
                    notes));
        }

        if (latestVersion is not null && releases.AsValueEnumerable().All(release => release.Metadata.Version != latestVersion))
        {
            throw new InvalidDataException("The latest release has no complete Linux archive. Retry after publication finishes.");
        }

        return releases;
    }

    private sealed record PublishedRelease(SoftwareUpdateMetadata Metadata, Uri ReleaseUri, string Notes);
}
