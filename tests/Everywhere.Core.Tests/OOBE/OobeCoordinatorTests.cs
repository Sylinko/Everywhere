using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.Core.Tests.Configuration;
using Everywhere.Interop;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ShadUI;

namespace Everywhere.Core.Tests.OOBE;

public sealed class OobeCoordinatorTests
{
    [Test, NonParallelizable]
    public async Task SettingsEngineMigration_WhenFreshInstall_InitializesVersionZero()
    {
        using var secretStore = new SecretStoreScope();
        var tempDir = Directory.CreateTempSubdirectory("everywhere-oobe-test-");
        try
        {
            var filePath = Path.Combine(tempDir.FullName, "settings.json");
            await using var services = new ServiceCollection().BuildServiceProvider();
            var settings = new Settings(services);
            using var initializer = new SettingsInitializer(settings, filePath, services, NullLoggerFactory.Instance);

            await ((IAsyncInitializer)initializer).InitializeAsync(default);

            Assert.That(settings.CompletedOobeVersion, Is.Zero);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SettingsEngineMigration_WhenLegacySettingsHaveAssistants_SetsLegacyBaseline()
    {
        var tempDir = Directory.CreateTempSubdirectory("everywhere-oobe-test-");
        try
        {
            var filePath = Path.Combine(tempDir.FullName, "settings.json");
            await File.WriteAllTextAsync(
                filePath,
                """
                {
                  "Version": "0.9.0-canary.20261115.28",
                  "Model": {
                    "CustomAssistants": [
                      { "Name": "Existing" }
                    ]
                  }
                }
                """);
            await using var services = new ServiceCollection().BuildServiceProvider();
            var settings = new Settings(services);
            using var initializer = new SettingsInitializer(settings, filePath, services, NullLoggerFactory.Instance);

            await ((IAsyncInitializer)initializer).InitializeAsync(default);

            Assert.That(settings.CompletedOobeVersion, Is.EqualTo(OobeCoordinator.LegacyBaselineVersion));
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SettingsEngineMigration_WhenExplicitlyZeroEvenWithAssistant_PreservesZero()
    {
        var tempDir = Directory.CreateTempSubdirectory("everywhere-oobe-test-");
        try
        {
            var filePath = Path.Combine(tempDir.FullName, "settings.json");
            await File.WriteAllTextAsync(
                filePath,
                """
                {
                  "Version": "0.9.0-canary.20261115.28",
                  "CompletedOobeVersion": 0,
                  "Model": {
                    "CustomAssistants": [
                      { "Name": "Draft" }
                    ]
                  }
                }
                """);
            await using var services = new ServiceCollection().BuildServiceProvider();
            var settings = new Settings(services);
            using var initializer = new SettingsInitializer(settings, filePath, services, NullLoggerFactory.Instance);

            await ((IAsyncInitializer)initializer).InitializeAsync(default);

            Assert.That(settings.CompletedOobeVersion, Is.Zero);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Test]
    public async Task TryShowPendingStartup_WhenSkippedAtWelcomeRequiredVersion_ReturnsFalse()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services) { CompletedOobeVersion = OobeCoordinator.WelcomeRequiredVersion };
        var coordinator = new OobeCoordinator(settings, Substitute.For<IWindowHelper>(), services);

        Assert.That(coordinator.TryShowPendingStartup(), Is.False);
    }

    [AvaloniaTest]
    public async Task CreateFlowSession_WhenDismissedWithActiveDialogHost_ConfirmsBeforeSkippingAndSupportsCancelAndReentry()
    {
        EnsureShadTheme();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services) { CompletedOobeVersion = 0 };
        var coordinator = new OobeCoordinator(settings, Substitute.For<IWindowHelper>(), services);

        using var flow = new StubOobeFlow(shouldConfirmClose: true);
        var session = coordinator.CreateFlowSession(flow);
        var isClosed = false;
        session.Window.Closed += (_, _) => isClosed = true;
        try
        {
            session.Window.Show();
            Dispatcher.UIThread.RunJobs();

            var dialogHost = DialogManager.ResolveHost(session.Window);
            Assert.That(dialogHost, Is.Not.Null);
            Assert.That(TopLevel.GetTopLevel(dialogHost), Is.SameAs(session.Window));

            // Dismissing an uncompleted flow opens the confirmation dialog instead of closing or skipping.
            flow.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(isClosed, Is.False);
                Assert.That(dialogHost?.HasOpenedDialog, Is.True);
                Assert.That(flow.SkipCount, Is.Zero);
            });

            // A second dismiss while the dialog is open is suppressed rather than stacking dialogs or skipping.
            flow.DismissCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(isClosed, Is.False);
                Assert.That(dialogHost?.HasOpenedDialog, Is.True);
                Assert.That(flow.SkipCount, Is.Zero);
            });

            // Cancelling returns to the active flow without closing or recording skip.
            dialogHost?.CloseAll();
            await PumpUntilAsync(() =>
            {
                if (dialogHost?.HasOpenedDialog == true) return true;
                flow.DismissCommand.Execute(null);
                return dialogHost?.HasOpenedDialog == true;
            });
            Assert.Multiple(() =>
            {
                Assert.That(isClosed, Is.False);
                Assert.That(dialogHost?.HasOpenedDialog, Is.True);
                Assert.That(flow.SkipCount, Is.Zero);
                Assert.That(flow.CanContinue, Is.True);
            });

            // Confirming calls Skip once and closes the window.
            dialogHost?.CloseAll(DialogResult.Primary);
            await PumpUntilAsync(() => isClosed);
            var skipCount = flow.SkipCount;
            Assert.Multiple(() =>
            {
                Assert.That(skipCount, Is.EqualTo(1));
                Assert.That(isClosed, Is.True);
            });
        }
        finally
        {
            session.Dispose();
            if (!isClosed) session.Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTest]
    public async Task CreateFlowSession_WhenApplicationShutdownOrAlreadyCompleted_ClosesWithoutPromptOrSkip()
    {
        EnsureShadTheme();
        await using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services) { CompletedOobeVersion = 0 };
        var coordinator = new OobeCoordinator(settings, Substitute.For<IWindowHelper>(), services);

        // ApplicationShutdown must bypass the active DialogHost confirmation and never record skip.
        using (var flow = new StubOobeFlow(shouldConfirmClose: true))
        {
            var session = coordinator.CreateFlowSession(flow);
            var isClosed = false;
            session.Window.Closed += (_, _) => isClosed = true;
            try
            {
                session.Window.Show();
                Dispatcher.UIThread.RunJobs();
                var dialogHost = DialogManager.ResolveHost(session.Window);
                Assert.That(dialogHost, Is.Not.Null);
                Assert.That(TopLevel.GetTopLevel(dialogHost), Is.SameAs(session.Window));

                var shutdownArgs = CreateClosingEventArgs(WindowCloseReason.ApplicationShutdown, isProgrammatic: false);
                InvokeClosing(session.Window, shutdownArgs);
                var skipCount = flow.SkipCount;
                var completedOobeVersion = settings.CompletedOobeVersion;
                Assert.Multiple(() =>
                {
                    Assert.That(shutdownArgs.Cancel, Is.False);
                    Assert.That(dialogHost?.HasOpenedDialog, Is.False);
                    Assert.That(skipCount, Is.Zero);
                    Assert.That(completedOobeVersion, Is.Zero);
                });
            }
            finally
            {
                // Detach the closing handler before teardown so the uncompleted flow closes without opening a dialog.
                session.Dispose();
                if (!isClosed) session.Window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }

        // Flows that do not require confirmation close directly even with an active DialogHost attached.
        using (var flow = new StubOobeFlow(shouldConfirmClose: false))
        {
            var session = coordinator.CreateFlowSession(flow);
            var isClosed = false;
            session.Window.Closed += (_, _) => isClosed = true;
            try
            {
                session.Window.Show();
                Dispatcher.UIThread.RunJobs();
                var dialogHost = DialogManager.ResolveHost(session.Window);
                Assert.That(dialogHost, Is.Not.Null);
                Assert.That(TopLevel.GetTopLevel(dialogHost), Is.SameAs(session.Window));

                flow.DismissCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                var skipCount = flow.SkipCount;
                Assert.Multiple(() =>
                {
                    Assert.That(dialogHost?.HasOpenedDialog, Is.False);
                    Assert.That(skipCount, Is.Zero);
                    Assert.That(isClosed, Is.True);
                });
            }
            finally
            {
                session.Dispose();
                if (!isClosed) session.Window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }
    }

    private static async Task PumpUntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
    }

    private static void EnsureShadTheme()
    {
        if (Application.Current is { } application && !application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }
    }

    private static WindowClosingEventArgs CreateClosingEventArgs(WindowCloseReason reason, bool isProgrammatic)
    {
        var ctor = typeof(WindowClosingEventArgs).GetConstructor(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(WindowCloseReason), typeof(bool)]);
        if (ctor is null)
        {
            throw new MissingMethodException(nameof(WindowClosingEventArgs), ".ctor(WindowCloseReason, bool)");
        }

        return (WindowClosingEventArgs)ctor.Invoke([reason, isProgrammatic]);
    }

    private static void InvokeClosing(Window window, WindowClosingEventArgs args)
    {
        var method = typeof(Window).GetMethod(
            "OnClosing",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null);
        method?.Invoke(window, [args]);
    }

    internal sealed class StubOobeFlow : OobeFlow
    {
        public override bool ShouldConfirmClose { get; }

        public int SkipCount { get; private set; }

        public StubOobeFlow(bool shouldConfirmClose)
        {
            ShouldConfirmClose = shouldConfirmClose;
            InitializeSteps([new StubOobeStep()]);
        }

        protected override void OnSkipped() => SkipCount++;
    }

    private sealed class StubOobeStep() : OobeStep(0, "stub", LocaleKey.Oobe_Intro_Title, null);
}
