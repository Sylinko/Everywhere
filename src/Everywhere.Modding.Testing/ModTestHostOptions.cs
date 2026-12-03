using System.Reflection;
using Everywhere.Modding.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Configures an isolated in-process <see cref="ModTestHost"/> instance.
/// </summary>
public sealed record ModTestHostOptions
{
    /// <summary>
    /// Gets explicit local mod <c>.zip</c> archives or staged directories to expose on startup.
    /// Automatically imported during startup when <see cref="ShouldAutoLoadDevModPaths"/> is <c>true</c>.
    /// When empty and <see cref="ShouldAutoLoadStagedMods"/> is <c>true</c>, staged mod paths
    /// emitted via assembly metadata are loaded automatically.
    /// </summary>
    public IReadOnlyList<string> DevModPaths { get; init; } = [];

    /// <summary>
    /// Gets an optional override for the installed Everywhere host directory or macOS <c>.app</c> bundle.
    /// </summary>
    public string? HostDirectory { get; init; }

    /// <summary>
    /// Gets whether staged mods emitted via assembly metadata should be loaded automatically on startup
    /// when <see cref="DevModPaths"/> is empty. Defaults to <c>true</c>.
    /// </summary>
    public bool ShouldAutoLoadStagedMods { get; init; } = true;

    /// <summary>
    /// Gets whether explicit <see cref="DevModPaths"/> should be imported automatically on host startup.
    /// Set to <c>false</c> to expose <see cref="IModTestContext.StagedModPaths"/> without auto-loading them
    /// before pre-activation setup. Defaults to <c>true</c>.
    /// </summary>
    public bool ShouldAutoLoadDevModPaths { get; init; } = true;

    /// <summary>
    /// Gets whether built-in mods should be skipped so only explicitly supplied dev mods load. Defaults to <c>true</c>.
    /// </summary>
    public bool IsOnlyDevMods { get; init; } = true;

    /// <summary>
    /// Gets whether host startup should continue even when one or more requested dev mods fail to load or activate.
    /// </summary>
    public bool ShouldAllowModLoadFailure { get; init; }

    /// <summary>
    /// Gets whether <see cref="ModTestHost.RunAsync"/> dispatches the test body onto Avalonia's UI thread. Defaults to <c>true</c>.
    /// </summary>
    public bool ShouldRunOnUIThread { get; init; } = true;

    /// <summary>
    /// Gets whether standard <c>Everywhere.Core</c> settings, storage, chat, modding, and UI services are registered.
    /// </summary>
    public bool ShouldRegisterCoreServices { get; init; } = true;

    /// <summary>
    /// Gets optional <see cref="ModEngineOptions"/> overriding callback timeouts and GC collection retry behavior.
    /// </summary>
    public ModEngineOptions? EngineOptions { get; init; }

    /// <summary>
    /// Gets an optional callback to register additional services or overrides before building the container.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>
    /// Gets the test assembly whose metadata supplies staged mods and host directory defaults.
    /// </summary>
    public Assembly? TestAssembly { get; init; }
}
