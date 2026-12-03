using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Testing;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using ShadUI.Themes;
using TextMateSharp.Grammars;

namespace Everywhere.Mods.Themes.Tests;

/// <summary>
/// Exercises the staged <c>everywhere.themes</c> built-in mod inside <see cref="ModTestHost"/>
/// alongside Avalonia's resource system, settings UI, JSON themes, dependent mod registration,
/// and collectible unload cleanup.
/// </summary>
[NonParallelizable]
public sealed class ThemesModTests
{
    /// <summary>
    /// Switching between two themes of the same variant (e.g. Dark to Dark), toggling variants,
    /// overriding the primary accent color, and unloading must update and restore resources cleanly.
    /// </summary>
    [EverywhereModTest]
    public async Task PackagedThemes_SwitchSameVariantOverrideAccentAndUnload_AppliesAndRevertsResources()
    {
        var context = ModTestHost.Current;
        Assert.That(context.Mods.TryGetInfo("everywhere.themes", out var themesInfo), Is.True);
        Assert.That(themesInfo?.State, Is.EqualTo(ModState.Active));

        var registry = context.Services.GetRequiredService<IModSettingsRegistry>();
        Assert.That(registry.HasSettings("everywhere.themes"), Is.True);

        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        AppearanceManager.Shared.UpdateAccentColor(Color.Parse("#0078D7"));
        await context.DrainUIAsync();

        // Default Dark preserves ShadUI defaults while AppearanceManager supplies PrimaryColor20.
        Assert.That(TryGetResource<Color>("PrimaryColor20", ThemeVariant.Dark, out var defaultPrimary20), Is.True);
        Assert.That(defaultPrimary20.A, Is.EqualTo(51));

        await ExerciseMainThemesFlowAsync(registry);

        // Full hot unload removes the overlay dictionary and collects the mod ALC cleanly.
        var unloadResult = await context.ModManager.SetEnabledAsync("everywhere.themes", isEnabled: false);
        await context.DrainUIAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unloadResult.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(unloadResult));
            Assert.That(context.ModManager.IsRestartRequired, Is.False);
            Assert.That(context.ModManager.RestartDiagnostics, Is.Empty);
            Assert.That(registry.HasSettings("everywhere.themes"), Is.False);
            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var restoredDarkWindow), Is.True);
            Assert.That((restoredDarkWindow.R, restoredDarkWindow.G, restoredDarkWindow.B), Is.EqualTo((0x1A, 0x1A, 0x1A)));
        }
    }

    /// <summary>
    /// JSON theme files in DataDirectory/themes and third-party dependent mods can register custom themes,
    /// survive malformed JSON files, and clean up registered themes on hot unload.
    /// </summary>
    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task PackagedThemes_CustomJsonAndDependentMod_RegistersFallsBackAndCollects()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Everywhere.Themes.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var host = ModTestHost.Current;

            var customDirectory = Path.Combine(host.GetModDataDirectory("everywhere.themes"), "themes");
            Directory.CreateDirectory(customDirectory);
            await File.WriteAllTextAsync(Path.Combine(customDirectory, "broken.json"), "{ not-valid-json");
            await File.WriteAllTextAsync(
                Path.Combine(customDirectory, "midnight.json"),
                """
                {
                  "id": "json.midnight",
                  "name": "JSON Midnight",
                  "variant": "dark",
                  "codeTheme": "OneDark",
                  "palette": {
                    "windowBackground": "#101218",
                    "cardBackground": "#1A1E29",
                    "secondaryCardBackground": "#0D0F14",
                    "dialogBackground": "#161A24",
                    "inputBackground": "#0C0E13",
                    "foreground": "#ECEFF4",
                    "mutedForeground": "#8892A6",
                    "border": "#2A3042",
                    "primary": "#5E81AC",
                    "secondary": "#232838",
                    "destructive": "#BF616A",
                    "info": "#81A1C1",
                    "success": "#A3BE8C",
                    "warning": "#EBCB8B"
                  }
                }
                """);

            var themesStagedPath = host.StagedModPaths.Single();
            var dependentDirectory = CreateDependentModDirectory(tempRoot, "themes.consumer");

            var loaded = await host.ModManager.ImportLocalBatchAsync(
            [
                new ModLocalImportItem(themesStagedPath, ModLocalImportKind.Directory),
                new ModLocalImportItem(dependentDirectory, ModLocalImportKind.Directory)
            ]);
            Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));

            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            AppearanceManager.Shared.UpdateAccentColor(null);
            await PumpUIAsync();

            var registry = host.Services.GetRequiredService<IModSettingsRegistry>();
            await ExerciseCustomAndExternalThemesAsync(registry);

            // Unloading only the dependent mod removes its theme and falls back cleanly without RestartRequired.
            var consumerDisabled = await host.ModManager.SetEnabledAsync("themes.consumer", isEnabled: false);
            await PumpUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(consumerDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(consumerDisabled));
                Assert.That(host.ModManager.IsRestartRequired, Is.False);
                Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var fallbackDark), Is.True);
                Assert.That((fallbackDark.R, fallbackDark.G, fallbackDark.B), Is.EqualTo((0x1A, 0x1A, 0x1A)));
            }

            // Unloading the themes mod itself collects cleanly.
            var themesDisabled = await host.ModManager.SetEnabledAsync("everywhere.themes", isEnabled: false);
            await PumpUIAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(themesDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(themesDisabled));
                Assert.That(host.ModManager.IsRestartRequired, Is.False);
                Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [EverywhereModTest(AutoLoadStagedMods = false)]
    public async Task PackagedThemes_ReloadCustomJsonThemes_PreservesSelectionUpdatesPaletteAndHandlesRemovalAndConflicts()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Everywhere.Themes.Reload.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);

        try
        {
            var host = ModTestHost.Current;
            var customDirectory = Path.Combine(host.GetModDataDirectory("everywhere.themes"), "themes");
            Directory.CreateDirectory(customDirectory);

            var midnightPath = Path.Combine(customDirectory, "midnight.json");
            await File.WriteAllTextAsync(midnightPath, BuildJsonThemePayload("json.midnight", "JSON Midnight", "#101218", "#5E81AC"));

            var themesStagedPath = host.StagedModPaths.Single();
            var dependentDirectory = CreateDependentModDirectory(tempRoot, "themes.consumer.reload");
            var loaded = await host.ModManager.ImportLocalBatchAsync(
            [
                new ModLocalImportItem(themesStagedPath, ModLocalImportKind.Directory),
                new ModLocalImportItem(dependentDirectory, ModLocalImportKind.Directory)
            ]);
            Assert.That(loaded.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(loaded));

            Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
            AppearanceManager.Shared.UpdateAccentColor(null);
            await PumpUIAsync();

            var registry = host.Services.GetRequiredService<IModSettingsRegistry>();
            await ExerciseReloadCustomJsonThemesUiAsync(registry, customDirectory, midnightPath);

            var consumerDisabled = await host.ModManager.SetEnabledAsync("themes.consumer.reload", isEnabled: false);
            var themesDisabled = await host.ModManager.SetEnabledAsync("everywhere.themes", isEnabled: false);
            await PumpUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(consumerDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(consumerDisabled));
                Assert.That(themesDisabled.Status, Is.EqualTo(ModOperationStatus.Applied), Describe(themesDisabled));
                Assert.That(host.ModManager.IsRestartRequired, Is.False);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static string BuildJsonThemePayload(string id, string name, string windowBackground, string primary) =>
        $$"""
        {
          "id": "{{id}}",
          "name": "{{name}}",
          "variant": "dark",
          "codeTheme": "OneDark",
          "palette": {
            "windowBackground": "{{windowBackground}}",
            "cardBackground": "#1A1E29",
            "secondaryCardBackground": "#0D0F14",
            "dialogBackground": "#161A24",
            "inputBackground": "#0C0E13",
            "foreground": "#ECEFF4",
            "mutedForeground": "#8892A6",
            "border": "#2A3042",
            "primary": "{{primary}}",
            "secondary": "#232838",
            "destructive": "#BF616A",
            "info": "#81A1C1",
            "success": "#A3BE8C",
            "warning": "#EBCB8B"
          }
        }
        """;

    private static string? GetSelectedOptionId(ComboBox comboBox) =>
        comboBox.SelectedItem?.GetType().GetProperty("Id")?.GetValue(comboBox.SelectedItem) as string;

    private static string[] GetComboBoxOptionIds(ComboBox comboBox) =>
        comboBox.ItemsSource?
            .Cast<object>()
            .Select(static item => item.GetType().GetProperty("Id")?.GetValue(item) as string)
            .Where(static id => !string.IsNullOrEmpty(id))
            .Cast<string>()
            .ToArray()
        ?? [];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseMainThemesFlowAsync(IModSettingsRegistry registry)
    {
        var view = (SettingsItemsControl)(registry.CreateView("everywhere.themes")
            ?? throw new AssertionException("Expected Themes settings view."));
        var window = new Window { Width = 800, Height = 500, Content = view };
        window.Show();
        try
        {
            await PumpUIAsync();
            window.UpdateLayout();

            var selectors = view.GetVisualDescendants().OfType<ComboBox>().ToArray();
            Assert.That(selectors, Has.Length.EqualTo(2));

            var lightComboBox = selectors[0];
            var darkComboBox = selectors[1];

            // Select Catppuccin Latte for Light and Catppuccin Mocha for Dark.
            SelectOptionByText(lightComboBox, "Catppuccin Latte");
            SelectOptionByText(darkComboBox, "Catppuccin Mocha");
            await PumpUIAsync();

            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var mochaWindow), Is.True);
            Assert.That((mochaWindow.R, mochaWindow.G, mochaWindow.B), Is.EqualTo((0x1E, 0x1E, 0x2E)));
            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var mochaPrimary), Is.True);
            Assert.That(mochaPrimary, Is.EqualTo(Color.Parse("#CBA6F7")));
            Assert.That(TryGetResource<Color>("PrimaryColor20", ThemeVariant.Dark, out var mochaPrimary20), Is.True);
            Assert.That(mochaPrimary20.A, Is.EqualTo(51));
            Assert.That(TryGetResource<Color>("ThemeBackgroundColor", ThemeVariant.Dark, out var mochaThemeBg), Is.True);
            Assert.That(mochaThemeBg, Is.EqualTo(Color.Parse("#181825")));
            Assert.That(TryGetResource<string>("BaseStylesheet", ThemeVariant.Dark, out var mochaCss), Is.True);
            Assert.That(mochaCss, Does.Contain("#CDD6F4"));

            // Same-variant switch (Dark -> Dark: Catppuccin Mocha -> Ayu Dark) updates resources without ActualThemeVariant change.
            SelectOptionByText(darkComboBox, "Ayu Dark");
            await PumpUIAsync();

            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var ayuWindow), Is.True);
            Assert.That((ayuWindow.R, ayuWindow.G, ayuWindow.B), Is.EqualTo((0x0B, 0x0E, 0x14)));
            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var ayuPrimary), Is.True);
            Assert.That(ayuPrimary, Is.EqualTo(Color.Parse("#E6B450")));

            // Variant switch (Dark -> Light) activates the Light slot theme.
            Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
            await PumpUIAsync();

            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Light, out var latteWindow), Is.True);
            Assert.That((latteWindow.R, latteWindow.G, latteWindow.B), Is.EqualTo((0xEF, 0xF1, 0xF5)));
            Assert.That(TryGetResource<ThemeName>("ColorTheme", ThemeVariant.Light, out var latteCodeTheme), Is.True);
            Assert.That(latteCodeTheme, Is.EqualTo(ThemeName.QuietLight));
            Assert.That(TryGetResource<string>("BaseStylesheet", ThemeVariant.Light, out var latteCss), Is.True);
            Assert.That(latteCss, Does.Contain("#4C4F69"));
            Assert.That(latteCss, Does.Not.Contain("#1A1A1A"));

            // Override accent toggle applies AppearanceManager's global accent color over the active theme.
            var overrideToggle = view.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            overrideToggle.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            SystemAccentColors.ColorOverride = Color.Parse("#FF3366");
            AppearanceManager.Shared.UpdateAccentColor(Color.Parse("#FF3366"));
            await PumpUIAsync();

            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Light, out var overriddenPrimary), Is.True);
            Assert.That(overriddenPrimary, Is.EqualTo(Color.Parse("#FF3366")));
            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Light, out var preservedWindow), Is.True);
            Assert.That((preservedWindow.R, preservedWindow.G, preservedWindow.B), Is.EqualTo((0xEF, 0xF1, 0xF5)));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseReloadCustomJsonThemesUiAsync(
        IModSettingsRegistry registry,
        string customDirectory,
        string midnightPath
    )
    {
        var view = (SettingsItemsControl)(registry.CreateView("everywhere.themes")
            ?? throw new AssertionException("Expected Themes settings view."));
        var window = new Window { Width = 800, Height = 500, Content = view };
        window.Show();
        try
        {
            await PumpUIAsync();
            window.UpdateLayout();

            var darkComboBox = view.GetVisualDescendants().OfType<ComboBox>().ElementAt(1);
            var reloadButton = view.GetVisualDescendants()
                .OfType<Button>()
                .Single(static button => button.Name == "ReloadButton");

            SelectOptionByText(darkComboBox, "JSON Midnight");
            await PumpUIAsync();

            Assert.That(GetSelectedOptionId(darkComboBox), Is.EqualTo("json.midnight"));
            Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var initialWindowBg), Is.True);
            Assert.That((initialWindowBg.R, initialWindowBg.G, initialWindowBg.B), Is.EqualTo((0x10, 0x12, 0x18)));

            // 1. Unchanged JSON reload must keep the active & persisted selection on json.midnight.
            reloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetSelectedOptionId(darkComboBox), Is.EqualTo("json.midnight"));
                Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var reloadedBg), Is.True);
                Assert.That((reloadedBg.R, reloadedBg.G, reloadedBg.B), Is.EqualTo((0x10, 0x12, 0x18)));
            }

            // 2. Updated palette with a malformed sibling JSON file updates live resources and tolerates bad JSON.
            await File.WriteAllTextAsync(midnightPath, BuildJsonThemePayload("json.midnight", "JSON Midnight", "#223344", "#88C0D0"));
            await File.WriteAllTextAsync(Path.Combine(customDirectory, "broken.json"), "{ invalid-json");

            reloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetSelectedOptionId(darkComboBox), Is.EqualTo("json.midnight"));
                Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var updatedBg), Is.True);
                Assert.That((updatedBg.R, updatedBg.G, updatedBg.B), Is.EqualTo((0x22, 0x33, 0x44)));
                Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var updatedPrimary), Is.True);
                Assert.That(updatedPrimary, Is.EqualTo(Color.Parse("#88C0D0")));
            }

            // 3. Duplicate/conflicting ID against a third-party mod rejects cleanly without dropping prior custom themes.
            var conflictPath = Path.Combine(customDirectory, "conflict.json");
            await File.WriteAllTextAsync(conflictPath, BuildJsonThemePayload("external.solar", "Conflicting Solar", "#331122", "#FF0055"));

            reloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetSelectedOptionId(darkComboBox), Is.EqualTo("json.midnight"));
                Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var conflictKeptBg), Is.True);
                Assert.That((conflictKeptBg.R, conflictKeptBg.G, conflictKeptBg.B), Is.EqualTo((0x22, 0x33, 0x44)));
                Assert.That(GetComboBoxOptionIds(darkComboBox), Does.Contain("external.solar"));
            }

            // Verify external third-party registration remained intact and selectable after failed conflict reload.
            SelectOptionByText(darkComboBox, "External Mod Solar");
            await PumpUIAsync();
            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var externalPrimary), Is.True);
            Assert.That(externalPrimary, Is.EqualTo(Color.Parse("#2AA198")));

            // Switch back to json.midnight, then delete JSON files so the final committed set lacks json.midnight.
            SelectOptionByText(darkComboBox, "JSON Midnight");
            await PumpUIAsync();
            File.Delete(conflictPath);
            File.Delete(midnightPath);

            reloadButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await PumpUIAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(GetComboBoxOptionIds(darkComboBox), Does.Not.Contain("json.midnight"));
                Assert.That(GetComboBoxOptionIds(darkComboBox), Does.Contain("external.solar"));
                Assert.That(GetSelectedOptionId(darkComboBox), Is.EqualTo("default.dark"));
                Assert.That(TryGetResource<Color>("WindowBackgroundColor", ThemeVariant.Dark, out var fallbackBg), Is.True);
                Assert.That((fallbackBg.R, fallbackBg.G, fallbackBg.B), Is.EqualTo((0x1A, 0x1A, 0x1A)));
            }
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseCustomAndExternalThemesAsync(IModSettingsRegistry registry)
    {
        var view = (SettingsItemsControl)(registry.CreateView("everywhere.themes")
            ?? throw new AssertionException("Expected Themes settings view."));
        var window = new Window { Width = 800, Height = 500, Content = view };
        window.Show();
        try
        {
            await PumpUIAsync();
            window.UpdateLayout();

            var darkComboBox = view.GetVisualDescendants().OfType<ComboBox>().ElementAt(1);

            // Both JSON and dependent-mod themes are available and selectable.
            SelectOptionByText(darkComboBox, "JSON Midnight");
            await PumpUIAsync();
            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var jsonPrimary), Is.True);
            Assert.That(jsonPrimary, Is.EqualTo(Color.Parse("#5E81AC")));
            Assert.That(TryGetResource<ThemeName>("ColorTheme", ThemeVariant.Dark, out var jsonCodeTheme), Is.True);
            Assert.That(jsonCodeTheme, Is.EqualTo(ThemeName.OneDark));

            SelectOptionByText(darkComboBox, "External Mod Solar");
            await PumpUIAsync();
            Assert.That(TryGetResource<Color>("PrimaryColor", ThemeVariant.Dark, out var modPrimary), Is.True);
            Assert.That(modPrimary, Is.EqualTo(Color.Parse("#2AA198")));
        }
        finally
        {
            window.Content = null;
            window.Close();
        }
    }

    private static string CreateDependentModDirectory(string root, string id)
    {
        var package = Path.Combine(root, id);
        Directory.CreateDirectory(package);
        const string fileName = "ThemesConsumerFixture.dll";
        EmitDependentThemeModAssembly(Path.Combine(package, fileName));

        var manifest = new ModManifest
        {
            Id = id,
            Version = "1.0.0",
            Entry = new UniversalModEntry
            {
                Assembly = fileName,
                Type = "ThemesConsumer.DependentThemeMod",
                Assemblies = [fileName],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)",
                Dependencies =
                [
                    new ModDependency
                    {
                        Id = "everywhere.themes",
                        Version = "[1.0.0,)",
                        IsOptional = false,
                        Assemblies = ["Everywhere.Mods.Themes"]
                    }
                ]
            }
        };
        ModManifestFile.Write(package, manifest);
        return package;
    }

    private static void EmitDependentThemeModAssembly(string outputPath)
    {
        var assemblyName = new AssemblyName("ThemesConsumerFixture");
        var ab = new PersistedAssemblyBuilder(assemblyName, typeof(object).Assembly);
        var mb = ab.DefineDynamicModule("ThemesConsumerFixture.dll");
        var tb = mb.DefineType(
            "ThemesConsumer.DependentThemeMod",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(object),
            [typeof(IMod)]);

        var ctor = tb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ret);

        var setProp = tb.DefineMethod(
            "SetProp",
            MethodAttributes.Private | MethodAttributes.Static,
            typeof(void),
            [typeof(object), typeof(string), typeof(object)]);
        var setIl = setProp.GetILGenerator();
        setIl.Emit(OpCodes.Ldarg_0);
        setIl.Emit(OpCodes.Callvirt, typeof(object).GetMethod(nameof(GetType))!);
        setIl.Emit(OpCodes.Ldarg_1);
        setIl.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Instance));
        setIl.Emit(OpCodes.Callvirt, typeof(Type).GetMethod(nameof(Type.GetProperty), [typeof(string), typeof(BindingFlags)])!);
        setIl.Emit(OpCodes.Ldarg_0);
        setIl.Emit(OpCodes.Ldarg_2);
        setIl.Emit(OpCodes.Callvirt, typeof(PropertyInfo).GetMethod(nameof(PropertyInfo.SetValue), [typeof(object), typeof(object)])!);
        setIl.Emit(OpCodes.Ret);

        var initMethod = tb.DefineMethod(
            nameof(IMod.InitializeAsync),
            MethodAttributes.Public | MethodAttributes.Final | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            typeof(ValueTask),
            [typeof(IModContext), typeof(CancellationToken)]);
        var il = initMethod.GetILGenerator();

        var themesAsmLocal = il.DeclareLocal(typeof(Assembly));
        var paletteLocal = il.DeclareLocal(typeof(object));
        var definitionLocal = il.DeclareLocal(typeof(object));
        var argsLocal = il.DeclareLocal(typeof(object[]));

        var loadAssemblyMethod = typeof(Assembly).GetMethod(nameof(Assembly.Load), [typeof(string)])!;
        var getTypeMethod = typeof(Assembly).GetMethod(nameof(Assembly.GetType), [typeof(string), typeof(bool)])!;
        var createInstanceMethod = typeof(Activator).GetMethod(nameof(Activator.CreateInstance), [typeof(Type)])!;
        var parseColorMethod = typeof(Color).GetMethod(nameof(Color.Parse), [typeof(string)])!;
        var parseEnumMethod = typeof(Enum).GetMethod(nameof(Enum.Parse), [typeof(Type), typeof(string)])!;
        var getMethodMethod = typeof(Type).GetMethod(nameof(Type.GetMethod), [typeof(string), typeof(BindingFlags)])!;
        var invokeMethod = typeof(MethodBase).GetMethod(nameof(MethodBase.Invoke), [typeof(object), typeof(object[])])!;
        var registerMethod = typeof(IModContext).GetMethod(nameof(IModContext.Register), [typeof(object)])!;
        var completedTaskGetter = typeof(ValueTask).GetProperty(nameof(ValueTask.CompletedTask))!.GetGetMethod()!;

        il.Emit(OpCodes.Ldstr, "Everywhere.Mods.Themes");
        il.Emit(OpCodes.Call, loadAssemblyMethod);
        il.Emit(OpCodes.Stloc, themesAsmLocal);

        il.Emit(OpCodes.Ldloc, themesAsmLocal);
        il.Emit(OpCodes.Ldstr, "Everywhere.Mods.Themes.ThemePalette");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, getTypeMethod);
        il.Emit(OpCodes.Call, createInstanceMethod);
        il.Emit(OpCodes.Stloc, paletteLocal);

        (string Name, string Hex)[] colors =
        [
            ("WindowBackground", "#002B36"),
            ("CardBackground", "#073642"),
            ("SecondaryCardBackground", "#00212B"),
            ("DialogBackground", "#073642"),
            ("InputBackground", "#001E26"),
            ("Foreground", "#93A1A1"),
            ("MutedForeground", "#657B83"),
            ("Border", "#294C57"),
            ("Primary", "#2AA198"),
            ("Secondary", "#094150"),
            ("Destructive", "#DC322F"),
            ("Info", "#268BD2"),
            ("Success", "#859900"),
            ("Warning", "#B58900")
        ];

        foreach (var (name, hex) in colors)
        {
            il.Emit(OpCodes.Ldloc, paletteLocal);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldstr, hex);
            il.Emit(OpCodes.Call, parseColorMethod);
            il.Emit(OpCodes.Box, typeof(Color));
            il.Emit(OpCodes.Call, setProp);
        }

        il.Emit(OpCodes.Ldloc, themesAsmLocal);
        il.Emit(OpCodes.Ldstr, "Everywhere.Mods.Themes.ThemeDefinition");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, getTypeMethod);
        il.Emit(OpCodes.Call, createInstanceMethod);
        il.Emit(OpCodes.Stloc, definitionLocal);

        il.Emit(OpCodes.Ldloc, definitionLocal);
        il.Emit(OpCodes.Ldstr, "Id");
        il.Emit(OpCodes.Ldstr, "external.solar");
        il.Emit(OpCodes.Call, setProp);

        il.Emit(OpCodes.Ldloc, definitionLocal);
        il.Emit(OpCodes.Ldstr, "DisplayName");
        il.Emit(OpCodes.Ldstr, "External Mod Solar");
        il.Emit(OpCodes.Call, setProp);

        il.Emit(OpCodes.Ldloc, definitionLocal);
        il.Emit(OpCodes.Ldstr, "Variant");
        il.Emit(OpCodes.Ldloc, themesAsmLocal);
        il.Emit(OpCodes.Ldstr, "Everywhere.Mods.Themes.ThemeBaseVariant");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, getTypeMethod);
        il.Emit(OpCodes.Ldstr, "Dark");
        il.Emit(OpCodes.Call, parseEnumMethod);
        il.Emit(OpCodes.Call, setProp);

        il.Emit(OpCodes.Ldloc, definitionLocal);
        il.Emit(OpCodes.Ldstr, "Palette");
        il.Emit(OpCodes.Ldloc, paletteLocal);
        il.Emit(OpCodes.Call, setProp);

        // ThemeRegistry.RegisterTheme(definition)
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, typeof(object));
        il.Emit(OpCodes.Stloc, argsLocal);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, definitionLocal);
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, themesAsmLocal);
        il.Emit(OpCodes.Ldstr, "Everywhere.Mods.Themes.ThemeRegistry");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, getTypeMethod);
        il.Emit(OpCodes.Ldstr, "RegisterTheme");
        il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Static));
        il.Emit(OpCodes.Callvirt, getMethodMethod);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Callvirt, invokeMethod);
        il.Emit(OpCodes.Callvirt, registerMethod);

        il.Emit(OpCodes.Call, completedTaskGetter);
        il.Emit(OpCodes.Ret);

        tb.CreateType();
        ab.Save(outputPath);
    }

    private static void SelectOptionByText(ComboBox comboBox, string expectedText)
    {
        var items = comboBox.ItemsSource?.Cast<object>().ToArray()
            ?? throw new AssertionException("ComboBox ItemsSource is empty.");

        var match = items.FirstOrDefault(item =>
            item.GetType().GetProperty("DisplayNameKey")?.GetValue(item) is IDynamicLocaleKey key &&
            string.Equals(key.ToString(), expectedText, StringComparison.Ordinal));

        Assert.That(match, Is.Not.Null, $"Expected option '{expectedText}' in theme selector.");
        comboBox.SelectedItem = match;
    }

    private static bool TryGetResource<TValue>(object key, ThemeVariant variant, out TValue value)
    {
        if (Application.Current?.TryFindResource(key, variant, out var raw) is true && raw is TValue typed)
        {
            value = typed;
            return true;
        }

        value = default!;
        return false;
    }

    private static Task PumpUIAsync() => Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background).GetTask();

    private static string Describe(ModOperationResult result) =>
        string.Join("; ", result.Diagnostics.Select(static diagnostic => $"{diagnostic.Code}:{diagnostic.Detail}"));
}
