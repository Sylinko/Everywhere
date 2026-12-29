using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;

namespace Everywhere.Harness;

/// <summary>
/// Ordered jobs continue to block subsequent calls; independent jobs release their execution position.
/// </summary>
public enum BackgroundMode
{
    Ordered,
    Independent
}

/// <summary>
/// Exposes Harness invocation lifecycle and backgrounding controls to a running tool
/// without leaking engine-internal generation, approval, or message graph state.
/// </summary>
public interface IChatPluginExecutionContext
{
    /// <summary>
    /// Gets the stable tool-call identifier for this invocation.
    /// </summary>
    string InvocationId { get; }

    /// <summary>
    /// Gets the approval mode captured before this tool started.
    /// </summary>
    ToolApprovalMode ApprovalMode { get; }

    /// <summary>
    /// Gets whether <see cref="ChatFunction.SupportsBackgrounding"/> is enabled and the
    /// owning conversation can receive independent wakes.
    /// </summary>
    bool SupportsBackgrounding { get; }

    /// <summary>
    /// Gets whether this invocation has detached from the foreground turn into a background job
    /// (via <see cref="TryMoveToBackground()"/>, <see cref="BeginForegroundBudget(TimeSpan)"/>, or user steering).
    /// </summary>
    bool IsBackgrounded { get; }

    /// <summary>
    /// Immediately requests moving this invocation from foreground wait to background execution
    /// without cancelling the running task.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if this call transitioned the invocation into background execution;
    /// otherwise <see langword="false"/>.
    /// </returns>
    bool TryMoveToBackground();

    /// <summary>
    /// Requests a handoff at the specified execution boundary. An ordered job can later become
    /// independent without a second handoff. Returns false if the tool lacks that capability.
    /// </summary>
    bool TryMoveToBackground(BackgroundMode mode);

    /// <summary>
    /// Starts a foreground wait budget. If the invocation is still running in the foreground when
    /// <paramref name="budget"/> elapses, transitions it to background execution.
    /// </summary>
    IDisposable BeginForegroundBudget(TimeSpan budget);

    /// <summary>
    /// Applies the given mode to both timeout and steering from this point in execution.
    /// </summary>
    IDisposable BeginForegroundBudget(TimeSpan budget, BackgroundMode mode);

    /// <summary>
    /// Reads the live output of this invocation's published display blocks, including earlier
    /// runs of a multi-command terminal. Returns an empty string until output is available.
    /// </summary>
    string ReadLiveOutput();

    /// <summary>
    /// Registers lazy text for the foreground handoff and, optionally, the completion notification.
    /// The handoff can run concurrently with the tool, whether a budget or a steer triggered it.
    /// Return null to use the normal message. The tool must still return its full result for lookup.
    /// </summary>
    void SetBackgroundOutput(Func<string?> captureHandoff, Func<string?>? captureCompletion = null);

    /// <summary>
    /// Publishes work already produced when an invocation fails or is stopped.
    /// Call before rethrowing the original exception. Live previews are not results.
    /// </summary>
    void SetPartialOutput(ToolContentResult output);

    /// <summary>
    /// Creates a lazy-spilling output writer scoped to the owning chat workspace.
    /// No disk file or workspace directory is created until the output exceeds the spill threshold.
    /// </summary>
    ToolOutputWriter CreateOutputWriter(
        string description,
        string suggestedFileName,
        ToolOutputSpillOptions? options = null
    );
}
