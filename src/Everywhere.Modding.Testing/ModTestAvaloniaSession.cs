using System.Collections.Concurrent;
using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Everywhere.Views;
using ShadUI;

namespace Everywhere.Modding.Testing;

/// <summary>
/// Manages the shared <see cref="HeadlessUnitTestSession"/> used by <see cref="ModTestHost"/>
/// so in-process mod tests share one Avalonia Headless UI thread per test assembly.
/// </summary>
public static class ModTestAvaloniaSession
{
    private static readonly ConcurrentDictionary<Assembly, HeadlessUnitTestSession> Sessions = new();
    private static readonly Lock SessionGate = new();

    /// <summary>
    /// Gets or starts the <see cref="HeadlessUnitTestSession"/> associated with <paramref name="testAssembly"/>.
    /// </summary>
    public static HeadlessUnitTestSession GetOrStart(Assembly testAssembly)
    {
        ArgumentNullException.ThrowIfNull(testAssembly);

        if (Sessions.TryGetValue(testAssembly, out var existing))
        {
            return existing;
        }

        lock (SessionGate)
        {
            if (Sessions.TryGetValue(testAssembly, out existing))
            {
                return existing;
            }

            // Respect an existing [AvaloniaTestApplication] on the test assembly (e.g. Everywhere.Core.Tests)
            // so [AvaloniaTest] and [EverywhereModTest] share the exact same HeadlessUnitTestSession.
            var session = testAssembly.GetCustomAttribute<AvaloniaTestApplicationAttribute>() is not null
                ? HeadlessUnitTestSession.GetOrStartForAssembly(testAssembly)
                : HeadlessUnitTestSession.StartNew(typeof(ModTestAvaloniaAppBuilder), AvaloniaTestIsolationLevel.PerAssembly);
            Sessions[testAssembly] = session;
            return session;
        }
    }

    /// <summary>
    /// Default headless Avalonia application builder used when a mod test assembly does not declare
    /// its own <see cref="AvaloniaTestApplicationAttribute"/>.
    /// </summary>
    public static class ModTestAvaloniaAppBuilder
    {
        /// <summary>
        /// Builds a headless Skia-backed <see cref="AppBuilder"/> configured with <see cref="AppearanceManager"/>
        /// and <see cref="ShadTheme"/>.
        /// </summary>
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<Application>()
                .AfterSetup(static builder =>
                {
                    if (builder.Instance is null)
                    {
                        return;
                    }

                    ResetAppearanceManager();
                    var baseUri = new Uri("avares://Everywhere.Core/App.axaml");
                    builder.Instance.Resources.MergedDictionaries.Add(new AppearanceManager());
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Assets/Resources.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Assets/DataTemplates.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Controls/IconPresenter.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/ApiKeyComboBox.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/AssistantAuthenticationEditor.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/AuthenticationAccountComboBox.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/ManageAuthenticationAccountsForm.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/SettingsGroupPanel.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/SettingsItemControl.axaml") });
                    builder.Instance.Resources.MergedDictionaries.Add(
                        new ResourceInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Views/Configuration/SettingsItemsControl.axaml") });
                    builder.Instance.Styles.Add(new ShadTheme());
                    builder.Instance.Styles.Add(
                        new StyleInclude(baseUri) { Source = new Uri("avares://Everywhere.Core/Assets/Styles.axaml") });
                })
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia();

        private static void ResetAppearanceManager()
        {
            var field = typeof(AppearanceManager).GetField("_shared", BindingFlags.Static | BindingFlags.NonPublic);
            field?.SetValue(null, null);

            var accentField = typeof(ShadUI.Themes.SystemAccentColors).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
            accentField?.SetValue(null, null);
        }
    }
}
