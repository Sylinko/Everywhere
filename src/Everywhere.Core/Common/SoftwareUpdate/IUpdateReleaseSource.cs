namespace Everywhere.Common;

/// <summary>
/// Supplies platform-compatible release metadata and version history independently of installation.
/// </summary>
public interface IUpdateReleaseSource
{
    /// <summary>
    /// Resolves an exact release tag, or the latest release when the tag is null.
    /// </summary>
    Task<SoftwareUpdateMetadata> GetReleaseAsync(UpdateChannel channel, string? fullTag, CancellationToken cancellationToken);

    /// <summary>
    /// Reads published version history and release notes for the requested channel.
    /// </summary>
    Task<IReadOnlyList<SoftwareUpdateRelease>> GetHistoryAsync(UpdateChannel channel, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves fixed-version download URLs for known asset metadata without a network request.
    /// Cache recovery uses this to retain the persisted package identity and current platform routing.
    /// </summary>
    SoftwareUpdateMetadata.UpdateAsset ResolveAsset(UpdateChannel channel, string tag, UpdateAssetMetadata asset);
}

/// <summary>
/// Describes a published release for display without requiring an installable package.
/// </summary>
public sealed record SoftwareUpdateRelease(string Tag, DateTimeOffset PublishedAt, Uri ReleaseUri, string? Notes);

/// <summary>
/// Indicates that the requested release cannot be reconciled with published release metadata.
/// The update page offers a refresh rather than installing a cached fallback for this condition.
/// </summary>
public sealed class SoftwareUpdateConsistencyException(string message) : Exception(message);