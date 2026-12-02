using Everywhere.Modding.Abstractions;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Exposes the in-process headless Everywhere host services, loaded mod catalog,
/// isolated data directory, and UI dispatcher helpers to mod tests.
/// </summary>
public interface IModTestContext
{
    /// <summary>
    /// Gets the live host service provider for the active test host.
    /// </summary>
    IServiceProvider Services { get; }

    /// <summary>
    /// Gets a snapshot view of mods currently known to and managed by the test host.
    /// </summary>
    IModCatalog Mods { get; }

    /// <summary>
    /// Gets the live mod manager controlling mod lifecycle inside the test host.
    /// </summary>
    IModManager ModManager { get; }

    /// <summary>
    /// Gets whether the test host is running on Avalonia's Headless + Skia platform.
    /// </summary>
    bool IsHeadless { get; }

    /// <summary>
    /// Gets the isolated writable data root directory for the current test host instance.
    /// </summary>
    string DataDirectory { get; }

    /// <summary>
    /// Gets the staged mod directories discovered from assembly metadata or explicit test host options.
    /// </summary>
    IReadOnlyList<string> StagedModPaths { get; }

    /// <summary>
    /// Validates <paramref name="modId"/> and ensures its isolated writable data directory exists.
    /// </summary>
    string GetModDataDirectory(string modId);

    /// <summary>
    /// Executes <paramref name="action"/> on Avalonia's UI dispatcher thread.
    /// </summary>
    Task InvokeOnUIThreadAsync(Action action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes <paramref name="func"/> on Avalonia's UI dispatcher thread and returns its result.
    /// </summary>
    Task<T> InvokeOnUIThreadAsync<T>(Func<T> func, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes <paramref name="func"/> on Avalonia's UI dispatcher thread and awaits the returned task.
    /// </summary>
    Task InvokeOnUIThreadAsync(Func<Task> func, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes <paramref name="func"/> on Avalonia's UI dispatcher thread and awaits its result.
    /// </summary>
    Task<T> InvokeOnUIThreadAsync<T>(Func<Task<T>> func, CancellationToken cancellationToken = default);

    /// <summary>
    /// Drains queued background and UI dispatcher work so pending visual updates and bindings settle.
    /// </summary>
    Task DrainUIAsync(CancellationToken cancellationToken = default);
}
