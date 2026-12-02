using System.Text.Json;
using System.Text.Json.Serialization;
using Everywhere.Utilities;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace Everywhere.Harness.Mcp;

/// <summary>
/// Represents a cached MCP tool entry paired with its escaped host function name.
/// </summary>
public readonly record struct McpCachedTool(string Name, Tool Tool);

/// <summary>
/// Represents the cached discovery payload for a configured MCP server.
/// </summary>
public sealed record McpCachedServerState(IReadOnlyList<McpCachedTool> Tools, string? IconSource);

/// <summary>
/// Persists soft discovery caches (discovered tools and icon URL) per MCP server plugin.
/// </summary>
public interface IMcpServerCache
{
    /// <summary>
    /// Loads the cached server state for <paramref name="pluginId"/>, or <c>null</c> if missing or unreadable.
    /// </summary>
    McpCachedServerState? Load(Guid pluginId);

    /// <summary>
    /// Persists the discovered server state for <paramref name="pluginId"/>.
    /// </summary>
    void Save(Guid pluginId, McpCachedServerState state);

    /// <summary>
    /// Deletes any cached server state associated with <paramref name="pluginId"/>.
    /// </summary>
    void Remove(Guid pluginId);
}

/// <summary>
/// Stores one UTF-8 JSON cache file per MCP server inside a dedicated cache directory
/// using <see cref="AtomicJsonFile"/>.
/// </summary>
public sealed partial class FileMcpServerCache(
    string cacheDirectory,
    ILogger<FileMcpServerCache> logger
) : IMcpServerCache
{
    /// <summary>
    /// The maximum size of a single cache file in bytes (4 MiB).
    /// </summary>
    public const long MaximumCacheFileBytes = 4L * 1024 * 1024;

    /// <inheritdoc />
    public McpCachedServerState? Load(Guid pluginId)
    {
        try
        {
            return AtomicJsonFile.Read(
                GetCacheFilePath(pluginId),
                McpServerCacheJsonSerializerContext.Default.McpCachedServerState,
                MaximumCacheFileBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Failed to load cached MCP server state for {PluginId}.", pluginId);
            return null;
        }
    }

    /// <inheritdoc />
    public void Save(Guid pluginId, McpCachedServerState state)
    {
        try
        {
            AtomicJsonFile.Write(
                GetCacheFilePath(pluginId),
                state,
                McpServerCacheJsonSerializerContext.Default.McpCachedServerState);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to save cached MCP server state for {PluginId}.", pluginId);
        }
    }

    /// <inheritdoc />
    public void Remove(Guid pluginId)
    {
        try
        {
            AtomicJsonFile.DeleteIfExists(GetCacheFilePath(pluginId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Failed to remove cached MCP server state for {PluginId}.", pluginId);
        }
    }

    private string GetCacheFilePath(Guid pluginId) => Path.Combine(cacheDirectory, $"{pluginId:N}.json");

    [JsonSerializable(typeof(McpCachedServerState))]
    private sealed partial class McpServerCacheJsonSerializerContext : JsonSerializerContext;
}
