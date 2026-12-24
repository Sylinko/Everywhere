using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Interop;
using Microsoft.Extensions.DependencyInjection;
using ShadUI;

namespace Everywhere.Core.Tests.Common;

/// <summary>
/// Protects effective reduced-motion resolution, live OS change propagation, and isolation from throwaway settings instances.
/// </summary>
public sealed class ReducedMotionCoordinatorTests
{
    private bool _previousReducedMotion;

    [SetUp]
    public void SetUp()
    {
        _previousReducedMotion = MotionAssist.IsReducedMotion;
        MotionAssist.IsReducedMotion = false;
    }

    [TearDown]
    public void TearDown()
    {
        MotionAssist.IsReducedMotion = _previousReducedMotion;
    }

    [AvaloniaTest]
    public async Task Coordinator_WhenModeOrSystemPreferenceChanges_UpdatesMotionAssist()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        using var systemMotion = new FakeSystemMotionSettings(isPreferred: true);
        using var coordinator = new ReducedMotionCoordinator(settings, systemMotion);

        await coordinator.InitializeAsync(CancellationToken.None);
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.True);

        systemMotion.SetPreferred(false);
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.False);

        settings.Display.ReduceMotion = ReduceMotionMode.On;
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.True);

        // Explicit On ignores OS updates.
        systemMotion.SetPreferred(false);
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.True);

        settings.Display.ReduceMotion = ReduceMotionMode.Off;
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.False);

        // Explicit Off ignores OS updates.
        systemMotion.SetPreferred(true);
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.False);

        settings.Display.ReduceMotion = ReduceMotionMode.System;
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.True);
    }

    [AvaloniaTest]
    public async Task ThrowawaySettingsInstance_WhenMutated_DoesNotAffectGlobalReducedMotion()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var liveSettings = new Settings(services);
        using var systemMotion = new FakeSystemMotionSettings(isPreferred: false);
        using var coordinator = new ReducedMotionCoordinator(liveSettings, systemMotion);

        await coordinator.InitializeAsync(CancellationToken.None);
        Dispatcher.UIThread.RunJobs();
        Assert.That(MotionAssist.IsReducedMotion, Is.False);

        // Mirrors SettingsInitializer.ValidateMigratedSettings constructing a temporary Settings instance.
        var throwawaySettings = new Settings(services);
        throwawaySettings.Display.ReduceMotion = ReduceMotionMode.On;
        Dispatcher.UIThread.RunJobs();

        Assert.That(MotionAssist.IsReducedMotion, Is.False);
    }

    private sealed class FakeSystemMotionSettings(bool isPreferred) : ISystemMotionSettings
    {
        public bool IsReducedMotionPreferred { get; private set; } = isPreferred;

        public event EventHandler<bool>? ReducedMotionPreferredChanged;

        public void SetPreferred(bool value)
        {
            IsReducedMotionPreferred = value;
            ReducedMotionPreferredChanged?.Invoke(this, value);
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
