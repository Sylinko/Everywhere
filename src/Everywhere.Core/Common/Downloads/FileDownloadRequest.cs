using System.Text.Json.Serialization;

namespace Everywhere.Common;

/// <summary>
/// Describes a candidate download mirror for a file request.
/// </summary>
/// <param name="Url">Download URL for the mirror.</param>
/// <param name="Name">Optional display name for logging and diagnostics.</param>
/// <param name="Priority">Priority tier (lower runs first; identical priorities race concurrently).</param>
public sealed record FileDownloadSource(string Url, string? Name = null, int Priority = 0);

/// <summary>
/// Describes a file download request with integrity and speed-resilience options.
/// </summary>
public sealed record FileDownloadRequest(
    string DestinationPath,
    IReadOnlyList<FileDownloadSource> Sources,
    long? Size = null,
    string? Sha256Digest = null,
    long? BytesPerSecondLimit = null,
    string? Sha512Digest = null,
    TimeSpan? StallTimeout = null,
    long? MinBytesPerSecond = null,
    TimeSpan? LowSpeedGracePeriod = null,
    TimeSpan? LowSpeedWindow = null
);

public interface IFileDownloadService
{
    Task<string> DownloadAsync(
        FileDownloadRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default
    );
}

[JsonSerializable(typeof(List<GitHubReleaseAsset>))]
[JsonSerializable(typeof(GitHubRelease))]
internal sealed partial class DownloadJsonSerializerContext : JsonSerializerContext;

internal sealed record GitHubRelease(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("assets")] IReadOnlyList<GitHubReleaseAsset>? Assets
);

internal sealed record GitHubReleaseAsset(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("digest")] string? Digest
);
