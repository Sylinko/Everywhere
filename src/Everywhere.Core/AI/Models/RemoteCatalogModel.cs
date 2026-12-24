using System.Text.Json.Serialization;
using Everywhere.Collections;

namespace Everywhere.AI;

/// <summary>
/// Shared <c>models.dev</c>-compatible model metadata fields deserialized from both <c>models.dev</c>
/// and <c>everywhere-cloud</c> preset catalog payloads.
/// </summary>
public record RemoteCatalogModel
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("tool_call")] public bool ToolCall { get; init; }
    [JsonPropertyName("modalities")] public RemoteCatalogModalities? Modalities { get; init; }
    [JsonPropertyName("limit")] public RemoteCatalogLimit? Limit { get; init; }
    [JsonPropertyName("knowledge")] public string? Knowledge { get; init; }
    [JsonPropertyName("release_date")] public string? ReleaseDate { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("cost")] public RemoteCatalogCost? Cost { get; init; }
    [JsonPropertyName("reasoning_options")] public ValueArray<RemoteCatalogReasoningOption> ReasoningOptions { get; init; }
}

public sealed record RemoteCatalogModalities
{
    [JsonPropertyName("input")] public ValueArray<string> Input { get; init; }
    [JsonPropertyName("output")] public ValueArray<string> Output { get; init; }
}

public sealed record RemoteCatalogLimit
{
    [JsonPropertyName("context")] public int Context { get; init; }
    [JsonPropertyName("output")] public int Output { get; init; }
}

public sealed record RemoteCatalogReasoningOption
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("values")] public ValueArray<string> Values { get; init; }
}

public sealed record RemoteCatalogCost
{
    [JsonPropertyName("input")] public double? Input { get; init; }
    [JsonPropertyName("output")] public double? Output { get; init; }

    [JsonPropertyName("cache_read")] public double? CacheRead { get; init; }

    // Absence enables legacy pricing fallback; an explicitly empty tier list does not.
    [JsonPropertyName("tiers")] public ValueArray<RemoteCatalogCostTier>? Tiers { get; init; }
    [JsonPropertyName("context_over_200k")] public RemoteCatalogCost? ContextOver200K { get; init; }
}

public sealed record RemoteCatalogCostTier
{
    [JsonPropertyName("tier")] public RemoteCatalogTierBoundary? Tier { get; init; }
    [JsonPropertyName("input")] public double? Input { get; init; }
    [JsonPropertyName("output")] public double? Output { get; init; }
    [JsonPropertyName("cache_read")] public double? CacheRead { get; init; }
}

public sealed record RemoteCatalogTierBoundary
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("size")] public int Size { get; init; }
}
