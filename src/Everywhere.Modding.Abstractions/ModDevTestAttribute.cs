namespace Everywhere.Modding.Abstractions;

/// <summary>
/// Marks a method in a mod test assembly to be discovered and executed inside an isolated
/// Everywhere Mod Dev Host process.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ModDevTestAttribute : Attribute
{
    /// <summary>
    /// Gets an optional human-readable name shown in test output and matched by plain substring filters.
    /// </summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// Gets an optional skip reason; when non-empty, discovery marks the test as skipped without executing it.
    /// </summary>
    public string? Skip { get; init; }

    /// <summary>
    /// Gets whether the host test runner should invoke this method directly on Avalonia's UI dispatcher thread.
    /// </summary>
    public bool RunOnUIThread { get; init; }
}
