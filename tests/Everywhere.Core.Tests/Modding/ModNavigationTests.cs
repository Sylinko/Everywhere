using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Modding.Hosting.Services;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Exercises navigation ownership without statically referencing mod assemblies.
/// </summary>
public sealed class ModNavigationTests
{
    /// <summary>
    /// Removing a selected contribution preserves the remaining navigation objects and selects a surviving page.
    /// </summary>
    [AvaloniaTest]
    public async Task RegisterNavigationItem_RemoveSelectedContribution_PreservesOtherItems()
    {
        await using var services = CreateServices();
        var navigation = services.GetRequiredService<MainViewModel>();
        var first = navigation.RegisterNavigationItem(new TestPage());
        var second = navigation.RegisterNavigationItem(new TestPage());
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var survivor = navigation.Items[0];
        navigation.SelectedItem = navigation.Items[1];

        await second.DisposeAsync();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.That(navigation.Items.Count, Is.EqualTo(1));
        Assert.That(navigation.SelectedItem, Is.SameAs(survivor));
        await first.DisposeAsync();
        Assert.That(navigation.SelectedItem, Is.Null);
    }

    /// <summary>
    /// Uses the production view model with in-memory configuration and no unrelated startup services.
    /// </summary>
    private static HostServiceContainer CreateServices()
    {
        return new HostServiceContainer(
            new ServiceCollection()
                .AddSingleton<Settings>()
                .AddSingleton<IKeyValueStorage, InMemoryKeyValueStorage>()
                .AddSingleton<PersistentState>()
                .AddSingleton<MainViewModel>()
        );
    }

    /// <summary>
    /// Provides a host-owned contribution for navigation-only checks.
    /// </summary>
    private sealed class TestPage : IMainViewNavigationTopLevelItem
    {
        /// <inheritdoc />
        public int Index => 1;

        /// <inheritdoc />
        public TablerIconKind Icon => TablerIconKind.Box;

        /// <inheritdoc />
        public IDynamicLocaleKey TitleKey { get; } = new DirectLocaleKey("Test page");
    }
}
