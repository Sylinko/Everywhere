using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Sources;

namespace Everywhere.Modding.Hosting;

/// <summary>
/// Provides source-generated JSON metadata for mod state, boot guard, operation log, and HTTP ETag cache persistence.
/// </summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ModStateDocument))]
[JsonSerializable(typeof(ModBootGuardDocument))]
[JsonSerializable(typeof(ModOperationLogEntry))]
[JsonSerializable(typeof(HttpModIndexCacheMetadata))]
[JsonSerializable(typeof(HttpModRevocationsCacheMetadata))]
internal partial class HostingJsonSerializerContext : JsonSerializerContext
{
    /// <summary>
    /// Gets the canonical serializer context configured for host persistence files.
    /// </summary>
    internal static HostingJsonSerializerContext DefaultOptions { get; } = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            RespectNullableAnnotations = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        });

    /// <summary>
    /// Gets the compact single-line serializer context configured for append-only JSONL segments.
    /// </summary>
    internal static HostingJsonSerializerContext CompactOptions { get; } = new(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = false,
            RespectNullableAnnotations = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip
        });
}
