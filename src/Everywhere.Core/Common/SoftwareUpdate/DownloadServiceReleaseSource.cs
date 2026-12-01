using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace Everywhere.Common;

/// <summary>
/// Reads fixed release details and version history from the download service for app-managed installations.
/// </summary>
public abstract class DownloadServiceReleaseSource(IHttpClientFactory httpClientFactory) : IUpdateReleaseSource
{
    /// <summary>
    /// Gets the platform identifier used by the download service and package names.
    /// </summary>
    public abstract string OsIdentifier { get; }

    private const string UpdateServiceBaseUrl = "https://download.sylinko.com";
    private const string GitHubDirectUrlBase = "https://github.com/Sylinko/Everywhere/releases/download";
    private const int VersionHistoryLimit = 50;

    /// <summary>
    /// Selects the package matching this platform and installation layout.
    /// </summary>
    protected abstract UpdateAssetMetadata? SelectAsset(IEnumerable<UpdateAssetMetadata> assets, string versionString);

    /// <summary>
    /// Gets the download service's package format for this installation.
    /// </summary>
    protected abstract string GetDownloadType();

    /// <inheritdoc />
    public async Task<SoftwareUpdateMetadata> GetReleaseAsync(UpdateChannel channel, string? fullTag, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient(Options.DefaultName);
        var requestUrl = $"{UpdateServiceBaseUrl}/api?product=everywhere&channel={Uri.EscapeDataString(channel.ToString())}";
        if (fullTag is not null)
        {
            requestUrl += $"&version={Uri.EscapeDataString(fullTag)}";
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, requestUrl);
        if (fullTag is null)
        {
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        }

        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (fullTag is not null && response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new SoftwareUpdateConsistencyException($"Release detail for {fullTag} was not found.");
        }

        response.EnsureSuccessStatusCode();

        await using var jsonStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var jsonDocument = await JsonDocument.ParseAsync(jsonStream, cancellationToken: cancellationToken);
        var root = jsonDocument.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        if (tag.IsNullOrWhiteSpace()) throw new InvalidDataException("Release detail is missing tag_name.");
        if (fullTag is not null && !string.Equals(tag, fullTag, StringComparison.Ordinal))
        {
            throw new SoftwareUpdateConsistencyException($"Release detail returned {tag} instead of requested tag {fullTag}.");
        }

        var versionString = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (!SemanticVersion.TryParse(versionString, out var version))
        {
            throw new InvalidDataException($"Could not parse version from release tag {tag}.");
        }

        if (version.Channel != channel)
        {
            throw new SoftwareUpdateConsistencyException($"Release {tag} belongs to {version.Channel}, not requested channel {channel}.");
        }

        var publishedAt = root.TryGetProperty("published_at", out var publishedAtElement) &&
            publishedAtElement.TryGetDateTimeOffset(out var parsedPublishedAt)
                ? parsedPublishedAt
                : throw new InvalidDataException($"Release {tag} is missing a valid publication time.");
        var assets = root.GetProperty("assets").Deserialize(UpdateReleaseJsonSerializerContext.Default.ListUpdateAssetMetadata);
        var selectedAsset = SelectAsset(assets ?? [], versionString) ??
            throw new SoftwareUpdateConsistencyException($"Release {tag} has no compatible update asset.");
        ValidateAssetName(selectedAsset.Name);

        return new SoftwareUpdateMetadata(channel, tag, version, publishedAt, ResolveAsset(channel, tag, selectedAsset));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SoftwareUpdateRelease>> GetHistoryAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        using var httpClient = httpClientFactory.CreateClient();
        var channelName = channel.ToString();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{UpdateServiceBaseUrl}/versions?product=everywhere&channel={channelName}&limit={VersionHistoryLimit}");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var jsonStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var versionHistory = await JsonSerializer.DeserializeAsync(
            jsonStream,
            UpdateReleaseJsonSerializerContext.Default.VersionHistoryResponse,
            cancellationToken);

        if (versionHistory is not { SchemaVersion: 1 })
            throw new InvalidDataException("Unsupported version history response.");

        if (!string.Equals(versionHistory.Product, "everywhere", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected version history product.");

        if (!string.Equals(versionHistory.Channel, channelName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected version history channel.");

        if (versionHistory.Releases is null)
            throw new InvalidDataException("Version history releases field is missing.");

        return versionHistory.Releases
            .Where(release =>
                release.Channel?.Equals(channelName, StringComparison.OrdinalIgnoreCase) is true &&
                !release.Version.IsNullOrWhiteSpace() &&
                !release.TagName.IsNullOrWhiteSpace() &&
                release.PublishedAt != default &&
                release.ReleaseUrl is not null &&
                SemanticVersion.TryParse(release.Version, out var version) &&
                SemanticVersion.TryParse(release.TagName.TrimStart('v', 'V'), out var tagVersion) &&
                version == tagVersion &&
                version.Channel == channel)
            .Select(r => new SoftwareUpdateRelease(r.TagName.NotNull(), r.PublishedAt, r.ReleaseUrl.NotNull(), r.ReleaseNotes))
            .ToArray();
    }

    /// <inheritdoc />
    public SoftwareUpdateMetadata.UpdateAsset ResolveAsset(UpdateChannel channel, string tag, UpdateAssetMetadata asset)
    {
        var proxyDownloadUrl =
            $"{UpdateServiceBaseUrl}/download?product=everywhere&os={Uri.EscapeDataString(OsIdentifier)}" +
            $"&channel={Uri.EscapeDataString(channel.ToString())}&type={Uri.EscapeDataString(GetDownloadType())}" +
            $"&version={Uri.EscapeDataString(tag)}";
        var directDownloadUrl = $"{GitHubDirectUrlBase}/{Uri.EscapeDataString(tag)}/{Uri.EscapeDataString(asset.Name)}";
        return new SoftwareUpdateMetadata.UpdateAsset(asset.Name, asset.Digest, asset.Size, proxyDownloadUrl, directDownloadUrl);
    }

    private static void ValidateAssetName(string assetName)
    {
        if (Path.IsPathRooted(assetName) || !string.Equals(Path.GetFileName(assetName), assetName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Asset name must be a file name without a path.");
        }
    }
}