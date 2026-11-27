using System.Text;
using System.Text.Json;

namespace Everywhere.Modding.Hosting.Management;

/// <summary>
/// Represents a single bounded lifecycle or fault audit entry in <c>mods-operations.jsonl</c>.
/// </summary>
public sealed record ModOperationLogEntry
{
    /// <summary>
    /// Gets the UTC Unix timestamp in milliseconds when the entry was recorded.
    /// </summary>
    public long TimestampUnixMs { get; init; }

    /// <summary>
    /// Gets the run identifier associating entries written during the same host session.
    /// </summary>
    public required string RunId { get; init; }

    /// <summary>
    /// Gets the operation or fault action name (for example <c>startup</c>, <c>install</c>, <c>ui-fault</c>).
    /// </summary>
    public required string Action { get; init; }

    /// <summary>
    /// Gets the optional mod identifier affected by the entry.
    /// </summary>
    public string? ModId { get; init; }

    /// <summary>
    /// Gets the recorded status (for example <c>applied</c>, <c>restart-required</c>, <c>failed</c>, <c>fault</c>).
    /// </summary>
    public required string Status { get; init; }

    /// <summary>
    /// Gets an optional normalized summary bounded to <see cref="ModOperationLog.MaxDetailLength"/> characters.
    /// </summary>
    public string? Detail { get; init; }
}

/// <summary>
/// Writes and reads a bounded two-segment JSONL ring buffer recording mod lifecycle mutations and runtime faults.
/// </summary>
public sealed class ModOperationLog
{
    /// <summary>
    /// Gets the canonical filename of the primary operation log segment.
    /// </summary>
    public const string DefaultFileName = "mods-operations.jsonl";

    /// <summary>
    /// Gets the default maximum size in bytes per log segment (256 KiB).
    /// </summary>
    public const long DefaultMaxSegmentBytes = 256 * 1024;

    /// <summary>
    /// Gets the maximum number of UTF-16 code units stored per entry <see cref="ModOperationLogEntry.Detail"/>.
    /// </summary>
    public const int MaxDetailLength = 1024;

    /// <summary>
    /// Gets the path to the active operation log segment.
    /// </summary>
    public string FilePath { get; }

    /// <summary>
    /// Gets the path to the rotated archive segment.
    /// </summary>
    public string ArchiveFilePath { get; }

    private readonly long _maxSegmentBytes;
    private readonly Lock _gate = new();

    /// <summary>
    /// Initializes an operation log backed by <paramref name="filePath"/> and one sibling archive segment.
    /// </summary>
    public ModOperationLog(string filePath, long maxSegmentBytes = DefaultMaxSegmentBytes)
    {
        if (maxSegmentBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSegmentBytes), "Segment size limit must be positive.");
        }

        FilePath = Path.GetFullPath(filePath);
        var directory = Path.GetDirectoryName(FilePath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(FilePath);
        var extension = Path.GetExtension(FilePath);
        ArchiveFilePath = Path.Combine(directory, $"{stem}.1{extension}");
        _maxSegmentBytes = maxSegmentBytes;
    }

    /// <summary>
    /// Appends a bounded single-line JSON entry, rotating to <see cref="ArchiveFilePath"/> when the active segment is full.
    /// </summary>
    public void Append(string runId, string action, string status, string? modId = null, string? detail = null)
    {
        var entry = new ModOperationLogEntry
        {
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            RunId = runId,
            Action = action,
            ModId = modId,
            Status = status,
            Detail = NormalizeDetail(detail)
        };

        var line = JsonSerializer.Serialize(entry, HostingJsonSerializerContext.CompactOptions.ModOperationLogEntry) + "\n";
        var lineByteCount = Encoding.UTF8.GetByteCount(line);

        lock (_gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(FilePath) ?? ".";
                Directory.CreateDirectory(directory);

                var currentInfo = new FileInfo(FilePath);
                if (currentInfo is { Exists: true, Length: > 0 } && currentInfo.Length + lineByteCount > _maxSegmentBytes)
                {
                    File.Move(FilePath, ArchiveFilePath, overwrite: true);
                }

                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Operation auditing is diagnostic; persistence errors must never fail mod lifecycle calls.
            }
        }
    }

    /// <summary>
    /// Reads up to <paramref name="maxEntries"/> valid recent entries across the archive and active segments in chronological order.
    /// </summary>
    public IReadOnlyList<ModOperationLogEntry> ReadRecent(int maxEntries = 100)
    {
        var limit = Math.Clamp(maxEntries, 0, 500);
        if (limit == 0)
        {
            return [];
        }

        lock (_gate)
        {
            var entries = new List<ModOperationLogEntry>();
            ReadSegmentUnlocked(ArchiveFilePath, entries);
            ReadSegmentUnlocked(FilePath, entries);

            return entries.Count <= limit
                ? entries
                : entries.GetRange(entries.Count - limit, limit);
        }
    }

    private static void ReadSegmentUnlocked(string segmentPath, List<ModOperationLogEntry> destination)
    {
        try
        {
            if (!File.Exists(segmentPath))
            {
                return;
            }

            foreach (var line in File.ReadLines(segmentPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var entry = JsonSerializer.Deserialize(line, HostingJsonSerializerContext.CompactOptions.ModOperationLogEntry);
                    if (entry is not null)
                    {
                        destination.Add(entry);
                    }
                }
                catch (JsonException)
                {
                    // Skip partially flushed or malformed lines cleanly.
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? NormalizeDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
        {
            return null;
        }

        var normalized = detail.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= MaxDetailLength ? normalized : normalized[..MaxDetailLength];
    }
}
