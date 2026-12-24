using Everywhere.Interop;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Everywhere.Windows.Interop;

/// <summary>
/// Reads and observes the Windows client-area animation preference via <c>SPI_GETCLIENTAREAANIMATION</c>
/// and <c>WM_SETTINGCHANGE</c> broadcasts on <see cref="MessageWindow.Shared"/>.
/// </summary>
internal sealed class WindowsSystemMotionSettings : ISystemMotionSettings
{
    /// <inheritdoc />
    public bool IsReducedMotionPreferred => Volatile.Read(ref _isReducedMotionPreferred) != 0;

    /// <inheritdoc />
    public event EventHandler<bool>? ReducedMotionPreferredChanged;

    private readonly IDisposable _settingChangeSubscription;
    private int _isReducedMotionPreferred;
    private bool _isDisposed;

    public WindowsSystemMotionSettings()
    {
        _isReducedMotionPreferred = QuerySystemReducedMotion() ? 1 : 0;
        _settingChangeSubscription = MessageWindow.Shared.AddHandler(
            (uint)WINDOW_MESSAGE.WM_SETTINGCHANGE,
            HandleSettingChanged);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _settingChangeSubscription.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private void HandleSettingChanged(in MSG msg)
    {
        if (_isDisposed) return;

        // Windows Settings and RDP reconnects may broadcast WM_SETTINGCHANGE with wParam == 0 or
        // "UserPreferencesMask" rather than SPI_SETCLIENTAREAANIMATION, so re-query and deduplicate.
        var next = QuerySystemReducedMotion() ? 1 : 0;
        var previous = Interlocked.Exchange(ref _isReducedMotionPreferred, next);
        if (previous != next)
        {
            ReducedMotionPreferredChanged?.Invoke(this, next != 0);
        }
    }

    private static unsafe bool QuerySystemReducedMotion()
    {
        var animationsEnabled = 1;
        return PInvoke.SystemParametersInfo(
            SYSTEM_PARAMETERS_INFO_ACTION.SPI_GETCLIENTAREAANIMATION,
            0,
            &animationsEnabled,
            0) && animationsEnabled == 0;
    }
}
