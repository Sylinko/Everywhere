using System.Runtime.ExceptionServices;

namespace Everywhere.Harness;

/// <summary>
/// Tracks explicit <see cref="ToolOutputWriter"/> instances created during one tool invocation
/// and exposes thread-safe snapshots of streams that have already spilled to disk.
/// </summary>
public sealed class ToolOutputTracker(string workingDirectory) : IAsyncDisposable
{
    private readonly Lock _writersLock = new();
    private List<ToolOutputWriter>? _writers;

    /// <summary>
    /// Gets whether the invocation has created at least one explicit output writer.
    /// </summary>
    public bool HasCreatedWriters
    {
        get
        {
            using (_writersLock.EnterScope())
            {
                return _writers is { Count: > 0 };
            }
        }
    }

    /// <summary>
    /// Creates and registers a lazy-spilling output writer bound to the invocation workspace.
    /// </summary>
    public ToolOutputWriter CreateWriter(
        string description,
        string suggestedFileName,
        ToolOutputSpillOptions? options = null
    )
    {
        var writer = new ToolOutputWriter(workingDirectory, description, suggestedFileName, options);
        using (_writersLock.EnterScope())
        {
            _writers ??= [];
            _writers.Add(writer);
        }

        return writer;
    }

    /// <summary>
    /// Returns point-in-time snapshots for registered writers that have already crossed their spill threshold.
    /// </summary>
    public IReadOnlyList<ToolOutputSpillSnapshot> GetSpilledSnapshots()
    {
        ToolOutputWriter[]? writers;
        using (_writersLock.EnterScope())
        {
            writers = _writers?.ToArray();
        }

        if (writers is null or { Length: 0 }) return [];

        List<ToolOutputSpillSnapshot>? snapshots = null;
        foreach (var writer in writers)
        {
            if (!writer.TryGetSpillSnapshot(out var snapshot)) continue;

            snapshots ??= [];
            snapshots.Add(snapshot);
        }

        return snapshots ?? (IReadOnlyList<ToolOutputSpillSnapshot>)[];
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        ToolOutputWriter[]? writers;
        using (_writersLock.EnterScope())
        {
            writers = _writers?.ToArray();
            _writers = null;
        }

        if (writers is null) return;

        Exception? firstFailure = null;
        foreach (var writer in writers)
        {
            try
            {
                await writer.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                firstFailure ??= ex;
            }
        }

        if (firstFailure is not null)
        {
            ExceptionDispatchInfo.Throw(firstFailure);
        }
    }
}
