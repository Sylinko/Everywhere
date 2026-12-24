namespace Everywhere.Interop;

/// <summary>
/// Reads and monitors the operating system reduced-motion or animation accessibility preference.
/// </summary>
public interface ISystemMotionSettings : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// Gets whether the operating system currently prefers reduced motion (or has UI animations disabled).
    /// </summary>
    bool IsReducedMotionPreferred { get; }

    /// <summary>
    /// Raised when <see cref="IsReducedMotionPreferred"/> changes at runtime.
    /// Subscribers must not block the native message, notification, or D-Bus reader thread.
    /// </summary>
    event EventHandler<bool>? ReducedMotionPreferredChanged;

    /// <summary>
    /// Performs asynchronous initialization for providers that require IPC (for example, Linux XDG Portal D-Bus).
    /// Providers that read synchronously may return <see cref="Task.CompletedTask"/>.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
