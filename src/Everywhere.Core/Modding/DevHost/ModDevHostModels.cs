using Everywhere.Modding.Abstractions;

namespace Everywhere.Modding.DevHost;

/// <summary>
/// Options for launching an isolated mod dev host process via <see cref="IModDevHostService"/>.
/// </summary>
public sealed record ModDevHostLaunchOptions
{
    /// <summary>
    /// Gets whether the host should use Avalonia's Headless + Skia platform instead of a visible desktop window.
    /// Side-effect isolation always applies regardless of rendering mode.
    /// </summary>
    public bool IsHeadless { get; init; } = true;

    /// <summary>
    /// Gets initial local mod <c>.zip</c> archives or unpacked development directories to import and activate on startup.
    /// </summary>
    public IReadOnlyList<string> DevModPaths { get; init; } = [];

    /// <summary>
    /// Gets whether default built-in mods should be skipped so only explicitly supplied dev mods run.
    /// </summary>
    public bool OnlyDevMods { get; init; }

    /// <summary>
    /// Gets an optional override path to the host executable (for integration tests or cross-build harnesses).
    /// </summary>
    public string? HostExecutablePath { get; init; }

    /// <summary>
    /// Gets an optional caller-specified session identifier. When provided, the session profile persists under
    /// <c>~/.everywhere/sessions/mod-dev-host/&lt;sessionId&gt;</c> after stopping; when omitted, an ephemeral session ID
    /// is generated and cleaned up automatically when stopped.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets an optional profile root directory; overrides the default <c>sessions/mod-dev-host/&lt;sessionId&gt;</c> location.
    /// </summary>
    public string? ProfileDirectory { get; init; }

    /// <summary>
    /// Gets the maximum time to wait for the launched dev host to report ready over RPC.
    /// </summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(45);
}

/// <summary>
/// Summarizes the live status and loaded mod states of a running isolated dev host.
/// </summary>
public sealed record ModDevHostStatus(
    string SessionId,
    int ProcessId,
    bool IsHeadless,
    bool IsReady,
    bool IsRestartRequired,
    string ProfileDirectory,
    string LogFilePath,
    string ProcessLogPath,
    ModLaunchMode LaunchMode,
    IReadOnlyList<ModDevHostModInfo> Mods,
    IReadOnlyList<string> Diagnostics
);

/// <summary>
/// Describes one mod known inside the isolated dev host.
/// </summary>
public sealed record ModDevHostModInfo(
    string Id,
    string Version,
    string SourceId,
    bool IsEnabled,
    ModState State,
    ModSkipReason? SkipReason,
    IReadOnlyList<string> Diagnostics
);

/// <summary>
/// Summarizes a mod lifecycle action inside the isolated dev host.
/// </summary>
public sealed record ModDevHostOperationOutcome(
    bool IsSuccess,
    ModOperationStatus Status,
    string? Message,
    IReadOnlyList<string> Diagnostics,
    [property: System.Text.Json.Serialization.JsonIgnore] IDynamicLocaleKey? MessageKey = null
);
