using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Messages;
using Everywhere.Navigation;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Navigation;

/// <summary>
/// Verifies <see cref="ReactiveViewModelBase"/> navigation sequencing, <see cref="MainViewModel"/> query and history
/// sanitization, and <see cref="UrlProtocolRouter"/> host dispatch.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class NavigationLifecycleTests
{
    [AvaloniaTest]
    public async Task ReactiveViewModelBase_DelaysNavigatedToUntilViewLoadedCompletes_AndCancelsOnRenavigationAndUnload()
    {
        var loadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstNavigationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstNavigationCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondNavigationCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var viewModel = new RecordingReactiveViewModel(
            async ct => await loadGate.Task.WaitAsync(ct),
            async (ctx, ct) =>
            {
                if (ctx.RawRoute == "first")
                {
                    firstNavigationStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstNavigationCancelled.TrySetResult();
                        throw;
                    }
                }
                else if (ctx.RawRoute == "second")
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        secondNavigationCancelled.TrySetResult();
                        throw;
                    }
                }
            });

        var control = new UserControl();
        viewModel.Bind(control);
        var window = new Window { Content = control };

        viewModel.NotifyNavigatedTo(NavigationContext.Create("first", ["a"]));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // While ViewLoaded is still blocked, OnNavigatedToAsync must not run yet.
        Assert.That(viewModel.ReceivedRoutes, Is.Empty);

        loadGate.SetResult();
        await firstNavigationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(viewModel.ReceivedRoutes, Is.EqualTo(new[] { "first" }));

        // Re-navigating supersedes and cancels the in-flight first navigation.
        viewModel.NotifyNavigatedTo(NavigationContext.Create("second", ["b"]));
        await firstNavigationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.That(viewModel.ReceivedRoutes, Is.EqualTo(new[] { "first", "second" }));

        // Closing the window triggers Unloaded and cancels the second in-flight navigation.
        window.Close();
        Dispatcher.UIThread.RunJobs();
        await secondNavigationCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [AvaloniaTest]
    public async Task MainViewModel_NavigateToString_PassesQueryContextAndSanitizesModDeepLinkHistory()
    {
        var storage = Substitute.For<IKeyValueStorage>();
        var services = new ServiceCollection()
            .AddSingleton(storage)
            .AddSingleton(sp => new Settings(sp))
            .AddSingleton<PersistentState>()
            .AddSingleton<IMainViewNavigationItem, StubModNavPage>()
            .AddSingleton<IMainViewNavigationItem, StubHomeNavPage>()
            .BuildServiceProvider();

        await using (services)
        {
            var persistentState = services.GetRequiredService<PersistentState>();
            using var mainViewModel = new MainViewModel(services, persistentState);
            var modPage = (StubModNavPage)services
                .GetServices<IMainViewNavigationItem>()
                .Single(p => p is StubModNavPage);

            // Attach the stub page in a window so ViewLoaded finishes and OnNavigatedToAsync fires.
            var window = new Window { Content = modPage };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            mainViewModel.NavigateTo("HomePage");
            mainViewModel.NavigateTo("ModPage/install/acme.weather?sourceUrl=https%3A%2F%2Fexample.com%2Findex.json&version=1.2.0");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            if (modPage.StubViewModel.LastContext is not { } installContext)
            {
                Assert.Fail("Expected navigation context after navigating to install route.");
                return;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(installContext.Segments, Is.EqualTo(new[] { "install", "acme.weather" }));
                Assert.That(
                    installContext.GetQueryValue("sourceUrl"),
                    Is.EqualTo("https://example.com/index.json"));
                Assert.That(installContext.GetQueryValue("version"), Is.EqualTo("1.2.0"));
            }

            // Stepping Back and then Forward must replay sanitized "ModPage/acme.weather" without query or "install".
            Assert.That(mainViewModel.CanGoBack, Is.True);
            mainViewModel.GoBackCommand.Execute(null);
            Assert.That(mainViewModel.CanGoForward, Is.True);
            mainViewModel.GoForwardCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            if (modPage.StubViewModel.LastContext is not { } sanitizedModContext)
            {
                Assert.Fail("Expected navigation context after forward navigation.");
                return;
            }

            Assert.That(sanitizedModContext.Segments, Is.EqualTo(new[] { "acme.weather" }));
            Assert.That(sanitizedModContext.HasQuery, Is.False);

            // One-shot add-source sanitizes down to bare "ModPage".
            mainViewModel.NavigateTo("ModPage/add-source?url=https%3A%2F%2Fexample.com%2Findex.json");
            mainViewModel.GoBackCommand.Execute(null);
            mainViewModel.GoForwardCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();

            if (modPage.StubViewModel.LastContext is not { } sanitizedAddSourceContext)
            {
                Assert.Fail("Expected navigation context after forward navigation from add-source.");
                return;
            }

            Assert.That(sanitizedAddSourceContext.Segments, Is.Empty);
            Assert.That(sanitizedAddSourceContext.HasQuery, Is.False);

            window.Close();
        }
    }

    [Test]
    public async Task UrlProtocolRouter_DispatchesRegisteredHostsAndRejectsUnknownOrInvalidUris()
    {
        var callbackHandled = 0;
        var callbackHandler = Substitute.For<IUrlProtocolHandler>();
        callbackHandler.Host.Returns("callback");
        callbackHandler
            .HandleAsync(Arg.Any<Uri>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callbackHandled++;
                return Task.FromResult(true);
            });

        var navigationService = Substitute.For<INavigationService>();
        var modsHandler = new Everywhere.Modding.ModUrlProtocolHandler(navigationService);
        var router = new UrlProtocolRouter([callbackHandler, modsHandler]);

        var callbackOk = await router.DispatchAsync("sylinko-everywhere://callback?code=abc");
        var modsOk = await router.DispatchAsync("sylinko-everywhere://mods/open/acme.demo");
        var unknownHost = await router.DispatchAsync("sylinko-everywhere://unknown/action");
        var wrongScheme = await router.DispatchAsync("https://mods/open/acme.demo");
        var badModPayload = await router.DispatchAsync("sylinko-everywhere://mods/open/invalid%20mod!");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(callbackOk, Is.True);
            Assert.That(callbackHandled, Is.EqualTo(1));
            Assert.That(modsOk, Is.True);
            Assert.That(unknownHost, Is.False);
            Assert.That(wrongScheme, Is.False);
            Assert.That(badModPayload, Is.False);
        }

        navigationService.Received(1).Navigate("ModPage/open/acme.demo", ensureMainWindow: true, preferGoBack: false);
    }

    internal sealed class RecordingReactiveViewModel(
        Func<CancellationToken, Task> onLoad,
        Func<NavigationContext, CancellationToken, Task> onNavigated) : ReactiveViewModelBase
    {
        public List<string> ReceivedRoutes { get; } = [];

        protected internal override Task ViewLoaded(CancellationToken cancellationToken) => onLoad(cancellationToken);

        protected internal override Task OnNavigatedToAsync(NavigationContext context, CancellationToken cancellationToken)
        {
            ReceivedRoutes.Add(context.RawRoute);
            return onNavigated(context, cancellationToken);
        }
    }

    internal sealed class StubViewModel : ReactiveViewModelBase
    {
        public NavigationContext? LastContext { get; private set; }

        protected internal override Task OnNavigatedToAsync(NavigationContext context, CancellationToken cancellationToken)
        {
            LastContext = context;
            return Task.CompletedTask;
        }
    }

    internal sealed class StubModNavPage : UserControl, IMainViewNavigationTopLevelItem, IReactiveView
    {
        public StubViewModel StubViewModel { get; } = new();

        public StubModNavPage()
        {
            StubViewModel.Bind(this);
        }

        public ReactiveViewModelBase ViewModel => StubViewModel;

        public string RouteKey => MainViewNavigateMessage.ModPageRoute;

        public int Index => 2;

        public TablerIconKind Icon => TablerIconKind.Puzzle;

        public IDynamicLocaleKey TitleKey => new DirectLocaleKey("Mods");
    }

    private sealed class StubHomeNavPage : UserControl, IMainViewNavigationTopLevelItem
    {
        public string RouteKey => "HomePage";

        public int Index => 0;

        public TablerIconKind Icon => TablerIconKind.Home;

        public IDynamicLocaleKey TitleKey => new DirectLocaleKey("Home");
    }
}
