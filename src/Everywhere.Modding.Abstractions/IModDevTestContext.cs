namespace Everywhere.Modding.Abstractions;

/// <summary>
/// Exposes the running isolated Mod Dev Host services, mod catalog, data paths, and UI thread helpers
/// to <see cref="ModDevTestAttribute"/> test methods.
/// </summary>
/// <remarks>
/// All tests within a single <c>dotnet test</c> run execute sequentially inside the same isolated
/// Mod Dev Host process and share its <see cref="DataDirectory"/>. Tests that mutate host or persistent
/// state should clean up after themselves or isolate state with unique keys/subdirectories.
/// <para/>
/// Test assemblies are loaded into a collectible <see cref="System.Runtime.Loader.AssemblyLoadContext"/>
/// that shares host and abstraction assemblies with the default context, whereas activated mods run in
/// their own isolated load contexts. Verify loaded mods through host contracts (<see cref="Services"/>,
/// <see cref="Mods"/>, and UI/extension surfaces) rather than adding a direct <c>&lt;ProjectReference&gt;</c>
/// to a mod assembly, which would split runtime type identity across contexts.
/// </remarks>
public interface IModDevTestContext
{
    /// <summary>
    /// Gets the live host service provider inside the running dev host instance.
    /// </summary>
    IServiceProvider Services { get; }

    /// <summary>
    /// Gets a snapshot view of mods currently known to and managed by the host.
    /// </summary>
    IModCatalog Mods { get; }

    /// <summary>
    /// Gets whether the current dev host instance is running on Avalonia's Headless + Skia platform.
    /// </summary>
    bool IsHeadless { get; }

    /// <summary>
    /// Gets the isolated writable data root directory for the current dev host test session.
    /// </summary>
    string DataDirectory { get; }

    /// <summary>
    /// Executes <paramref name="action"/> synchronously on Avalonia's UI dispatcher thread.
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
