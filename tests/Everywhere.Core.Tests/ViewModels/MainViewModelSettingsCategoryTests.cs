using Avalonia.Headless.NUnit;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.ViewModels;
using Everywhere.Views;
using Everywhere.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.ViewModels;

[TestFixture]
[NonParallelizable]
public sealed class MainViewModelSettingsCategoryTests
{
    [AvaloniaTest]
    public async Task RegisterSettingsCategory_AddsOrderedEntryAndUnloadsWithRouteFallback()
    {
        var (provider, mainViewModel, settingsPage) = CreateMainViewModel();
        await using (provider)
        {
            var initialCount = settingsPage.Items.Count;
            var category = new TestSettingsCategory(
                index: 15,
                routeKey: "SpeechRecognition",
                titleKey: new DirectLocaleKey("Speech Recognition"));

            var registration = mainViewModel.RegisterSettingsCategory(category);
            var settingsNavItem = mainViewModel.Items.Single(item => ReferenceEquals(item.Route, settingsPage));
            var registeredItem = settingsPage.Items.Single(item => ReferenceEquals(item.Category, category));
            var registeredNavChild = settingsNavItem.Children.Single(child => Equals(child.Tag, category.RouteKey));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(settingsPage.Items, Has.Count.EqualTo(initialCount + 1));
                Assert.That(settingsPage.Items.Select(item => item.Category.Index), Is.Ordered);
                Assert.That(settingsNavItem.Children.Select(child => ((IMainViewNavigationItem)child.Route!).Index), Is.Ordered);
            }

            mainViewModel.NavigateTo(registeredItem.Page);
            Assert.That(mainViewModel.SelectedItem, Is.SameAs(registeredNavChild));

            await registration.DisposeAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(settingsPage.Items, Has.Count.EqualTo(initialCount));
                Assert.That(settingsPage.Items.Any(item => ReferenceEquals(item.Category, category)), Is.False);
                Assert.That(settingsNavItem.Children.Any(child => Equals(child.Tag, category.RouteKey)), Is.False);
                Assert.That(mainViewModel.SelectedItem, Is.SameAs(settingsNavItem));
                Assert.That(registeredItem.Page.SettingItems, Is.Null);
                Assert.That(registeredNavChild.Route, Is.Null);
            }

            // Navigating back after removal must not resurrect the removed mod route.
            Assert.That(mainViewModel.CanGoBack, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task RegisterSettingsCategory_DuplicateRouteKey_ThrowsInvalidOperationException()
    {
        var (provider, mainViewModel, _) = CreateMainViewModel();
        await using (provider)
        {
            var first = new TestSettingsCategory(10, "SpeechRecognition", new DirectLocaleKey("Speech 1"));
            var duplicate = new TestSettingsCategory(20, "speechrecognition", new DirectLocaleKey("Speech 2"));

            await using var registration = mainViewModel.RegisterSettingsCategory(first);
            Assert.Throws<InvalidOperationException>(() => mainViewModel.RegisterSettingsCategory(duplicate));
        }
    }

    private static (ServiceProvider Provider, MainViewModel MainViewModel, SettingsPage SettingsPage) CreateMainViewModel()
    {
        var storage = Substitute.For<IKeyValueStorage>();
        var services = new ServiceCollection()
            .AddSingleton(storage)
            .AddSingleton(sp => new Settings(sp))
            .AddSingleton<PersistentState>()
            .AddTransient<IMainViewNavigationItem, SettingsPage>()
            .BuildServiceProvider();

        var persistentState = services.GetRequiredService<PersistentState>();
        var mainViewModel = new MainViewModel(services, persistentState);
        var settingsPage = mainViewModel.Items
            .Select(item => item.Route)
            .OfType<SettingsPage>()
            .Single();
        return (services, mainViewModel, settingsPage);
    }

    private sealed class TestSettingsCategory(
        int index,
        string routeKey,
        IDynamicLocaleKey titleKey
    ) : ISettingsCategory
    {
        public int Index { get; } = index;

        public string RouteKey { get; } = routeKey;

        public TablerIconKind Icon => TablerIconKind.Microphone;

        public IDynamicLocaleKey TitleKey { get; } = titleKey;

        public IDynamicLocaleKey? DescriptionKey => null;

        public SettingsItems SettingsItems { get; } = [];
    }
}
