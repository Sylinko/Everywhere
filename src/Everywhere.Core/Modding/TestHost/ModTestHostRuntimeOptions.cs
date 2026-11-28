namespace Everywhere.Modding.TestHost;

/// <summary>
/// Captures parsed startup options for an isolated mod test host instance.
/// </summary>
public sealed record ModTestHostRuntimeOptions
{
    /// <summary>
    /// Default empty options representing a normal interactive primary instance.
    /// </summary>
    public static ModTestHostRuntimeOptions Default { get; } = new();

    /// <summary>
    /// Gets whether side-effect isolation is active (skipping global locks, hotkeys, tray, updater, cloud sync, telemetry, and modal dialogs).
    /// </summary>
    public bool IsIsolated { get; init; }

    /// <summary>
    /// Gets whether Avalonia should run on the Headless + Skia platform instead of a visible desktop window backend.
    /// </summary>
    public bool IsHeadless { get; init; }

    /// <summary>
    /// Gets the optional NamedPipe endpoint name over which the test host exposes <c>IModTestHostRpc</c>.
    /// </summary>
    public string? ControlPipeName { get; init; }

    /// <summary>
    /// Gets local mod archive (<c>.zip</c>) or unpacked directory paths requested via <c>--dev-mod</c>.
    /// </summary>
    public IReadOnlyList<string> DevModPaths { get; init; } = [];

    /// <summary>
    /// Gets whether default built-in mod activation should be suppressed in favor of explicitly supplied dev mods.
    /// </summary>
    public bool OnlyDevMods { get; init; }
}
