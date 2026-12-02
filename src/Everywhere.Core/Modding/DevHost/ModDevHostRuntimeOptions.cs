namespace Everywhere.Modding.DevHost;

/// <summary>
/// Captures parsed startup options for an isolated mod dev host instance.
/// </summary>
public sealed record ModDevHostRuntimeOptions
{
    /// <summary>
    /// Default empty options representing a normal interactive primary instance.
    /// </summary>
    public static ModDevHostRuntimeOptions Default { get; } = new();

    /// <summary>
    /// Gets whether side-effect isolation is active (skipping global locks, hotkeys, tray, updater, cloud sync, telemetry, and modal dialogs).
    /// </summary>
    public bool IsDevHost { get; init; }

    /// <summary>
    /// Gets whether Avalonia should run on the Headless + Skia platform instead of a visible desktop window backend.
    /// </summary>
    public bool IsHeadless { get; init; }

    /// <summary>
    /// Gets the optional NamedPipe endpoint name over which the dev host exposes <c>IModDevHostRpc</c>.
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

    /// <summary>
    /// Gets the optional compiled mod test assembly path executed via <c>--run-tests</c>.
    /// </summary>
    public string? RunTestsAssemblyPath { get; init; }

    /// <summary>
    /// Gets the optional filter expression forwarded via <c>--test-filter</c>.
    /// </summary>
    public string? TestFilter { get; init; }

    /// <summary>
    /// Gets whether discovery-only listing (<c>--list-tests</c>) was requested instead of test execution.
    /// </summary>
    public bool ShouldListTests { get; init; }

    /// <summary>
    /// Gets whether <c>--run-tests</c> should continue running tests even when a mod fails to load or activate.
    /// </summary>
    public bool ShouldAllowModLoadFailure { get; init; }
}
