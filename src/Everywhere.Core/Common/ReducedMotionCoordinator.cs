using System.Diagnostics.Metrics;
using System.ComponentModel;
using Avalonia.Threading;
using Everywhere.Configuration;
using Everywhere.Interop;
using ShadUI;

namespace Everywhere.Common;

/// <summary>
/// Resolves the effective <see cref="MotionAssist.IsReducedMotion"/> flag from
/// <see cref="DisplaySettings.ReduceMotion"/> and the optional platform <see cref="ISystemMotionSettings"/>,
/// keeping telemetry isolated from throwaway settings instances constructed during migration validation.
/// </summary>
public sealed class ReducedMotionCoordinator(Settings settings, ISystemMotionSettings? systemMotionSettings = null) : IAsyncInitializer, IDisposable
{
    private static readonly Meter Meter = new(typeof(SettingsBase).FullName ?? "Everywhere.Configuration.SettingsBase", RuntimeConstants.Version.ToString());
    private static readonly Gauge<int> ReduceMotionModeGauge = Meter.CreateGauge<int>($"settings.{nameof(DisplaySettings.ReduceMotion)}");
    private static readonly Gauge<int> SystemReducedMotionGauge = Meter.CreateGauge<int>("settings.SystemReducedMotionPreferred");

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Settings + 1;

    private bool IsDisposed => Volatile.Read(ref _isDisposed) != 0;

    private bool _isInitialized;
    private int _isDisposed;

    /// <summary>
    /// Applies the initial operating system preference early during <c>App.Initialize()</c>,
    /// before settings finish loading on a background thread.
    /// </summary>
    public void ApplyInitialPreference()
    {
        if (IsDisposed) return;
        ApplyEffectiveState(recordTelemetry: false);
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (IsDisposed || _isInitialized) return;
        _isInitialized = true;

        if (systemMotionSettings is not null)
        {
            await systemMotionSettings.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (IsDisposed) return;
            systemMotionSettings.ReducedMotionPreferredChanged += HandleSystemReducedMotionChanged;
        }

        settings.Display.PropertyChanged += HandleDisplaySettingsPropertyChanged;
        ApplyEffectiveState(recordTelemetry: true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0) return;

        settings.Display.PropertyChanged -= HandleDisplaySettingsPropertyChanged;
        if (systemMotionSettings is not null)
        {
            systemMotionSettings.ReducedMotionPreferredChanged -= HandleSystemReducedMotionChanged;
        }
    }

    /// <summary>
    /// Resolves the effective reduced-motion flag from the configured mode and OS preference.
    /// </summary>
    public static bool ResolveEffectiveReducedMotion(ReduceMotionMode mode, bool isSystemReducedMotionPreferred) =>
        mode switch
        {
            ReduceMotionMode.On => true,
            ReduceMotionMode.Off => false,
            _ => isSystemReducedMotionPreferred,
        };

    private void HandleDisplaySettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(DisplaySettings.ReduceMotion) or null or "")) return;
        ApplyEffectiveState(recordTelemetry: true);
    }

    private void HandleSystemReducedMotionChanged(object? sender, bool isReducedMotionPreferred)
    {
        if (IsDisposed) return;
        SystemReducedMotionGauge.Record(isReducedMotionPreferred ? 1 : 0);
        if (settings.Display.ReduceMotion == ReduceMotionMode.System)
        {
            Dispatcher.UIThread.PostOnDemand(() =>
            {
                if (!IsDisposed)
                {
                    MotionAssist.IsReducedMotion = isReducedMotionPreferred;
                }
            });
        }
    }

    private void ApplyEffectiveState(bool recordTelemetry)
    {
        var mode = settings.Display.ReduceMotion;
        var isSystemPreferred = systemMotionSettings?.IsReducedMotionPreferred ?? false;
        var isEffectiveReducedMotion = ResolveEffectiveReducedMotion(mode, isSystemPreferred);

        if (recordTelemetry)
        {
            ReduceMotionModeGauge.Record((int)mode);
            SystemReducedMotionGauge.Record(isSystemPreferred ? 1 : 0);
        }

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            if (!IsDisposed)
            {
                MotionAssist.IsReducedMotion = isEffectiveReducedMotion;
            }
        });
    }
}
