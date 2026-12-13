using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Interop;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ShadUI;

namespace Everywhere.Core.Tests.Common.SoftwareUpdate;

[TestFixture]
[NonParallelizable]
public sealed class UpdatePresentationTests
{
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void ChangeLog_WhenInstallationCapabilityDiffers_PreservesInstallerAndRetryActions(bool canInstallInApp)
    {
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.CanInstallInApp.Returns(canInstallInApp);
        using var viewModel = new ChangeLogViewModel(
            updater, Substitute.For<IUpdateReleaseSource>(), NullLogger<ChangeLogViewModel>.Instance);

        SetResolvedAction(viewModel, UpdatePageAction.DownloadAndInstall, CreateTarget("99.0.0"));
        Assert.That(viewModel.IsUpdateButtonVisible, Is.EqualTo(canInstallInApp));

        SetResolvedAction(viewModel, UpdatePageAction.Retry, null);
        Assert.That(viewModel.IsUpdateButtonVisible, Is.True);
    }

    [AvaloniaTest]
    [TestCase(UpdatePageAction.DownloadAndInstall)]
    [TestCase(UpdatePageAction.Install)]
    [TestCase(UpdatePageAction.InstallFallback)]
    public void ChangeLogButton_WhenLanguageTargetOrActionChanges_UpdatesLiveContent(UpdatePageAction action)
    {
        var oldLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.En;
        try
        {
            var updater = Substitute.For<ISoftwareUpdater>();
            updater.CanInstallInApp.Returns(true);
            using var viewModel = new ChangeLogViewModel(
                updater, Substitute.For<IUpdateReleaseSource>(), NullLogger<ChangeLogViewModel>.Instance);
            var button = new Button();
            using var binding = button.Bind(ContentControl.ContentProperty, new Binding("UpdateButtonToolTipKey^") { Source = viewModel });
            var target = CreateTarget("99.0.0");
            if (action == UpdatePageAction.Install) updater.ReadyUpdate.Returns(target);
            SetResolvedAction(viewModel, action, target);
            Assert.That(viewModel.UpdateAction, Is.EqualTo(action));
            var englishContent = button.Content;
            Assert.That(englishContent, Does.Contain("99.0.0"));

            LocaleManager.CurrentLocale = LocaleName.ZhHans;
            Assert.That(button.Content, Is.Not.EqualTo(englishContent));
            Assert.That(button.Content, Does.Contain("99.0.0"));

            target = CreateTarget("99.0.1");
            if (action == UpdatePageAction.Install) updater.ReadyUpdate.Returns(target);
            SetResolvedAction(viewModel, action, target);
            Assert.That(viewModel.UpdateAction, Is.EqualTo(action));
            Assert.That(button.Content, Does.Contain("99.0.1"));
            Assert.That(button.Content, Does.Not.Contain("99.0.0"));

            SetResolvedAction(viewModel, UpdatePageAction.Retry, null);
            Assert.That(button.Content, Is.Null);
            SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0.2d);
            Assert.That(button.Content, Is.Null);
            LocaleManager.CurrentLocale = LocaleName.En;
            Assert.That(button.Content, Is.Null);
        }
        finally
        {
            LocaleManager.CurrentLocale = oldLocale;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangeLogButton_WhenDownloadingOrHandingOff_PreservesProgressAndCancellation(bool isDark)
    {
        var application = Application.Current ?? throw new InvalidOperationException("No Avalonia application.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        var oldLocale = LocaleManager.CurrentLocale;
        LocaleManager.CurrentLocale = LocaleName.ZhHans;
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.CanInstallInApp.Returns(true);
        updater.UpdateChannel.Returns(UpdateChannel.Canary);
        var source = Substitute.For<IUpdateReleaseSource>();
        var target = CreateTarget("99.0.0-canary.1");
        source.GetHistoryAsync(UpdateChannel.Canary, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new SoftwareUpdateRelease(target.Tag, target.PublishedAt,
                new Uri("https://example.invalid/release"), "## 更新内容\n\n更清晰的更新进度与操作反馈。")
        });
        source.GetReleaseAsync(UpdateChannel.Canary, target.Tag, Arg.Any<CancellationToken>()).Returns(target);
        using var viewModel = new ChangeLogViewModel(updater, source, NullLogger<ChangeLogViewModel>.Instance);
        using var services = new ServiceCollection().AddSingleton(viewModel).BuildServiceProvider();
        var view = new ChangeLogView(services);
        var window = new Window
        {
            Width = 800,
            Height = 460,
            RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light,
            Content = view
        };
        window.Styles.Add(new StyleInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://LiveMarkdown.Avalonia/Styles.axaml")
        });
        window.Resources["FontSizeM"] = 14d;
        window.Resources["FontSizeL"] = 16d;
        window.Resources["FontSizeS"] = 12.8d;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var button = view.FindControl<Button>("UpdateButton") ?? throw new AssertionException("Missing update button.");
            var label = view.FindControl<TextBlock>("UpdateStatusText") ?? throw new AssertionException("Missing update status.");
            var fill = view.FindControl<Border>("UpdateProgressFill") ?? throw new AssertionException("Missing update progress.");
            var cancel = button.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Classes.Contains("CancelContent"));
            var status = button.GetVisualDescendants().OfType<StackPanel>().Single(panel => panel.Classes.Contains("StatusContent"));
            var idleIcon = status.Children.OfType<Tabler.Avalonia.TablerIcon>().Single();
            var loading = status.Children.OfType<Loading>().Single();
            var position = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
                ?? throw new AssertionException("Button is not attached.");
            Assert.That(button.IsVisible, Is.True);
            Assert.That(label.Text, Is.EqualTo("下载并安装"));
            Assert.That(loading.IsVisible, Is.False);
            Assert.That(idleIcon.Kind, Is.EqualTo(Tabler.Avalonia.TablerIconKind.Download));
            await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-ready.png");

            foreach (var stage in new[] { SoftwareUpdateOperationStage.Checking, SoftwareUpdateOperationStage.Validating })
            {
                SetOperation(updater, stage, 0d);
                Assert.That(button.IsVisible, Is.True);
                Assert.That(button.IsEnabled, Is.True);
                Assert.That(loading.IsVisible, Is.True);
                Assert.That(fill.IsVisible, Is.False);
                Assert.That(label.Text, Is.Not.Empty.And.Not.Contains("%"));
            }
            await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-validating.png");

            SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0d);
            Assert.That(label.Text, Is.EqualTo("下载中…"));
            Assert.That(fill.IsVisible, Is.False);
            SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0.42d);
            Assert.That(label.Text, Is.EqualTo("下载中 42%"));
            Assert.That(fill.IsVisible, Is.True);
            Assert.That(((ScaleTransform?)fill.RenderTransform)?.ScaleX, Is.EqualTo(0.42d));
            Assert.That(loading.IsVisible, Is.True);
            Assert.That(idleIcon.IsVisible, Is.False);
            Assert.That(status.IsVisible, Is.True);
            await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-downloading.png");

            LocaleManager.CurrentLocale = LocaleName.En;
            Assert.That(label.Text, Is.EqualTo("Downloading 42%"));
            LocaleManager.CurrentLocale = LocaleName.ZhHans;
            window.MouseMove(position);
            Dispatcher.UIThread.RunJobs();
            Assert.That(cancel.IsVisible, Is.True);
            Assert.That(ToolTip.GetTip(button), Is.Null);
            Assert.That(status.IsVisible, Is.False);
            Assert.That(fill.IsVisible, Is.True);
            await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-cancel.png");
            window.MouseDown(position, MouseButton.Left);
            window.MouseUp(position, MouseButton.Left);
            updater.Received(1).CancelCurrentOperation();
            window.MouseMove(new Point(780, 10));
            view.GetVisualDescendants().OfType<HyperlinkButton>().First().Focus(NavigationMethod.Tab);
            button.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.That(cancel.IsVisible, Is.True);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
            updater.Received(2).CancelCurrentOperation();

            foreach (var stage in new[] { SoftwareUpdateOperationStage.Cancelling, SoftwareUpdateOperationStage.Installing })
            {
                SetOperation(updater, stage, 1d);
                Assert.That(button.IsVisible, Is.True);
                Assert.That(button.IsEnabled, Is.False);
                Assert.That(cancel.IsVisible, Is.False);
                Assert.That(status.IsVisible, Is.True);
                Assert.That(fill.IsVisible, Is.False);
                Assert.That(button.Bounds.Height, Is.EqualTo(44d));
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-{stage}.png");
            }
            Assert.That(label.Text, Is.EqualTo("正在启动安装程序…"));
            updater.Received(2).CancelCurrentOperation();
            await updater.DidNotReceive().PerformUpdateAsync(Arg.Any<SoftwareUpdateMetadata>(), Arg.Any<CancellationToken>());

            // A declined native handoff keeps the validated package ready for another installation attempt.
            updater.ReadyUpdate.Returns(target);
            SetOperation(updater, SoftwareUpdateOperationStage.Canceled, 1d);
            Assert.That(button.IsEnabled, Is.True);
            Assert.That(label.Text, Is.EqualTo("安装更新"));
            Assert.That(loading.IsVisible, Is.False);
            Assert.That(idleIcon.Kind, Is.EqualTo(Tabler.Avalonia.TablerIconKind.Package));
            await viewModel.PerformUpdateCommand.ExecuteAsync(null);
            await updater.Received(1).PerformUpdateAsync(target, Arg.Any<CancellationToken>());

            updater.CurrentOperation.Returns(new SoftwareUpdateOperation(SoftwareUpdateOperationStage.Failed, target));
            updater.PropertyChanged += Raise.Event<PropertyChangedEventHandler>(
                updater, new PropertyChangedEventArgs(nameof(ISoftwareUpdater.CurrentOperation)));
            Dispatcher.UIThread.RunJobs();
            Assert.That(label.Text, Is.EqualTo("重试安装"));
            await SaveChangeLogRenderAsync(window, $"changelog-{isDark}-retry.png");
            SetOperation(updater, SoftwareUpdateOperationStage.Completed, 1d);
            Assert.That(label.Text, Is.EqualTo("安装更新"));
        }
        finally
        {
            window.Close();
            LocaleManager.CurrentLocale = oldLocale;
        }
    }

    [AvaloniaTest]
    public void ChangeLogButton_WhenProgressIsUnknownOrDownloadFails_UsesHonestStatusAndRetry()
    {
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.CanInstallInApp.Returns(true);
        var target = CreateTarget("99.0.0");
        using var viewModel = new ChangeLogViewModel(
            updater, Substitute.For<IUpdateReleaseSource>(), NullLogger<ChangeLogViewModel>.Instance);
        SetResolvedAction(viewModel, UpdatePageAction.DownloadAndInstall, target);
        foreach (var progress in new[] { 0d, double.NaN, double.PositiveInfinity })
        {
            SetOperation(updater, SoftwareUpdateOperationStage.Downloading, progress);
            Assert.That(viewModel.HasUpdateProgress, Is.False);
            Assert.That(viewModel.UpdateButtonContentKey.ToString(), Is.EqualTo(LocaleKey.ChangeLogView_Downloading_Text.I18N()));
        }

        updater.CurrentOperation.Returns(new SoftwareUpdateOperation(SoftwareUpdateOperationStage.Failed, target));
        Assert.That(viewModel.UpdateButtonContentKey.ToString(), Is.EqualTo(LocaleKey.ChangeLogView_RetryDownloadButton_Content.I18N()));
        updater.ReadyUpdate.Returns(target);
        Assert.That(viewModel.UpdateButtonContentKey.ToString(), Is.EqualTo(LocaleKey.ChangeLogView_RetryInstallButton_Content.I18N()));
        SetOperation(updater, SoftwareUpdateOperationStage.Completed, 1d);
        Assert.That(viewModel.UpdateButtonContentKey.ToString(), Is.EqualTo(LocaleKey.ChangeLogView_InstallUpdateButton_Content.I18N()));
        Assert.That(viewModel.IsUpdateInProgress, Is.False);
    }

    private static async Task SaveChangeLogRenderAsync(Window window, string name)
    {
        if (Environment.GetEnvironmentVariable("EVERYWHERE_RENDER_OUTPUT") is not { Length: > 0 } directory)
        {
            return;
        }

        // Let theme brush transitions settle before capturing the actual rendered state.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        await Task.Delay(350);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Directory.CreateDirectory(directory);
        using var bitmap = window.CaptureRenderedFrame() ?? throw new AssertionException("The window did not produce a rendered frame.");
        bitmap.Save(Path.Combine(directory, name), new PngBitmapEncoderOptions());
    }

    [AvaloniaTest]
    public void ChatButton_WhenFailureStateChanges_UpdatesContentTemplateErrorDot()
    {
        var application = Application.Current ?? throw new InvalidOperationException("No Avalonia application.");
        var resources = (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://ShadUI/Controls/Resources.axaml"));
        application.Resources.MergedDictionaries.Add(resources);
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.IsUpdateActionVisible.Returns(true);
        var button = new SoftwareUpdateButton { SoftwareUpdater = updater, Width = 32, Height = 32 };
        var window = new Window { Content = button };
        try
        {
            var themeResources = (ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://Everywhere.Core/Views/Chat/SoftwareUpdateButton.axaml"));
            button.Theme = themeResources[typeof(SoftwareUpdateButton)] as ControlTheme ??
                throw new InvalidOperationException("No software update button theme.");
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var errorDot = button.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ErrorDot");
            Assert.That(errorDot.IsVisible, Is.False);

            SetOperation(updater, SoftwareUpdateOperationStage.Failed, 0d);
            Assert.That(errorDot.IsVisible, Is.True);

            foreach (var stage in new[] { SoftwareUpdateOperationStage.Checking, SoftwareUpdateOperationStage.Downloading,
                         SoftwareUpdateOperationStage.Canceled, SoftwareUpdateOperationStage.Completed })
            {
                SetOperation(updater, stage, 0d);
                Assert.That(errorDot.IsVisible, Is.False);
            }
        }
        finally
        {
            window.Close();
            application.Resources.MergedDictionaries.Remove(resources);
        }
    }

    [AvaloniaTest]
    public async Task ChatButton_WhenManualUpdateFails_ShowsOneErrorToast()
    {
        if (Application.Current is { } application)
        {
            application.Resources.MergedDictionaries.Add((ResourceDictionary)AvaloniaXamlLoader.Load(
                new Uri("avares://ShadUI/Controls/Resources.axaml")));
        }
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.CanInstallInApp.Returns(true);
        updater.IsUpdateActionVisible.Returns(true);
        updater.PerformUpdateAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(new IOException("Download failed")));
        var button = new SoftwareUpdateButton { SoftwareUpdater = updater };
        var window = new Window { Content = new Grid { Children = { button, new ToastHost() } } };
        window.Show();
        try
        {
            typeof(SoftwareUpdateButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(button, null);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.That(window.GetVisualDescendants().OfType<Toast>().Count(), Is.EqualTo(1));
            Assert.That(updater.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ISoftwareUpdater.PerformUpdateAsync)), Is.EqualTo(1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task Operation_WhenStagesChange_ProjectsProgressAndCancellationWithoutToasts()
    {
        var updater = Substitute.For<ISoftwareUpdater>();
        using var viewModel = new ChangeLogViewModel(
            updater, Substitute.For<IUpdateReleaseSource>(), NullLogger<ChangeLogViewModel>.Instance);

        SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0.42d);
        Assert.That(viewModel.IsUpdateInProgress, Is.True);
        Assert.That(viewModel.HasUpdateProgress, Is.True);
        Assert.That(viewModel.UpdateProgress, Is.EqualTo(0.42d));
        Assert.That(viewModel.UpdateAction, Is.EqualTo(UpdatePageAction.Cancel));
        await viewModel.PerformUpdateCommand.ExecuteAsync(null);
        updater.Received(1).CancelCurrentOperation();

        foreach (var stage in new[] { SoftwareUpdateOperationStage.Validating, SoftwareUpdateOperationStage.Cancelling, SoftwareUpdateOperationStage.Installing })
        {
            SetOperation(updater, stage, double.NaN);
            Assert.That(viewModel.IsUpdateInProgress, Is.True);
            Assert.That(viewModel.HasUpdateProgress, Is.False);
            Assert.That(viewModel.UpdateProgress, Is.Zero);
            Assert.That(viewModel.UpdateButtonContentKey, Is.Not.SameAs(DirectLocaleKey.Empty));
            Assert.That(viewModel.IsUpdateButtonVisible, Is.True);
            Assert.That(viewModel.IsUpdateButtonEnabled, Is.EqualTo(stage == SoftwareUpdateOperationStage.Validating));
        }

        SetOperation(updater, SoftwareUpdateOperationStage.Canceled, 0d);
        Assert.That(viewModel.IsUpdateInProgress, Is.False);
        Assert.That(viewModel.UpdateButtonContentKey, Is.SameAs(DirectLocaleKey.Empty));
    }

    [AvaloniaTest]
    public void ChatButton_WhenReattached_ReadsCurrentProgressWithoutCancellingWork()
    {
        var updater = Substitute.For<ISoftwareUpdater>();
        updater.IsUpdateActionVisible.Returns(true);
        SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0.2d);
        var button = new SoftwareUpdateButton { SoftwareUpdater = updater };
        var themeResources = (ResourceDictionary)AvaloniaXamlLoader.Load(
            new Uri("avares://Everywhere.Core/Views/Chat/SoftwareUpdateButton.axaml"));
        button.Theme = themeResources[typeof(SoftwareUpdateButton)] as ControlTheme ??
            throw new InvalidOperationException("No software update button theme.");
        var window = new Window { Content = button };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var ring = button.GetVisualDescendants().OfType<ProgressRing>().Single();
            Assert.That(ring.Value, Is.EqualTo(0.2d));
            window.Content = null;
            SetOperation(updater, SoftwareUpdateOperationStage.Downloading, 0.7d);
            window.Content = button;
            Dispatcher.UIThread.RunJobs();
            ring = button.GetVisualDescendants().OfType<ProgressRing>().Single();
            Assert.That(ring.Value, Is.EqualTo(0.7d));
            Assert.That(ring.IsVisible, Is.True);
            updater.DidNotReceive().CancelCurrentOperation();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("scoop update everywhere", "powershell")]
    [TestCase("ew update", "sh")]
    public async Task TerminalUpdateGuidance_WhenExternalGuidanceProvided_StreamsExpectedCodeBlock(
        string expectedCommand,
        string expectedLanguage)
    {
        var application = Application.Current ?? throw new InvalidOperationException("No Avalonia application.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        var guidance = new ExternalUpdateGuidance(expectedCommand, expectedLanguage);
        await using var services = new ServiceCollection().BuildServiceProvider();
        using var updater = new SoftwareUpdater(
            new Settings(services),
            Substitute.For<IUpdateReleaseSource>(),
            null,
            Substitute.For<IFileDownloadService>(),
            Substitute.For<INativeHelper>(),
            NullLogger<SoftwareUpdater>.Instance,
            guidance);

        Assert.That(updater.ExternalUpdateGuidance, Is.EqualTo(guidance));

        var view = new TerminalUpdateGuidance(guidance);
        var window = new Window { Content = view };
        window.Styles.Add(new StyleInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://LiveMarkdown.Avalonia/Styles.axaml")
        });

        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            for (var attempt = 0; attempt < 40 && view.IsStreaming; attempt++)
            {
                await Task.Delay(50);
                Dispatcher.UIThread.RunJobs();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(view.IsStreaming, Is.False);
                Assert.That(view.MarkdownBuilder.ToString(), Does.Contain($"```{expectedLanguage}\n{expectedCommand}\n```"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void SetOperation(ISoftwareUpdater updater, SoftwareUpdateOperationStage stage, double progress)
    {
        updater.CurrentOperation.Returns(new SoftwareUpdateOperation(
            stage, null, progress));
        updater.PropertyChanged += Raise.Event<PropertyChangedEventHandler>(
            updater, new PropertyChangedEventArgs(nameof(ISoftwareUpdater.CurrentOperation)));
        Dispatcher.UIThread.RunJobs();
    }

    private static SoftwareUpdateMetadata CreateTarget(string versionString)
    {
        if (!SemanticVersion.TryParse(versionString, out var version)) throw new InvalidOperationException("Invalid test version.");
        return new SoftwareUpdateMetadata(version.Channel, $"v{versionString}", version, DateTimeOffset.UtcNow.AddDays(-1),
            new SoftwareUpdateMetadata.UpdateAsset($"update-{versionString}.exe", string.Empty, 3,
                "https://example.invalid/proxy", "https://example.invalid/direct"));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetResolvedAction")]
    private static extern void SetResolvedAction(ChangeLogViewModel viewModel, UpdatePageAction action, SoftwareUpdateMetadata? target);
}