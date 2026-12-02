using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Testing;
using Everywhere.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Mods.Sample.Tests;

/// <summary>
/// Exercises <c>everywhere.sample.navigation</c> inside <see cref="ModTestHost"/>,
/// verifying navigation registration, compiled XAML page rendering, live localization switching,
/// and clean contribution detachment on unload.
/// </summary>
[NonParallelizable]
public sealed class SampleModTests
{
    /// <summary>
    /// Verifies that the sample navigation mod activates, renders its XAML view across locale changes,
    /// and cleanly detaches its navigation item and locale provider when disabled.
    /// </summary>
    [EverywhereModTest]
    public async Task SampleMod_RegistersNavigationPageRendersXamlAndDetachesCleanly()
    {
        var context = ModTestHost.Current;
        Assert.That(context.Mods.TryGetInfo("everywhere.sample.navigation", out var sampleInfo), Is.True);
        Assert.That(sampleInfo?.State, Is.EqualTo(ModState.Active));

        var mainViewModel = context.Services.GetRequiredService<MainViewModel>();
        await context.DrainUIAsync();

        var originalLocale = LocaleManager.CurrentLocale;
        try
        {
            await ExerciseSamplePageAsync(mainViewModel, context);
        }
        finally
        {
            LocaleManager.CurrentLocale = originalLocale;
        }

        // Disable outside active XAML visuals. Avalonia's internal type/property caches may legitimately retain
        // custom Control subclasses after detachment, resulting in Applied or RestartRequired (CollectionUnconfirmed).
        var unloadResult = await context.ModManager.SetEnabledAsync("everywhere.sample.navigation", isEnabled: false);
        await context.DrainUIAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                unloadResult.Status,
                Is.AnyOf(ModOperationStatus.Applied, ModOperationStatus.RestartRequired),
                Describe(unloadResult));
            Assert.That(
                context.ModManager.RestartDiagnostics.All(static d => d.Code == "CollectionUnconfirmed"),
                Is.True,
                Describe(unloadResult));
            Assert.That(HasSampleNavigationItem(mainViewModel), Is.False);
            Assert.That(LocaleManager.TryGetString("SampleMod_Title", out _), Is.False);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseSamplePageAsync(MainViewModel mainViewModel, IModTestContext context)
    {
        var navItem = mainViewModel.Items.SingleOrDefault(static item =>
            item.Route?.GetType().FullName == "Everywhere.Mods.Sample.SamplePage");
        Assert.That(navItem, Is.Not.Null, "Expected sample mod navigation item in MainViewModel.Items.");

        var page = navItem!.Route as Control
            ?? throw new AssertionException("Expected SamplePage route to be an Avalonia Control.");
        var window = new Window { Width = 900, Height = 600, Content = page };
        window.Show();
        try
        {
            LocaleManager.CurrentLocale = LocaleName.En;
            await context.DrainUIAsync();
            window.UpdateLayout();
            Assert.That(navItem.Content, Is.EqualTo("Mod sample"));
            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(static tb => tb.Text == "Mod sample"), Is.True);

            LocaleManager.CurrentLocale = LocaleName.ZhHans;
            await context.DrainUIAsync();
            Assert.That(navItem.Content, Is.EqualTo("模组示例"));
            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(static tb => tb.Text == "模组示例"), Is.True);

            var button = page.GetVisualDescendants().OfType<Button>().Single();
            var resultBlock = page.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(static tb => tb.Name == "ResultText");
            Assert.That(resultBlock, Is.Not.Null);
            Assert.That(resultBlock!.IsVisible, Is.False);

            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await context.DrainUIAsync();
            Assert.That(resultBlock.IsVisible, Is.True);
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    private static bool HasSampleNavigationItem(MainViewModel mainViewModel) =>
        mainViewModel.Items.Any(static item => item.Route?.GetType().FullName == "Everywhere.Mods.Sample.SamplePage");

    private static string Describe(ModOperationResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));
}
