using System.Text.Json.Serialization;

namespace Everywhere.Common;

/// <summary>
/// Carries the package identity supplied by the release service or persisted update cache.
/// </summary>
[Serializable]
public record UpdateAssetMetadata(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("digest")] string Digest,
    [property: JsonPropertyName("size")] long Size
);