namespace Everywhere.Modding.DevHost;

/// <summary>
/// Represents a single isolated mod dev host process controlled over ProcessIsolation RPC.
/// </summary>
public interface IModDevHostSession : IAsyncDisposable
{
    /// <summary>Gets the unique session identifier.</summary>
    string SessionId { get; }

    /// <summary>Gets the OS process ID of the isolated dev host.</summary>
    int ProcessId { get; }

    /// <summary>Gets whether the dev host was launched in headless rendering mode.</summary>
    bool IsHeadless { get; }

    /// <summary>Gets the isolated data/user profile directory owned by this session.</summary>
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
    Task<ModDevHostStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Imports or hot-reloads a local mod archive (<c>.zip</c>) or unpacked directory inside the dev host.</summary>
    Task<ModDevHostOperationOutcome> ImportOrReloadModAsync(string packageOrDirectoryPath, CancellationToken cancellationToken = default);

    /// <summary>Enables or disables an installed mod inside the dev host.</summary>
    Task<ModDevHostOperationOutcome> SetModEnabledAsync(
        string modId,
        bool isEnabled,
        bool shouldCascade = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>Uninstalls an installed mod inside the dev host.</summary>
    Task<ModDevHostOperationOutcome> UninstallModAsync(
        string modId,
        bool shouldCascade = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>Requests graceful shutdown and waits briefly before forcibly terminating if needed.</summary>
    Task ShutdownAsync(CancellationToken cancellationToken = default);

    /// <summary>Forcibly terminates the child process tree.</summary>
    void Kill();
}
