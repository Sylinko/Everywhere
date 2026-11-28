namespace Everywhere.Modding.TestHost;

/// <summary>
/// Represents a single isolated test host process controlled over ProcessIsolation RPC.
/// </summary>
public interface IModTestHostSession : IAsyncDisposable
{
    /// <summary>Gets the unique session identifier.</summary>
    string SessionId { get; }

    /// <summary>Gets the OS process ID of the isolated test host.</summary>
    int ProcessId { get; }

    /// <summary>Gets whether the test host was launched in headless rendering mode.</summary>
    bool IsHeadless { get; }

    /// <summary>Gets the isolated data/config profile directory owned by this session.</summary>
    string ProfileDirectory { get; }

    /// <summary>Gets the non-exclusive shared application log file path inside the isolated profile.</summary>
    string LogFilePath { get; }

    /// <summary>Gets the non-exclusive shared stdout/stderr capture log path for the host child process.</summary>
    string ProcessLogPath { get; }

    /// <summary>Gets whether the child process has already exited (including crashes).</summary>
    bool HasExited { get; }

    /// <summary>Gets the child process exit code if it has exited; otherwise <see langword="null"/>.</summary>
    int? ExitCode { get; }

    /// <summary>Gets the bounded stdout/stderr tail captured from the child process for crash diagnosis.</summary>
    string GetProcessOutputTail();

    /// <summary>Retrieves host readiness and active mod state.</summary>
    Task<ModTestHostStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Imports or hot-reloads a local mod archive (<c>.zip</c>) or unpacked directory inside the test host.</summary>
    Task<ModTestHostOperationOutcome> ImportOrReloadModAsync(string packageOrDirectoryPath, CancellationToken cancellationToken = default);

    /// <summary>Enables or disables an installed mod inside the test host.</summary>
    Task<ModTestHostOperationOutcome> SetModEnabledAsync(
        string modId,
        bool isEnabled,
        bool shouldCascade = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>Uninstalls an installed mod inside the test host.</summary>
    Task<ModTestHostOperationOutcome> UninstallModAsync(
        string modId,
        bool shouldCascade = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists top-level windows currently open inside the test host.</summary>
    Task<IReadOnlyList<ModTestHostWindowInfo>> ListWindowsAsync(CancellationToken cancellationToken = default);

    /// <summary>Opens the isolated main window (if needed) and navigates to a built-in route or mod-registered page.</summary>
    Task<ModTestHostNavigationOutcome> OpenPageAsync(string routeOrTitle, CancellationToken cancellationToken = default);

    /// <summary>Captures a bounded Avalonia visual tree snapshot of the specified or primary window.</summary>
    Task<ModTestHostVisualNode?> GetVisualTreeAsync(
        string? windowId = null,
        int maxDepth = 10,
        int maxNodes = 250,
        CancellationToken cancellationToken = default
    );

    /// <summary>Renders the specified or primary window to PNG bytes via Skia.</summary>
    Task<ModTestHostScreenshot> CaptureScreenshotAsync(string? windowId = null, CancellationToken cancellationToken = default);

    /// <summary>Performs a UI click or text input interaction inside the test host.</summary>
    Task<ModTestHostInteractionOutcome> InteractUiAsync(
        ModTestHostInteractionRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Requests graceful shutdown and waits briefly before forcibly terminating if needed.</summary>
    Task ShutdownAsync(CancellationToken cancellationToken = default);

    /// <summary>Forcibly terminates the child process tree.</summary>
    void Kill();
}
