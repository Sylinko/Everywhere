using System.Text.Json.Serialization;
using Everywhere.Collections;

namespace Everywhere.AI;

/// <summary>Only the models.dev fields used by the preset catalog are deserialized.</summary>
public sealed class ModelsDevProvider
{
    [JsonPropertyName("models")]
    public Dictionary<string, RemoteCatalogModel>? Models { get; init; }
}

public sealed record ModelsDevCacheEnvelope(int Version, string? ETag, Dictionary<string, ModelsDevProvider> Providers);

// Closed converters avoid runtime generic construction. Their array payloads must be registered
// explicitly because source generation cannot discover types used inside converter methods.
[JsonSourceGenerationOptions(Converters = [
    typeof(ValueArrayJsonConverter<string>),
    typeof(ValueArrayJsonConverter<RemoteCatalogReasoningOption>),
    typeof(ValueArrayJsonConverter<RemoteCatalogCostTier>)])]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(RemoteCatalogReasoningOption[]))]
[JsonSerializable(typeof(RemoteCatalogCostTier[]))]
[JsonSerializable(typeof(Dictionary<string, ModelsDevProvider>))]
[JsonSerializable(typeof(ModelsDevProvider))]
[JsonSerializable(typeof(ModelsDevCacheEnvelope))]
public sealed partial class ModelsDevJsonContext : JsonSerializerContext;
