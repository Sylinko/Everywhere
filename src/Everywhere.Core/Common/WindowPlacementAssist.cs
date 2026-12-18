using Avalonia.Controls;
using Everywhere.Configuration;
using Everywhere.Interop;

namespace Everywhere.Common;

/// <summary>
/// Provides methods to assist with saving and restoring window placement (position, size, and state) for Avalonia windows.
/// </summary>
public static class WindowPlacementAssist
{
    /// <summary>
    /// Attaches window placement saving and restoring behavior to the specified window.
    /// </summary>
    /// <param name="window">The target window.</param>
    /// <param name="keyValueStorage">The storage backing persisted placements.</param>
    /// <param name="key">The unique storage suffix key.</param>
    /// <param name="safetyPadding">Screen edge safety margin in physical pixels.</param>
    /// <param name="windowHelper">Optional native window helper used to query and seed OS restored bounds.</param>
    public static void Attach(
        Window window,
        IKeyValueStorage keyValueStorage,
        string key,
        double safetyPadding = 20d,
        IWindowHelper? windowHelper = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var storageKey = $"WindowPlacement.{key}";
        WindowPlacement? lastNormalPlacement = null;
        WindowPlacement? pendingNormalRestorePlacement = null;
        WindowPlacement? pendingShowMaximizePlacement = null;
        var previousWindowState = window.WindowState;
        var isRestoring = false;

        if (window.IsInitialized)
        {
            AttachAndRestore();
        }
        else
        {
            window.Initialized += HandleWindowInitialized;
        }

        void AttachAndRestore()
        {
            RestoreWindowPlacement();
            window.PositionChanged += HandleWindowPositionChanged;
            window.Resized += HandleWindowResized;
            window.PropertyChanged += HandleWindowPropertyChanged;
            window.Closed += HandleWindowClosed;
        }

        void HandleWindowInitialized(object? o, EventArgs e)
        {
            window.Initialized -= HandleWindowInitialized;
            AttachAndRestore();
        }

        void HandleWindowPositionChanged(object? o, PixelPointEventArgs e)
        {
            SaveWindowPlacement();
        }

        void HandleWindowResized(object? o, WindowResizedEventArgs e)
        {
            SaveWindowPlacement();
        }

        void HandleWindowPropertyChanged(object? o, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Window.WindowStateProperty)
            {
                if (isRestoring)
                {
                    previousWindowState = window.WindowState;
                    return;
                }

                HandleWindowStateChanged();
            }
            else if (e.Property == Visual.IsVisibleProperty &&
                     window.IsVisible &&
                     pendingShowMaximizePlacement is { } maximizePlacement)
            {
                pendingShowMaximizePlacement = null;
                ReapplyMaximizeOnFirstShow(maximizePlacement);
            }
        }

        void HandleWindowClosed(object? o, EventArgs e)
        {
            window.Initialized -= HandleWindowInitialized;
            window.Closed -= HandleWindowClosed;
            window.PropertyChanged -= HandleWindowPropertyChanged;
            window.Resized -= HandleWindowResized;
            window.PositionChanged -= HandleWindowPositionChanged;
        }

        void RestoreWindowPlacement()
        {
            if (keyValueStorage.Get<WindowPlacement?>(storageKey) is not { } placement)
            {
                if (window.WindowState == WindowState.Normal)
                {
                    lastNormalPlacement = CaptureCurrentNormalPlacement();
                }

                previousWindowState = window.WindowState;
                return;
            }

            double x, y;
            if (window.Screens.All.Count == 0)
            {
                x = placement.X;
                y = placement.Y;
            }
            else
            {
                // Calculate scaling based on the target screen
                var targetScreen = window.Screens.ScreenFromPoint(placement.Position)
                    ?? window.Screens.Primary
                    ?? window.Screens.All.FirstOrDefault();
                var scaling = targetScreen?.Scaling ?? 1.0;

                var screenBounds = targetScreen?.WorkingArea ?? default;
                var actualWidth = placement.Width <= 0 ? 200d : placement.Width * scaling;
                var actualHeight = placement.Height <= 0 ? 200d : placement.Height * scaling;
                safetyPadding = Math.Max(0, safetyPadding);

                x = Math.Clamp(
                    placement.X,
                    screenBounds.X + safetyPadding,
                    Math.Max(screenBounds.X + safetyPadding, screenBounds.Right - actualWidth - safetyPadding));

                y = Math.Clamp(
                    placement.Y,
                    screenBounds.Y + safetyPadding,
                    Math.Max(screenBounds.Y + safetyPadding, screenBounds.Bottom - actualHeight - safetyPadding));
            }

            var clampedPosition = new PixelPoint((int)x, (int)y);
            var normalPlacement = new WindowPlacement(
                clampedPosition,
                placement.Width,
                placement.Height,
                WindowState.Normal);
            lastNormalPlacement = normalPlacement;

            var targetState = placement.WindowState == WindowState.Minimized
                ? WindowState.Normal
                : placement.WindowState;

            isRestoring = true;
            try
            {
                // Restore normal bounds first so that maximizing works from the saved screen and restored rect.
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                ApplyNormalGeometry(normalPlacement);

                if (targetState == WindowState.Maximized)
                {
                    var normalClientSize = ResolveConcreteClientSize(normalPlacement);
                    var usedNative = windowHelper?.TrySetRestoredBounds(window, clampedPosition, normalClientSize) ?? false;
                    window.WindowState = WindowState.Maximized;
                    usedNative = (windowHelper?.TrySetRestoredBounds(window, clampedPosition, normalClientSize) ?? false) || usedNative;

                    pendingNormalRestorePlacement = usedNative ? null : normalPlacement;
                    pendingShowMaximizePlacement = window.IsVisible ? null : normalPlacement;
                }
                else
                {
                    pendingNormalRestorePlacement = null;
                    pendingShowMaximizePlacement = null;
                    window.WindowState = targetState;
                }

                previousWindowState = window.WindowState;
            }
            finally
            {
                isRestoring = false;
            }
        }

        void ReapplyMaximizeOnFirstShow(WindowPlacement normalPlacement)
        {
            var normalClientSize = ResolveConcreteClientSize(normalPlacement);
            isRestoring = true;
            try
            {
                var usedNative = windowHelper?.TrySetRestoredBounds(window, normalPlacement.Position, normalClientSize) ?? false;
                if (window.WindowState != WindowState.Maximized)
                {
                    window.WindowState = WindowState.Maximized;
                    usedNative = (windowHelper?.TrySetRestoredBounds(window, normalPlacement.Position, normalClientSize) ?? false) || usedNative;
                }

                pendingNormalRestorePlacement = usedNative ? null : normalPlacement;
                previousWindowState = window.WindowState;
            }
            finally
            {
                isRestoring = false;
            }
        }

        void HandleWindowStateChanged()
        {
            var currentState = window.WindowState;
            var wasMaximizedOrFullScreen = previousWindowState is WindowState.Maximized or WindowState.FullScreen;
            previousWindowState = currentState;

            if (currentState == WindowState.Normal &&
                wasMaximizedOrFullScreen &&
                pendingNormalRestorePlacement is { } pendingRestore)
            {
                pendingNormalRestorePlacement = null;
                isRestoring = true;
                try
                {
                    ApplyNormalGeometry(pendingRestore);
                }
                finally
                {
                    isRestoring = false;
                }

                lastNormalPlacement = pendingRestore;
                keyValueStorage.Set(storageKey, pendingRestore);
                return;
            }

            SaveWindowPlacement();
        }

        void SaveWindowPlacement()
        {
            if (isRestoring || window.WindowState == WindowState.Minimized)
            {
                return;
            }

            PixelPoint nativePosition = default;
            Size nativeClientSize = default;
            var nativeState = window.WindowState;
            var hasNative = windowHelper is not null && windowHelper.TryGetRestoredBounds(
                window,
                out nativePosition,
                out nativeClientSize,
                out nativeState);

            if (hasNative && nativeState == WindowState.Minimized)
            {
                return;
            }

            var effectiveState = hasNative && nativeState is WindowState.Maximized or WindowState.FullScreen
                ? nativeState
                : window.WindowState;

            if (effectiveState == WindowState.Normal)
            {
                // Avoid overwriting restored normal bounds if a fallback restore is still pending on a cross-platform backend.
                if (pendingNormalRestorePlacement is not null)
                {
                    return;
                }

                var placement = CaptureCurrentNormalPlacement();
                lastNormalPlacement = placement;
                keyValueStorage.Set(storageKey, placement);
                return;
            }

            if (effectiveState is WindowState.Maximized or WindowState.FullScreen)
            {
                var baseNormal = ResolveBaseNormalPlacement(hasNative, nativePosition, nativeClientSize);
                lastNormalPlacement = baseNormal;
                baseNormal.WindowState = effectiveState;
                keyValueStorage.Set(storageKey, baseNormal);
            }
        }

        WindowPlacement ResolveBaseNormalPlacement(bool hasNative, PixelPoint nativePosition, Size nativeClientSize)
        {
            if (lastNormalPlacement is { } known)
            {
                return known;
            }

            if (keyValueStorage.Get<WindowPlacement?>(storageKey) is { } stored)
            {
                stored.WindowState = WindowState.Normal;
                return stored;
            }

            if (hasNative && nativeClientSize.Width > 0 && nativeClientSize.Height > 0)
            {
                return new WindowPlacement(
                    nativePosition,
                    (int)Math.Round(nativeClientSize.Width),
                    (int)Math.Round(nativeClientSize.Height),
                    WindowState.Normal);
            }

            return CaptureCurrentNormalPlacement();
        }

        WindowPlacement CaptureCurrentNormalPlacement()
        {
            var rawWidth = double.IsFinite(window.Width) && window.Width > 0
                ? window.Width
                : double.IsFinite(window.ClientSize.Width) && window.ClientSize.Width > 0
                    ? window.ClientSize.Width
                    : window.Bounds.Width;
            var rawHeight = double.IsFinite(window.Height) && window.Height > 0
                ? window.Height
                : double.IsFinite(window.ClientSize.Height) && window.ClientSize.Height > 0
                    ? window.ClientSize.Height
                    : window.Bounds.Height;

            var (width, height) = window.SizeToContent switch
            {
                SizeToContent.Width => (-1, rawHeight > 0 ? (int)Math.Round(rawHeight) : -1),
                SizeToContent.Height => (rawWidth > 0 ? (int)Math.Round(rawWidth) : -1, -1),
                SizeToContent.Manual => (
                    rawWidth > 0 ? (int)Math.Round(rawWidth) : -1,
                    rawHeight > 0 ? (int)Math.Round(rawHeight) : -1),
                _ => (-1, -1)
            };

            return new WindowPlacement(window.Position, width, height, WindowState.Normal);
        }

        void ApplyNormalGeometry(WindowPlacement normalPlacement)
        {
            window.Position = normalPlacement.Position;
            window.SizeToContent = (normalPlacement.Width, normalPlacement.Height) switch
            {
                (< 0, < 0) => SizeToContent.WidthAndHeight,
                (< 0, _) => SizeToContent.Height,
                (_, < 0) => SizeToContent.Width,
                _ => SizeToContent.Manual
            };

            if (normalPlacement.Width > 0) window.Width = normalPlacement.Width;
            if (normalPlacement.Height > 0) window.Height = normalPlacement.Height;
        }

        Size ResolveConcreteClientSize(WindowPlacement normalPlacement)
        {
            var fallbackWidth = double.IsFinite(window.Bounds.Width) && window.Bounds.Width > 0
                ? window.Bounds.Width
                : Math.Max(400d, window.MinWidth);
            var fallbackHeight = double.IsFinite(window.Bounds.Height) && window.Bounds.Height > 0
                ? window.Bounds.Height
                : Math.Max(300d, window.MinHeight);

            return new Size(
                normalPlacement.Width > 0 ? normalPlacement.Width : fallbackWidth,
                normalPlacement.Height > 0 ? normalPlacement.Height : fallbackHeight);
        }
    }
}