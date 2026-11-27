using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Everywhere.Modding.Hosting.Management;

/// <summary>
/// Records active mod startup and crash-attribution state so unclean launches can isolate failing mods on next boot.
/// </summary>
public sealed record ModBootGuardDocument
{
    /// <summary>
    /// Gets the boot-guard schema version.
    /// </summary>
    public int SchemaVersion { get; init; } = 1;

    /// <summary>
    /// Gets the unique identifier for the host run that wrote this record.
    /// </summary>
    public required string RunId { get; init; }

    /// <summary>
    /// Gets the OS process identifier of the host run.
    /// </summary>
    public int ProcessId { get; init; }

    /// <summary>
    /// Gets the UTC Unix timestamp in seconds when non-built-in mod activation began.
    /// </summary>
    public long StartedAtUnixSeconds { get; init; }

    /// <summary>
    /// Gets the sorted non-built-in mod IDs scheduled for activation during the run.
    /// </summary>
    public string[] CandidateModIds { get; init; } = [];

    /// <summary>
    /// Gets or sets the attributed failing mod identifier when an unhandled mod exception occurred.
    /// </summary>
    public string? BlamedModId { get; set; }

    /// <summary>
    /// Gets or sets a host-owned truncated summary of the fatal mod failure.
    /// </summary>
    public string? BlamedErrorSummary { get; set; }

    /// <summary>
    /// Gets or sets the consecutive unclean boot count observed across restarts.
    /// </summary>
    public int ConsecutiveUncleanBoots { get; set; }

    /// <summary>
    /// Gets or sets whether this boot session has not yet settled cleanly.
    /// </summary>
    public bool IsActive { get; set; }
}

/// <summary>
/// Persists a lightweight atomic sentinel (<c>mods-boot.json</c>) across mod activation
/// so unhandled mod crashes or unclean native exits trigger quarantine or safe-mode recovery on next launch.
/// </summary>
public sealed class ModBootGuard
{
    /// <summary>
    /// Gets the canonical boot-guard filename stored alongside <c>mods-state.json</c>.
    /// </summary>
    public const string DefaultFileName = "mods-boot.json";

    /// <summary>
    /// Gets the maximum number of UTF-16 code units preserved in <see cref="ModBootGuardDocument.BlamedErrorSummary"/>.
    /// </summary>
    public const int MaxErrorSummaryLength = 1024;

    /// <summary>
    /// Gets the full path to <c>mods-boot.json</c>.
    /// </summary>
    public string FilePath { get; }

    private readonly Lock _gate = new();
    private bool _hasRecordedFatalFault;

    /// <summary>
    /// Initializes a boot guard storing state at <paramref name="filePath"/>.
    /// </summary>
    public ModBootGuard(string filePath)
    {
        FilePath = Path.GetFullPath(filePath);
    }

    /// <summary>
    /// Attempts to read the previous boot-guard document, returning <see langword="null"/> when absent or unreadable.
    /// </summary>
    public ModBootGuardDocument? TryRead()
    {
        lock (_gate)
        {
            return TryReadUnlocked();
        }
    }

    /// <summary>
    /// Marks a boot run as active with its non-built-in candidate mod IDs before mod activation begins.
    /// </summary>
    public void BeginBoot(string runId, IReadOnlyCollection<string> candidateModIds, int previousUncleanBoots = 0)
    {
        lock (_gate)
        {
            _hasRecordedFatalFault = false;
            var document = new ModBootGuardDocument
            {
                SchemaVersion = 1,
                RunId = runId,
                ProcessId = Environment.ProcessId,
                StartedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                CandidateModIds = [.. candidateModIds.Order(StringComparer.Ordinal)],
                ConsecutiveUncleanBoots = Math.Max(0, previousUncleanBoots) + 1,
                IsActive = true
            };

            TryWriteUnlocked(document);
        }
    }

    /// <summary>
    /// Records an attributed fatal mod fault synchronously, protecting the blame record from normal cleanup.
    /// </summary>
    public void RecordFatalFault(string runId, string blamedModId, string? errorSummary)
    {
        lock (_gate)
        {
            _hasRecordedFatalFault = true;
            var existing = TryReadUnlocked();
            var document = existing is not null && string.Equals(existing.RunId, runId, StringComparison.Ordinal)
                ? existing with
                {
                    BlamedModId = blamedModId,
                    BlamedErrorSummary = TruncateSummary(errorSummary, MaxErrorSummaryLength),
                    IsActive = true
                }
                : new ModBootGuardDocument
                {
                    SchemaVersion = 1,
                    RunId = runId,
                    ProcessId = Environment.ProcessId,
                    StartedAtUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    CandidateModIds = [blamedModId],
                    BlamedModId = blamedModId,
                    BlamedErrorSummary = TruncateSummary(errorSummary, MaxErrorSummaryLength),
                    ConsecutiveUncleanBoots = Math.Max(existing?.ConsecutiveUncleanBoots ?? 0, 1),
                    IsActive = true
                };

            TryWriteUnlocked(document);
        }
    }

    /// <summary>
    /// Clears the active boot marker after the application stabilizes or exits cleanly,
    /// unless a fatal mod fault has already been recorded for this run.
    /// </summary>
    public void MarkBootSucceeded()
    {
        lock (_gate)
        {
            if (_hasRecordedFatalFault)
            {
                return;
            }

            TryDeleteFile(FilePath);
        }
    }

    /// <summary>
    /// Unconditionally removes any stale boot-guard file and resets the in-memory fatal flag.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _hasRecordedFatalFault = false;
            TryDeleteFile(FilePath);
        }
    }

    /// <summary>
    /// Converts <paramref name="exception"/> into a bounded host-owned diagnostic string without retaining any mod references.
    /// </summary>
    public static string FormatErrorSummary(Exception exception)
    {
        var builder = new StringBuilder();
        builder.Append(exception.GetType().FullName ?? exception.GetType().Name);
        if (!string.IsNullOrWhiteSpace(exception.Message))
        {
            builder.Append(": ").Append(exception.Message.Trim());
        }

        var stackTrace = new StackTrace(exception, fNeedFileInfo: false);
        var frames = stackTrace.GetFrames();
        var frameLimit = Math.Min(frames.Length, 4);
        for (var i = 0; i < frameLimit; i++)
        {
            var method = frames[i].GetMethod();
            if (method is null)
            {
                continue;
            }

            var typeName = method.DeclaringType?.FullName ?? "<global>";
            builder.Append(" | at ").Append(typeName).Append('.').Append(method.Name);
        }

        return TruncateSummary(builder.ToString(), MaxErrorSummaryLength) ?? "Unhandled mod exception.";
    }

    private ModBootGuardDocument? TryReadUnlocked()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return null;
            }

            using var stream = File.OpenRead(FilePath);
            var document = JsonSerializer.Deserialize(stream, HostingJsonSerializerContext.DefaultOptions.ModBootGuardDocument);
            return document is { SchemaVersion: 1 } ? document : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void TryWriteUnlocked(ModBootGuardDocument document)
    {
        var directory = Path.GetDirectoryName(FilePath) ?? ".";
        var temporaryPath = $"{FilePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            Directory.CreateDirectory(directory);
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, HostingJsonSerializerContext.DefaultOptions.ModBootGuardDocument);
            }

            File.Move(temporaryPath, FilePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Boot guard persistence must never block application startup or crash reporting.
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static string? TruncateSummary(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.ReplaceLineEndings(" ").Trim();
        return normalized.Length <= maxLength ? normalized : normalized[..maxLength];
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
