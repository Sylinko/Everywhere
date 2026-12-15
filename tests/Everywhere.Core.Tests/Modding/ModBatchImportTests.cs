using System.IO.Compression;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Everywhere.Configuration;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Loading;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Hosting.Services;
using Everywhere.Modding.Packaging;
using Everywhere.Navigation;
using Everywhere.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Exercises <see cref="ModManager.ImportLocalBatchAsync"/> O(V + E) dependency resolution
/// and <see cref="DragDropHost"/> / <see cref="DragDropManager"/> overlay routing.
/// </summary>
public sealed class ModBatchImportTests
{
    [Test]
    public async Task ImportLocalBatchAsync_WithCrossDependentModsInReverseOrder_InstallsInSingleApply()
    {
        await using var harness = new BatchHarness();
        var depDir = Path.Combine(harness.Root, "dev-dep");
        var appZip = Path.Combine(harness.Root, "acme.app-1.0.0.zip");
        var themeZip = Path.Combine(harness.Root, "acme.theme-1.0.0.zip");

        WriteFixtureDirectory(depDir, "acme.dep", "1.0.0");
        await File.WriteAllBytesAsync(
            appZip,
            CreateFixtureZipBytes(
                "acme.app",
                "1.0.0",
                [new ModDependency { Id = "acme.dep", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));
        await File.WriteAllBytesAsync(themeZip, CreateFixtureZipBytes("acme.theme", "1.0.0"));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var stateChangedCount = 0;
        manager.StateChanged += (_, _) => Interlocked.Increment(ref stateChangedCount);

        // Pass consumer before its dependency across mixed zip + directory inputs.
        var result = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(appZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(depDir, ModLocalImportKind.Directory),
            new ModLocalImportItem(themeZip, ModLocalImportKind.Zip)
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(Volatile.Read(ref stateChangedCount), Is.EqualTo(1));
            Assert.That(manager.InstalledMods, Has.Count.EqualTo(3));
            Assert.That(manager.InstalledMods.All(static mod => mod is { IsEnabled: true, State: ModState.Active }), Is.True);
            Assert.That(harness.Trace, Does.Contain("init:acme.dep:1.0.0"));
            Assert.That(harness.Trace, Does.Contain("init:acme.app:1.0.0"));
            Assert.That(harness.Trace, Does.Contain("init:acme.theme:1.0.0"));
        }
    }

    [Test]
    public async Task ImportLocalBatchAsync_ExceedingMaxCount_RejectsWithoutMutatingState()
    {
        await using var harness = new BatchHarness();
        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var oversizedBatch = Enumerable.Range(0, ModManager.MaxLocalBatchImportCount + 1)
            .Select(i => new ModLocalImportItem(Path.Combine(harness.Root, $"mod-{i}.zip"), ModLocalImportKind.Zip))
            .ToArray();

        var result = await manager.ImportLocalBatchAsync(oversizedBatch);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Failed));
            Assert.That(manager.InstalledMods, Is.Empty);
        }
    }

    [Test]
    public async Task ImportLocalBatchAsync_WithCorruptAndMissingDepPackages_ImportsValidAndReportsDiagnostics()
    {
        await using var harness = new BatchHarness();
        var validZip = Path.Combine(harness.Root, "acme.valid-1.0.0.zip");
        var missingDepZip = Path.Combine(harness.Root, "acme.broken-1.0.0.zip");
        var corruptZip = Path.Combine(harness.Root, "corrupt.zip");

        await File.WriteAllBytesAsync(validZip, CreateFixtureZipBytes("acme.valid", "1.0.0"));
        await File.WriteAllBytesAsync(
            missingDepZip,
            CreateFixtureZipBytes(
                "acme.broken",
                "1.0.0",
                [new ModDependency { Id = "acme.nonexistent", Version = "[1.0.0,2.0.0)", Assemblies = [] }]));
        await File.WriteAllBytesAsync(corruptZip, "not-a-zip"u8.ToArray());

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);

        var result = await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(corruptZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(missingDepZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(validZip, ModLocalImportKind.Zip)
        ]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.CompletedWithErrors));
            Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain("LocalImportFailed"));
            Assert.That(result.Diagnostics.Select(d => d.Code), Does.Contain("MissingDependency"));
            Assert.That(manager.InstalledMods.Select(m => m.Id), Is.EqualTo(new[] { "acme.broken", "acme.valid" }));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.valid").State, Is.EqualTo(ModState.Active));
            Assert.That(manager.InstalledMods.Single(static m => m.Id == "acme.broken").State, Is.EqualTo(ModState.Blocked));
        }
    }

    [AvaloniaTest]
    public void DragDropHost_RegisterHandler_RoutesLifoRespectsDialogBlockingAndDisposesCleanly()
    {
        var application = Avalonia.Application.Current ?? throw new InvalidOperationException("The test application is not initialized.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        var dialogHost = new DialogHost();
        var dragDropHost = new DragDropHost();
        var owner = new Border();
        var window = new TestShadWindow
        {
            Width = 400,
            Height = 300,
            Content = owner,
            Hosts = [dragDropHost, dialogHost]
        };

        window.Show();
        try
        {
            Assert.That(DragDrop.GetAllowDrop(window), Is.False);

            var dropCalls = new List<string>();
            var lowHandler = new TestDragDropHandler(
                preview: new DragDropPreview(DragDropEffects.Copy, TablerIconKind.FileUpload, "Low"),
                onDrop: () => dropCalls.Add("low"));
            var highHandler = new TestDragDropHandler(
                preview: new DragDropPreview(DragDropEffects.Copy, TablerIconKind.FileImport, "High"),
                onDrop: () => dropCalls.Add("high"));

            var regLow = DragDropManager.RegisterHandler(owner, lowHandler);
            var regHigh = DragDropManager.RegisterHandler(owner, highHandler);
            Assert.That(DragDrop.GetAllowDrop(window), Is.True);

            var dataTransfer = Substitute.For<IDataTransfer>();
            var enterArgs = new DragEventArgs(DragDrop.DragEnterEvent, dataTransfer, window, default, KeyModifiers.None);
            window.RaiseEvent(enterArgs);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(dragDropHost.IsOverlayVisible, Is.True);
                Assert.That(dragDropHost.OverlayMessage, Is.EqualTo("High"));
                Assert.That(dragDropHost.OverlayIcon, Is.EqualTo(TablerIconKind.FileImport));
                Assert.That(enterArgs.DragEffects, Is.EqualTo(DragDropEffects.Copy));
            }

            // Open a modal dialog and confirm DragDropHost refuses drops cleanly.
            dialogHost.IsDialogOpen = true;
            var blockedDrop = new DragEventArgs(DragDrop.DropEvent, dataTransfer, window, default, KeyModifiers.None);
            window.RaiseEvent(blockedDrop);
            Assert.That(dropCalls, Is.Empty);

            dialogHost.IsDialogOpen = false;
            window.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, dataTransfer, window, default, KeyModifiers.None));
            Assert.That(dropCalls, Is.EqualTo(new[] { "high" }));

            // Removing the top handler restores fallback to the lower handler.
            regHigh.Dispose();
            window.RaiseEvent(new DragEventArgs(DragDrop.DragOverEvent, dataTransfer, window, default, KeyModifiers.None));
            Assert.That(dragDropHost.OverlayMessage, Is.EqualTo("Low"));

            regLow.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dragDropHost.IsOverlayVisible, Is.False);
                Assert.That(DragDrop.GetAllowDrop(window), Is.False);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task InstalledListBox_InsertBeforeSelectedItem_KeepsContainersMatchedToItems()
    {
        var application = Avalonia.Application.Current ?? throw new InvalidOperationException("The test application is not initialized.");
        if (!application.Styles.OfType<ShadTheme>().Any())
        {
            application.Styles.Add(new ShadTheme());
        }

        await using var harness = new BatchHarness();
        var mmmZip = Path.Combine(harness.Root, "mmm.middle-1.0.0.zip");
        var zzzZip = Path.Combine(harness.Root, "zzz.last-1.0.0.zip");
        var aaaZip = Path.Combine(harness.Root, "aaa.first-1.0.0.zip");

        await File.WriteAllBytesAsync(mmmZip, CreateFixtureZipBytes("mmm.middle", "1.0.0"));
        await File.WriteAllBytesAsync(zzzZip, CreateFixtureZipBytes("zzz.last", "1.0.0"));
        await File.WriteAllBytesAsync(aaaZip, CreateFixtureZipBytes("aaa.first", "1.0.0"));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);
        await manager.ImportLocalBatchAsync(
        [
            new ModLocalImportItem(mmmZip, ModLocalImportKind.Zip),
            new ModLocalImportItem(zzzZip, ModLocalImportKind.Zip)
        ]);
        Dispatcher.UIThread.RunJobs();

        using var viewModel = new ModPageViewModel(
            manager,
            Substitute.For<IModSettingsRegistry>(),
            new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
            Substitute.For<INavigationService>());
        var listBox = new ListBox
        {
            DataContext = viewModel,
            [!ItemsControl.ItemsSourceProperty] = new Binding($"{nameof(ModPageViewModel.Discover)}.{nameof(ModDiscoverState.InstalledSection)}.{nameof(ModSectionPresentation.Items)}"),
            [!Avalonia.Controls.Primitives.SelectingItemsControl.SelectedItemProperty] =
                new Binding(nameof(ModPageViewModel.ActiveDetailMod)) { Mode = BindingMode.TwoWay },
            ItemTemplate = new FuncDataTemplate<ModItemPresentation>((_, _) =>
                new TextBlock
                {
                    Height = 24,
                    [!TextBlock.TextProperty] = new Binding(nameof(ModItemPresentation.DisplayName))
                })
        };
        var window = new TestShadWindow
        {
            Width = 360,
            Height = 400,
            Content = listBox
        };

        window.Show();
        try
        {
            viewModel.ActiveDetailMod = viewModel.Discover.InstalledSection.Items[^1];
            window.UpdateLayout();
            Assert.That(listBox.SelectedIndex, Is.EqualTo(1));

            await manager.ImportLocalBatchAsync([new ModLocalImportItem(aaaZip, ModLocalImportKind.Zip)]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.Discover.InstalledSection.Items.Select(static item => item.Id), Is.EqualTo(["aaa.first", "mmm.middle", "zzz.last"]));
                Assert.That(listBox.SelectedIndex, Is.EqualTo(2));
                Assert.That(viewModel.ActiveDetailMod?.Id, Is.EqualTo("zzz.last"));

                for (var i = 0; i < viewModel.Discover.InstalledSection.Items.Count; i++)
                {
                    var expected = viewModel.Discover.InstalledSection.Items[i];
                    var container = listBox.ContainerFromIndex(i) as ListBoxItem;
                    Assert.That(container, Is.Not.Null);
                    Assert.That(container!.Content, Is.SameAs(expected));
                    Assert.That(container.IsSelected, Is.EqualTo(i == 2));

                    var textBlock = container.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault();
                    Assert.That(textBlock?.Text, Is.EqualTo(expected.DisplayName));
                }
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task ImportLocalBatchFromPathsAsync_WhenNoDetailOpen_ImportsWithoutOpeningDetailView()
    {
        await using var harness = new BatchHarness();
        var existingZip = Path.Combine(harness.Root, "zzz.existing-1.0.0.zip");
        var importedZip = Path.Combine(harness.Root, "aaa.imported-1.0.0.zip");

        await File.WriteAllBytesAsync(existingZip, CreateFixtureZipBytes("zzz.existing", "1.0.0"));
        await File.WriteAllBytesAsync(importedZip, CreateFixtureZipBytes("aaa.imported", "1.0.0"));

        await using var manager = harness.CreateManager();
        await manager.InitializeAsync(CancellationToken.None);
        await manager.ImportLocalBatchAsync([new ModLocalImportItem(existingZip, ModLocalImportKind.Zip)]);
        Dispatcher.UIThread.RunJobs();

        using var viewModel = new ModPageViewModel(
            manager,
            Substitute.For<IModSettingsRegistry>(),
            new PersistentState(new InMemoryKeyValueStorage()) { HasShownModdingIntroduction = true },
            Substitute.For<INavigationService>());
        Assert.That(viewModel.ActiveDetailMod, Is.Null);

        var selectedHistory = new List<string?>();
        viewModel.PropertyChanged += (sender, e) =>
        {
            if (sender is ModPageViewModel vm && e.PropertyName == nameof(ModPageViewModel.ActiveDetailMod))
            {
                selectedHistory.Add(vm.ActiveDetailMod?.Id);
            }
        };

        var result = await viewModel.ImportLocalBatchFromPathsAsync([new ModLocalImportItem(importedZip, ModLocalImportKind.Zip)]);
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Applied));
            Assert.That(selectedHistory, Is.Empty);
            Assert.That(viewModel.ActiveDetailMod, Is.Null);
            Assert.That(viewModel.Discover.InstalledSection.Items.Select(static item => item.Id), Does.Contain("aaa.imported"));
        }
    }

    public sealed class TestShadWindow : ShadWindow;

    private sealed class TestDragDropHandler(DragDropPreview? preview, Action onDrop) : IDragDropHandler
    {
        public DragDropPreview? Evaluate(DragEventArgs e) => preview;

        public Task HandleDropAsync(DragEventArgs e, CancellationToken cancellationToken)
        {
            onDrop();
            return Task.CompletedTask;
        }
    }

    private static byte[] CreateFixtureZipBytes(string id, string version, ModDependency[]? dependencies = null)
    {
        var staging = Path.Combine(Path.GetTempPath(), "Everywhere.BatchImport.Pkg", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            WriteFixtureDirectory(staging, id, version, dependencies);
            using var memory = new MemoryStream();
            ZipFile.CreateFromDirectory(staging, memory);
            return memory.ToArray();
        }
        finally
        {
            Directory.Delete(staging, recursive: true);
        }
    }

    private static void WriteFixtureDirectory(string directory, string id, string version, ModDependency[]? dependencies = null)
    {
        Directory.CreateDirectory(directory);
        var assemblyLocation = typeof(ModBatchImportTests).Assembly.Location;
        var assemblyFileName = Path.GetFileName(assemblyLocation);
        File.Copy(assemblyLocation, Path.Combine(directory, assemblyFileName), overwrite: true);

        var manifest = new ModManifest
        {
            Id = id,
            Version = version,
            Name = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = id },
            Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["en"] = "Batch import test mod" },
            Entry = new UniversalModEntry
            {
                Assembly = assemblyFileName,
                Type = "Everywhere.Core.Tests.Modding.Fixtures.CollectibleLifecycleMod",
                Assemblies = [assemblyFileName],
                Framework = "net11.0",
                ModApiVersion = "[1.0.0,2.0.0)",
                Dependencies = dependencies ?? []
            }
        };
        ModManifestFile.Write(directory, manifest);
    }

    private sealed class BatchHarness : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "Everywhere.BatchImport.Tests", Guid.NewGuid().ToString("N"));

        public IList<string> Trace { get; } = new List<string>();

        private readonly HostServiceContainer _services;
        private readonly HostAssemblyCatalog _catalog;
        private readonly ModHostEnvironment _host = new("win-x64", "0.9.0", "1.0.0", "net11.0");

        public BatchHarness()
        {
            Directory.CreateDirectory(Root);
            _services = new HostServiceContainer(new ServiceCollection().AddSingleton(Trace));

            var selfLocation = typeof(ModBatchImportTests).Assembly.Location;
            var hostPaths = Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                .Append(typeof(Porta.Pty.IPtyConnection).Assembly.Location)
                .Where(path => !string.Equals(path, selfLocation, StringComparison.OrdinalIgnoreCase) && IsManagedAssembly(path))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            _catalog = new HostAssemblyCatalog(hostPaths);
        }

        public ModManager CreateManager() =>
            new(
                _services,
                new ModManagerOptions
                {
                    StateFilePath = Path.Combine(Root, "state", ModStateStore.DefaultFileName),
                    PackageStoreDirectory = Path.Combine(Root, "cache", "packages"),
                    DataDirectory = Path.Combine(Root, "data"),
                    StagingDirectory = Path.Combine(Root, "cache", "staging"),
                    HttpCacheDirectory = Path.Combine(Root, "cache", "http"),
                    HostEnvironment = _host,
                    HostAssemblyCatalog = _catalog,
                    OfficialSourceUrl = string.Empty,
                    OfficialSourceMirrors = string.Empty,
                    OfficialSourcePublicKey = string.Empty,
                    BootStabilizationDelay = TimeSpan.Zero,
                    EngineOptions = new ModEngineOptions
                    {
                        CollectionAttempts = 20,
                        CollectionDelay = TimeSpan.FromMilliseconds(25)
                    }
                });

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }

        private static bool IsManagedAssembly(string path)
        {
            try
            {
                AssemblyName.GetAssemblyName(path);
                return true;
            }
            catch (BadImageFormatException)
            {
                return false;
            }
        }
    }
}
