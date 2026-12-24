using AppKit;
using Everywhere.Interop;
using Everywhere.Modding.DevHost;
using Foundation;

namespace Everywhere.Mac.Interop;

/// <summary>
/// Reads and observes macOS Reduce Motion via <see cref="NSWorkspace.AccessibilityDisplayShouldReduceMotion"/>
/// and <see cref="NSWorkspace.DisplayOptionsDidChangeNotification"/>.
/// </summary>
internal sealed class MacSystemMotionSettings : ISystemMotionSettings
{
    /// <inheritdoc />
    public bool IsReducedMotionPreferred => Volatile.Read(ref _isReducedMotionPreferred) != 0;

    /// <inheritdoc />
    public event EventHandler<bool>? ReducedMotionPreferredChanged;

    private readonly bool _isHeadless;
    private NSObject? _observer;
    private int _isReducedMotionPreferred;
    private bool _isDisposed;

    public MacSystemMotionSettings(ModDevHostRuntimeOptions? devHostOptions = null)
    {
        _isHeadless = devHostOptions is { IsHeadless: true };
        if (_isHeadless) return;

        _isReducedMotionPreferred = QuerySystemReducedMotion() ? 1 : 0;
        _observer = NSWorkspace.SharedWorkspace.NotificationCenter.AddObserver(
            NSWorkspace.DisplayOptionsDidChangeNotification,
            HandleDisplayOptionsChanged);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        if (_observer is not null)
        {
            NSWorkspace.SharedWorkspace.NotificationCenter.RemoveObserver(_observer);
            _observer.Dispose();
            _observer = null;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void HandleDisplayOptionsChanged(NSNotification notification)
    {
        if (_isDisposed || _isHeadless) return;

        // AccessibilityDisplayOptionsDidChangeNotification fires for contrast, transparency, and color
        // changes too, so re-read and emit only when Reduce Motion actually changes.
        var next = QuerySystemReducedMotion() ? 1 : 0;
        var previous = Interlocked.Exchange(ref _isReducedMotionPreferred, next);
        if (previous != next)
        {
            ReducedMotionPreferredChanged?.Invoke(this, next != 0);
        }
    }

    private static bool QuerySystemReducedMotion()
    {
        try
        {
            return NSWorkspace.SharedWorkspace.AccessibilityDisplayShouldReduceMotion;
        }
        catch
        {
            return false;
        }
    }
}
