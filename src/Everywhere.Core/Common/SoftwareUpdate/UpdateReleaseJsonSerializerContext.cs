using System.Text.Json.Serialization;

namespace Everywhere.Common;

internal sealed class VersionHistoryResponse
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("product")]
    public string? Product { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }

    [JsonPropertyName("releases")]
    public List<VersionHistoryRelease> Releases { get; set; } = [];
}

internal sealed class VersionHistoryRelease
{
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    [JsonPropertyName("channel")]
    public string? Channel { get; set; }

    [JsonPropertyName("tagName")]
    public string? TagName { get; set; }

    [JsonPropertyName("publishedAt")]
    public DateTimeOffset PublishedAt { get; set; }

    [JsonPropertyName("releaseUrl")]
    public Uri? ReleaseUrl { get; set; }

    [JsonPropertyName("releaseNotes")]
    public string? ReleaseNotes { get; set; }

}

[JsonSerializable(typeof(VersionHistoryResponse))]
[JsonSerializable(typeof(List<UpdateAssetMetadata>))]
internal sealed partial class UpdateReleaseJsonSerializerContext : JsonSerializerContext;