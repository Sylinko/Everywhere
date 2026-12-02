using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Everywhere.Utilities;

/// <summary>
/// Provides source-generated UTF-8 JSON file reading and crash-safe atomic temporary-file
/// replacement helpers for bounded local cache stores.
/// </summary>
public static class AtomicJsonFile
{
    /// <summary>
    /// Reads and deserializes a JSON file using <paramref name="jsonTypeInfo"/>, returning
    /// <c>default</c> when the file does not exist, is empty, or exceeds <paramref name="maxBytes"/>.
    /// </summary>
    public static T? Read<T>(string path, JsonTypeInfo<T> jsonTypeInfo, long maxBytes = long.MaxValue)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0 || info.Length > maxBytes)
        {
            return default;
        }

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize(stream, jsonTypeInfo);
    }

    /// <summary>
    /// Asynchronously reads and deserializes a JSON file using <paramref name="jsonTypeInfo"/>, returning
    /// <c>default</c> when the file does not exist, is empty, or exceeds <paramref name="maxBytes"/>.
    /// </summary>
    public static async ValueTask<T?> ReadAsync<T>(
        string path,
        JsonTypeInfo<T> jsonTypeInfo,
        long maxBytes = long.MaxValue,
        CancellationToken cancellationToken = default
    )
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0 || info.Length > maxBytes)
        {
            return default;
        }

        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync(stream, jsonTypeInfo, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes <paramref name="value"/> to a unique temporary file alongside <paramref name="path"/>
    /// and atomically replaces <paramref name="path"/>, cleaning up any leftover temporary file on failure.
    /// </summary>
    public static void Write<T>(string path, T value, JsonTypeInfo<T> jsonTypeInfo)
    {
        EnsureParentDirectory(path);
        var tempPath = CreateTempPath(path);

        try
        {
            using (var stream = File.Create(tempPath))
            {
                JsonSerializer.Serialize(stream, value, jsonTypeInfo);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Asynchronously serializes <paramref name="value"/> to a unique temporary file alongside <paramref name="path"/>
    /// and atomically replaces <paramref name="path"/>, cleaning up any leftover temporary file on failure.
    /// </summary>
    public static async ValueTask WriteAsync<T>(
        string path,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken cancellationToken = default
    )
    {
        EnsureParentDirectory(path);
        var tempPath = CreateTempPath(path);

        try
        {
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(stream, value, jsonTypeInfo, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Deletes <paramref name="path"/> if it currently exists on disk.
    /// </summary>
    public static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void EnsureParentDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private static string CreateTempPath(string path) => $"{path}.{Guid.NewGuid():N}.tmp";

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
