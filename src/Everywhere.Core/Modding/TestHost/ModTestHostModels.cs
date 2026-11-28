using Everywhere.Modding.Abstractions;

namespace Everywhere.Modding.TestHost;

/// <summary>
/// Options for launching an isolated mod test host process via <see cref="IModTestHostService"/>.
/// </summary>
public sealed record ModTestHostLaunchOptions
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
    /// <c>~/.everywhere/sessions/mod-host/&lt;sessionId&gt;</c> after stopping; when omitted, an ephemeral session ID
    /// is generated and cleaned up automatically when stopped.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets an optional profile root directory; overrides the default <c>sessions/mod-host/&lt;sessionId&gt;</c> location.
    /// </summary>
    public string? ProfileDirectory { get; init; }

    /// <summary>
    /// Gets the maximum time to wait for the launched test host to report ready over RPC.
    /// </summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(45);
}

/// <summary>
/// Summarizes the live status and loaded mod states of a running isolated test host.
/// </summary>
public sealed record ModTestHostStatus(
    string SessionId,
    int ProcessId,
    bool IsHeadless,
    bool IsReady,
    bool IsRestartRequired,
    string ProfileDirectory,
    string LogFilePath,
    string ProcessLogPath,
    ModLaunchMode LaunchMode,
    IReadOnlyList<ModTestHostModInfo> Mods,
    IReadOnlyList<string> Diagnostics
);

/// <summary>
/// Describes one mod known inside the isolated test host.
/// </summary>
public sealed record ModTestHostModInfo(
    string Id,
    string Version,
    string SourceId,
    bool IsEnabled,
    ModState State,
    ModSkipReason? SkipReason,
    IReadOnlyList<string> Diagnostics
);

/// <summary>
/// Summarizes a mod lifecycle action inside the isolated test host.
/// </summary>
public sealed record ModTestHostOperationOutcome(
    bool IsSuccess,
    ModOperationStatus Status,
    string? Message,
    IReadOnlyList<string> Diagnostics
);

/// <summary>
/// Describes an open Avalonia window inside the isolated test host.
/// </summary>
public sealed record ModTestHostWindowInfo(
    string WindowId,
    string Title,
    string TypeName,
    bool IsVisible,
    bool IsActive,
    int Width,
    int Height
);

/// <summary>
/// Describes the outcome of opening or navigating to a page in the isolated test host.
/// </summary>
public sealed record ModTestHostNavigationOutcome(
    bool IsSuccess,
    string? WindowId,
    string? ResolvedRoute,
    string? Message
);

/// <summary>
/// Represents a bounded node in an Avalonia visual tree snapshot.
/// </summary>
public sealed record ModTestHostVisualNode(
    string ControlType,
    string? Name,
    string? Text,
    bool IsVisible,
    bool IsEnabled,
    double X,
    double Y,
    double Width,
    double Height,
    IReadOnlyList<ModTestHostVisualNode> Children
);

/// <summary>
/// Contains a PNG screenshot rendered by the isolated test host.
/// </summary>
public sealed record ModTestHostScreenshot(
    string WindowId,
    int Width,
    int Height,
    byte[] PngBytes
);

/// <summary>
/// Specifies the action performed by <see cref="IModTestHostSession.InteractUiAsync"/>.
/// </summary>
public enum ModTestHostUiAction
{
    /// <summary>Invokes a button or dispatches a pointer click at the matched control or coordinates.</summary>
    Click,

    /// <summary>Focuses the matched input control or sets its text.</summary>
    InputText
}

/// <summary>
/// Parameters for interacting with a control in the isolated test host UI.
/// </summary>
public sealed record ModTestHostInteractionRequest(
    ModTestHostUiAction Action,
    string? WindowId = null,
    string? TargetName = null,
    string? TargetText = null,
    double? X = null,
    double? Y = null,
    string? Text = null
);

/// <summary>
/// Outcome of a UI interaction inside the isolated test host.
/// </summary>
public sealed record ModTestHostInteractionOutcome(
    bool IsSuccess,
    string? MatchedControl,
    string? Message
);
