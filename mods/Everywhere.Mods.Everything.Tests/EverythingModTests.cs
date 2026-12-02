using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Chat;
using Everywhere.Chat.Plugins;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Packaging;
using Everywhere.Modding.Testing;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.ViewModels;
using Everywhere.Views;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Everywhere.Mods.Everything.Tests;

/// <summary>
/// Exercises the staged <c>everywhere.everything</c> built-in mod inside <see cref="ModTestHost"/>
/// without referencing its collectible implementation directly.
/// </summary>
[NonParallelizable]
public sealed class EverythingModTests
{
    /// <summary>
    /// Verifies the staged Everything manifest and localized metadata across all platforms,
    /// and confirms non-Windows hosts cleanly skip the Windows-only mod without failing startup.
    /// </summary>
    [Test]
    public async Task StagedEverything_ManifestAndNonWindowsPlatformSkip_AreValid()
    {
        var stagedDirectory = HostAssemblyBootstrap.GetStagedModPathsFromAssembly(typeof(EverythingModTests).Assembly).Single();
        var manifest = ModManifestFile.Read(stagedDirectory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(manifest.Id, Is.EqualTo("everywhere.everything"));
            Assert.That(manifest.Name["EN"], Is.EqualTo("Everything"));
            Assert.That(manifest.Description["zh-Hans"], Is.Not.Empty);
            Assert.That(manifest.Readme.Keys, Is.EquivalentTo(new[] { "en", "zh-hans" }));
            Assert.That(File.Exists(PackagePath.Resolve(stagedDirectory, manifest.Readme["zh-Hans"])), Is.True);
        }

        if (!OperatingSystem.IsWindows())
        {
            await using var host = await ModTestHost.CreateAsync(new ModTestHostOptions
            {
                ShouldAllowModLoadFailure = true
            });

            var summary = host.ModManager.InstalledMods.Single(static m => m.Id == "everywhere.everything");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(summary.State, Is.EqualTo(ModState.Skipped));
                Assert.That(summary.IsEnabled, Is.True);
            }
        }
    }

    /// <summary>
    /// Uses isolated Everything 1.5 instances as user-owned processes, including settings edits and two activations.
    /// Old tool functions and settings views remain reachable while the mod and its native DLLs must unload cleanly.
    /// </summary>
    [Test]
    [Platform("Win")]
    [Explicit("Launches isolated Windows Everything 1.5 processes for live integration testing.")]
    public async Task StagedEverything_QueryAndUnload_PreservesUserProcessAndRevokesTools()
    {
        var watchdog = Substitute.For<IWatchdogManager>();
        await ModTestHost.RunAsync(
            async host =>
            {
                var stagedDirectory = host.StagedModPaths.Single();
                var executable = Directory.EnumerateFiles(stagedDirectory, "Everything.exe", SearchOption.AllDirectories).Single();
                var tempProcessRoot = Path.Combine(Path.GetTempPath(), "Everywhere.Everything.Tests", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempProcessRoot);

                var instanceName = "Everywhere-Integration-" + Guid.NewGuid().ToString("N");
                var userData = Path.Combine(tempProcessRoot, "user-instance");
                Directory.CreateDirectory(userData);
                var files = Path.Combine(tempProcessRoot, "files");
                Directory.CreateDirectory(files);
                await File.WriteAllTextAsync(Path.Combine(files, "everywhere-integration-file.txt"), "sample");
                await File.WriteAllTextAsync(
                    Path.Combine(userData, "Everything.ini"),
                    "[Everything]\r\napp_data=0\r\nrun_as_admin=0\r\nindex_as_admin=0\r\nshow_tray_icon=0\r\n");
                using var userProcess = Start(
                    executable,
                    userData,
                    "-instance",
                    instanceName,
                    "-startup",
                    "-config",
                    Path.Combine(userData, "Everything.ini"),
                    "-db",
                    Path.Combine(userData, "Everything.db"),
                    "-no-auto-include",
                    "-no-auto-index",
                    "-folders",
                    files,
                    "-is-run-as");

                var secondInstanceName = "Everywhere-Integration-" + Guid.NewGuid().ToString("N");
                var secondUserData = Path.Combine(tempProcessRoot, "second-user-instance");
                var secondFiles = Path.Combine(tempProcessRoot, "second-files");
                Directory.CreateDirectory(secondUserData);
                Directory.CreateDirectory(secondFiles);
                await File.WriteAllTextAsync(Path.Combine(secondFiles, "everywhere-integration-second.txt"), "second index");
                File.Copy(Path.Combine(userData, "Everything.ini"), Path.Combine(secondUserData, "Everything.ini"));
                using var secondUserProcess = Start(
                    executable,
                    secondUserData,
                    "-instance",
                    secondInstanceName,
                    "-startup",
                    "-config",
                    Path.Combine(secondUserData, "Everything.ini"),
                    "-db",
                    Path.Combine(secondUserData, "Everything.db"),
                    "-no-auto-include",
                    "-no-auto-index",
                    "-folders",
                    secondFiles,
                    "-is-run-as");

                var manager = host.Services.GetRequiredService<IChatPluginManager>();
                using var page = new ChatPluginPageViewModel(
                    manager,
                    host.Services.GetRequiredService<Settings>(),
                    new PersistentState(new InMemoryKeyValueStorage()));

                var modDataDirectory = host.GetModDataDirectory("everywhere.everything");
                var storeDirectory = Path.Combine(Path.GetDirectoryName(host.DataDirectory)!, "store");
                var settingsPath = Path.Combine(modDataDirectory, "settings.json");
                await File.WriteAllTextAsync(settingsPath, JsonSerializer.Serialize(new { Version = "1.0.0", InstanceName = instanceName }));

                try
                {
                    for (var round = 0; round < 2; round++)
                    {
                        var activationResult = round == 0
                            ? await host.ModManager.ImportDirectoryAsync(stagedDirectory)
                            : await host.ModManager.SetEnabledAsync("everywhere.everything", isEnabled: true);
                        AssertApplied(activationResult);

                        var binding = await QueryAsync(
                            manager,
                            host.Services,
                            round == 0 ? "everywhere-integration-file.txt" : "everywhere-integration-second.txt");

                        EditSettings(page, executable, round == 0 ? instanceName : secondInstanceName, secondInstanceName);

                        if (round == 0)
                        {
                            // The already-created chat snapshot must use the changed target without re-registering tools.
                            var result = await binding.InvokeAsync(
                                host.Services,
                                new FunctionCallContent(
                                    "second-call",
                                    binding.Declaration.Name,
                                    new Dictionary<string, object?> { ["searchPattern"] = "everywhere-integration-" }),
                                CancellationToken.None);
                            Assert.That(result.Result?.ToString(), Does.Contain("everywhere-integration-second.txt"));
                            Assert.That(result.Result?.ToString(), Does.Not.Contain("everywhere-integration-file.txt"));
                        }

                        // Automatic saving must complete while the mod is still active, independently of final disposal.
                        Assert.That(() => ReadSavedInstanceName(settingsPath), Is.EqualTo(secondInstanceName).After(5000, 50));

                        AssertApplied(await host.ModManager.SetEnabledAsync("everywhere.everything", isEnabled: false));
                        Assert.That(host.ModManager.IsRestartRequired, Is.False);
                        Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                        Assert.That(userProcess.HasExited, Is.False);
                        Assert.That(secondUserProcess.HasExited, Is.False);
                        await Assert.ThrowsAsync<InvalidOperationException>(() => binding.InvokeAsync(
                            host.Services,
                            new FunctionCallContent("retired-call", binding.Declaration.Name),
                            CancellationToken.None));

                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                        Assert.That(manager.NativePlugins.Any(static p => p.Key == "mod.everything"), Is.False);
                        Assert.That(page.ToolSettings.NativePlugins.Any(static p => p.Plugin.Key == "mod.everything"), Is.False);

                        using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
                        Assert.That(saved.RootElement.GetProperty("ExecutablePath").GetString(), Is.EqualTo(executable));
                        Assert.That(saved.RootElement.GetProperty("InstanceName").GetString(), Is.EqualTo(secondInstanceName));
                        Assert.That(LocaleManager.TryGetString("Everything_Header", out _), Is.False);

                        using var process = Process.GetCurrentProcess();
                        Assert.That(
                            process.Modules.Cast<ProcessModule>()
                                .Any(module => module.FileName.StartsWith(
                                    storeDirectory,
                                    StringComparison.OrdinalIgnoreCase)),
                            Is.False);
                    }

                    Assert.That(watchdog.ReceivedCalls(), Is.Empty, "User-owned processes must never be registered with Watchdog.");
                }
                finally
                {
                    await StopAsync(userProcess, executable, userData, instanceName);
                    await StopAsync(secondUserProcess, executable, secondUserData, secondInstanceName);
                    if (Directory.Exists(tempProcessRoot))
                    {
                        Directory.Delete(tempProcessRoot, recursive: true);
                    }
                }
            },
            new ModTestHostOptions
            {
                ShouldAutoLoadStagedMods = false,
                ConfigureServices = services => services.Replace(ServiceDescriptor.Singleton(watchdog))
            });
    }

    /// <summary>
    /// Completes invocation frames before the caller verifies collectible ownership.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ToolBinding> QueryAsync(IChatPluginManager manager, IServiceProvider services, string fileName)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var chat = services.GetRequiredService<IChatContextManager>().Current;
        var everythingPlugin = manager.NativePlugins.Single(static p => p.Key == "mod.everything");
        var rules = new ObservableToolRulesets { [ToolSettingsKey.ForPlugin(everythingPlugin)] = true };
        var scope = await manager.CreateScopeAsync(
            new AdvancedAssistantConfiguration(),
            chat,
            chat.Data.RootNode,
            rules,
            CancellationToken.None);
        if (!scope.TryGetBinding("mod__search_files", out var binding, out _))
        {
            throw new AssertionException("Missing mod__search_files binding.");
        }

        var result = await binding.InvokeAsync(
            services,
            new FunctionCallContent(
                "query-call",
                binding.Declaration.Name,
                new Dictionary<string, object?> { ["searchPattern"] = fileName }),
            CancellationToken.None);
        Assert.That(result.Result?.ToString(), Does.Contain(fileName));
        return binding;
    }

    /// <summary>
    /// Edits generated settings through the actual chat-page entry without retaining mod-defined models or bindings.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EditSettings(
        ChatPluginPageViewModel page,
        string executable,
        string expectedInstance,
        string nextInstance
    )
    {
        var entry = page.ToolSettings.NativePlugins.Single(static p => p.Plugin.Key == "mod.everything");
        if (entry.Plugin.BeautifulIcon is not ChatPluginBeautifulIcon.EncodedImage
            {
                Format: ChatPluginImageFormat.Svg,
                Data.IsEmpty: false
            } encoded)
        {
            throw new AssertionException("Missing embedded Everything SVG icon.");
        }

        using (var stream = new MemoryStream(encoded.Data.ToArray(), writable: false))
        using (var svgSource = SvgSource.LoadFromStream(stream))
        {
            if (svgSource.Picture is null)
            {
                throw new AssertionException("Embedded Everything SVG icon did not decode to a valid vector image.");
            }
        }

        var view = new SettingsItemsControl { ItemsSource = entry.Plugin.SettingsItems };
        var items = (view.ItemsSource ?? throw new AssertionException("Missing settings items.")).Cast<SettingsStringItem>().ToArray();
        Assert.That(items, Has.Length.EqualTo(2));
        Assert.That(items[0].HeaderKey is DynamicLocaleKey { Key: "Everything_ExecutablePath_Header" }, Is.True);
        Assert.That(items[0].DescriptionKey is DynamicLocaleKey { Key: "Everything_ExecutablePath_Description" }, Is.True);
        Assert.That(items[1].HeaderKey is DynamicLocaleKey { Key: "Everything_InstanceName_Header" }, Is.True);
        Assert.That(items[1].DescriptionKey is DynamicLocaleKey { Key: "Everything_InstanceName_Description" }, Is.True);
        Assert.That(items[1].Value, Is.EqualTo(expectedInstance));
        items[0].Value = executable;
        items[1].Value = nextInstance;
        view.ItemsSource = null;
    }

    /// <summary>
    /// Stops only an isolated test-owned instance and awaits its database cleanup.
    /// </summary>
    private static async Task StopAsync(Process process, string executable, string directory, string instanceName)
    {
        using var exit = Start(executable, directory, "-instance", instanceName, "-exit");
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    /// <summary>
    /// Reads only host-owned JSON while the production storage's debounced save completes.
    /// </summary>
    private static string? ReadSavedInstanceName(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("InstanceName").GetString();
    }

    /// <summary>
    /// Starts only the test-owned executable without displaying a console window.
    /// </summary>
    private static Process Start(string executable, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = directory
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new AssertionException("Everything test instance did not start.");
    }

    /// <summary>
    /// Reports host-owned diagnostics without preserving collectible exceptions.
    /// </summary>
    private static void AssertApplied(ModOperationResult result)
    {
        Assert.That(
            result.Status,
            Is.EqualTo(ModOperationStatus.Applied),
            string.Join("; ", result.Diagnostics.Select(static item => item.Code + ": " + item.Detail)));
    }
}
