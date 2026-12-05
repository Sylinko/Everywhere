using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Core.Tests.Configuration;
using Everywhere.I18N;
using Everywhere.Views;
using Everywhere.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Modding;

/// <summary>
/// Exercises web search provider registration, validation guards, UI dynamic binding detach,
/// collectible unload, in-flight draining, and legacy settings preservation.
/// </summary>
[NonParallelizable]
public sealed class WebSearchProviderRegistrationTests
{
    [AvaloniaTest]
    public async Task RegisterProvider_UpdatesAvailableProvidersAndPreservesSelectedIdAcrossUnloadAndReload()
    {
        var services = new ServiceCollection()
            .AddSingleton<Settings>()
            .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
            .BuildServiceProvider();

        var settings = services.GetRequiredService<Settings>();
        var registry = services.GetRequiredService<IWebSearchEngineRegistry>();
        var searchSettings = settings.Plugin.WebSearchEngine;
        using var selection = new WebSearchEngineSelection(searchSettings, registry);
        var quickControl = new WebSearchEngineQuickSettingsControl(selection);
        var selectionItem = selection.SettingsItems
            .OfType<SettingsGroupItem>()
            .SelectMany(static group => group.Children ?? [])
            .OfType<SettingsSelectionItem>()
            .Single();

        Assert.That(selection.AvailableProviders, Has.Count.EqualTo(6));
        Assert.That(searchSettings.Providers.ContainsKey("Google"), Is.False);

        var modProvider = new TestWebSearchEngineProvider("CustomMod", null);
        var registration = registry.RegisterProvider(modProvider);
        await DrainUiAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.TryGetProvider("custommod"), Is.SameAs(modProvider));
            Assert.That(selection.AvailableProviders.Any(static p => p.Id == "CustomMod"), Is.True);
            Assert.That(selectionItem.ItemsSource.Any(item => Equals(item.Value, modProvider)), Is.True);
            Assert.That(quickControl.ItemsSource?.Cast<IWebSearchEngineProvider>().Any(static p => p.Id == "CustomMod"), Is.True);
        }

        // Simulate selecting the mod provider through SettingsSelectionItem / ComboBox binding.
        selectionItem.SelectedItem = selectionItem.ItemsSource.Single(static item => Equals((item.Value as IWebSearchEngineProvider)?.Id, "CustomMod"));
        await DrainUiAsync();
        Assert.That(searchSettings.SelectedProviderId, Is.EqualTo("CustomMod"));
        Assert.That(selection.SelectedProvider, Is.SameAs(modProvider));

        // Unloading must detach the provider while preserving SelectedProviderId.
        await registration.DisposeAsync();
        await DrainUiAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(searchSettings.SelectedProviderId, Is.EqualTo("CustomMod"));
            Assert.That(selection.SelectedProvider, Is.Null);
            Assert.That(quickControl.SelectedItem, Is.Null);
            Assert.That(selectionItem.SelectedItem, Is.Null);
            Assert.That(selectionItem.ItemsSource.Any(static item => (item.Value as IWebSearchEngineProvider)?.Id == "CustomMod"), Is.False);
        }

        // Re-registering restores SelectedProvider automatically.
        var reloadedProvider = new TestWebSearchEngineProvider("CustomMod", null);
        await using var reloadedRegistration = registry.RegisterProvider(reloadedProvider);
        await DrainUiAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(searchSettings.SelectedProviderId, Is.EqualTo("CustomMod"));
            Assert.That(selection.SelectedProvider, Is.SameAs(reloadedProvider));
            Assert.That(quickControl.SelectedItem, Is.SameAs(reloadedProvider));
        }

        GC.KeepAlive(quickControl);
        GC.KeepAlive(selectionItem);
    }

    [Test]
    public void RegisterProvider_EnforcesReservedAndDuplicateIdGuards()
    {
        var services = new ServiceCollection()
            .AddSingleton<Settings>()
            .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
            .BuildServiceProvider();
        var registry = services.GetRequiredService<IWebSearchEngineRegistry>();

        Assert.Throws<ArgumentException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider("", null)));
        Assert.Throws<ArgumentException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider("   ", null)));
        Assert.Throws<ArgumentException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider(" Foo ", null)));
        Assert.Throws<InvalidOperationException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider("official", null)));
        Assert.Throws<InvalidOperationException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider("tavily", null)));

        var first = registry.RegisterProvider(new TestWebSearchEngineProvider("Alpha", null));
        try
        {
            Assert.Throws<InvalidOperationException>(() => registry.RegisterProvider(new TestWebSearchEngineProvider("alpha", null)));
        }
        finally
        {
            first.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    [Test]
    public async Task RegisterProvider_DisposeDuringInFlightSearch_BlocksNewConnectorsAndDrainsActiveCall()
    {
        var settings = new Settings(new ServiceCollection().BuildServiceProvider());
        var registry = new WebSearchEngineRegistry(settings);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new BlockingWebSearchEngineProvider("Blocking", entered, release);
        var registration = registry.RegisterProvider(provider);
        var factory = Substitute.For<IHttpClientFactory>();

        var connector = registry.TryCreateConnector("Blocking", factory);
        Assert.That(connector, Is.Not.Null);

        var searchTask = Task.Run(async () =>
        {
            using (connector)
            {
                return await connector!.SearchAsync("query", 5);
            }
        });

        await entered.Task;

        var retirement = registration.DisposeAsync().AsTask();
        Assert.That(retirement.IsCompleted, Is.False);
        Assert.That(registry.TryCreateConnector("Blocking", factory), Is.Null);
        Assert.That(registry.TryGetProvider("Blocking"), Is.Null);

        release.TrySetResult();
        var results = await searchTask;
        await retirement;

        Assert.That(results.Single().Name, Is.EqualTo("BlockingResult"));
    }

    [AvaloniaTest]
    public async Task RegisterProvider_CollectibleAssembly_UnloadsCleanlyAfterUiDetach()
    {
        var services = new ServiceCollection()
            .AddSingleton<Settings>()
            .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
            .BuildServiceProvider();
        var settings = services.GetRequiredService<Settings>();
        var registry = services.GetRequiredService<IWebSearchEngineRegistry>();
        var searchSettings = settings.Plugin.WebSearchEngine;
        using var selection = new WebSearchEngineSelection(searchSettings, registry);

        var hostControl = new SettingsItemsControl { ItemsSource = selection.SettingsItems };
        var window = new SettingsEditorTestWindow(hostControl);
        window.Show();
        var quickControl = new WebSearchEngineQuickSettingsControl(selection);
        await DrainUiAsync();

        var alcWeakRef = await ExerciseCollectibleProviderAsync(registry, searchSettings, selection);
        await DrainUiAsync();

        for (var i = 0; i < 12 && alcWeakRef.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await DrainUiAsync();
        }

        window.Close();
        Assert.That(alcWeakRef.IsAlive, Is.False, "Host registry or UI bindings retained collectible web search provider references.");
        GC.KeepAlive(quickControl);
    }

    [Test]
    public async Task FindAndRemoveApiKey_IncludesActiveModProviders()
    {
        var services = new ServiceCollection()
            .AddSingleton<Settings>()
            .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
            .BuildServiceProvider();
        var settings = services.GetRequiredService<Settings>();
        var registry = services.GetRequiredService<IWebSearchEngineRegistry>();
        using var secretScope = new SecretStoreScope();

        var key = new ApiKey { Name = "Custom Search Key" };
        settings.Model.ApiKeys.Add(key);
        var modProvider = new TestApiKeyProvider("CustomApiKeyProvider", settings.Plugin.WebSearchEngine.ApiKeys)
        {
            ApiKey = key.Id
        };
        await using var registration = registry.RegisterProvider(modProvider);

        var references = settings.FindApiKeyReferences(settings.Model.ApiKeys, key);
        Assert.That(references.Select(static r => r.NameKey.ToString()), Is.EquivalentTo(["CustomApiKeyProvider"]));
        Assert.That(references[0].Icon, Is.Not.Null);

        await settings.RemoveApiKeyAsync(settings.Model.ApiKeys, key, clearReferences: true);
        Assert.That(modProvider.ApiKey, Is.EqualTo(Guid.Empty));
        Assert.That(settings.FindApiKeyUses(key.Id), Is.Empty);
    }

    [Test]
    public async Task SettingsEngine_WithLegacyAndUnknownProviderIds_PreservesUnknownKeysAndSelectedProviderId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"everywhere-websearch-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settingsPath = Path.Combine(tempRoot, "settings.json");
            await File.WriteAllTextAsync(
                settingsPath,
                """
                {
                  "Version": "0.9.0",
                  "Plugin": {
                    "WebSearchEngine": {
                      "SelectedProviderId": "Keenable",
                      "Providers": {
                        "Tavily": { "EndPoint": "https://custom-tavily.example/search" },
                        "Keenable": { "EndPoint": "https://custom-keenable.example/search" }
                      }
                    }
                  }
                }
                """);

            var services = new ServiceCollection()
                .AddSingleton<Settings>()
                .AddSingleton<IWebSearchEngineRegistry, WebSearchEngineRegistry>()
                .BuildServiceProvider();
            var settings = services.GetRequiredService<Settings>();
            using var initializer = new SettingsInitializer(settings, settingsPath, services, NullLoggerFactory.Instance);
            await ((IAsyncInitializer)initializer).InitializeAsync(CancellationToken.None);

            Assert.That(settings.Plugin.WebSearchEngine.SelectedProviderId, Is.EqualTo("Keenable"));
            Assert.That(
                ((ApiKeyWebSearchEngineProvider)settings.Plugin.WebSearchEngine.Providers[WebSearchEngineProviderIds.Tavily]).EndPoint,
                Is.EqualTo("https://custom-tavily.example/search"));

            var snapshot = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath))?.AsObject();
            var providersNode = snapshot?["Plugin"]?["WebSearchEngine"]?["Providers"]?.AsObject();
            Assert.That(providersNode?["Keenable"]?["EndPoint"]?.GetValue<string>(), Is.EqualTo("https://custom-keenable.example/search"));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ExerciseCollectibleProviderAsync(
        IWebSearchEngineRegistry registry,
        WebSearchEngineSettings searchSettings,
        WebSearchEngineSelection selection)
    {
        var alc = new CollectibleAssemblyLoadContext();
        var assembly = alc.LoadFromAssemblyPath(typeof(WebSearchProviderRegistrationTests).Assembly.Location);
        var providerType = assembly.GetType(typeof(CollectibleProvider).FullName!)!;
        var provider = (IWebSearchEngineProvider)Activator.CreateInstance(providerType)!;

        var registration = registry.RegisterProvider(provider);
        searchSettings.SelectedProviderId = "CollectibleSearch";
        await DrainUiAsync();
        Assert.That(selection.SelectedProvider, Is.Not.Null);

        var factory = Substitute.For<IHttpClientFactory>();
        using (var connector = registry.TryCreateConnector("CollectibleSearch", factory))
        {
            Assert.That(connector, Is.Not.Null);
            var results = await connector!.SearchAsync("test", 3);
            Assert.That(results.Single().Name, Is.EqualTo("CollectibleResult"));
        }

        await registration.DisposeAsync();
        await DrainUiAsync();
        Assert.That(selection.SelectedProvider, Is.Null);

        var weakRef = new WeakReference(alc, trackResurrection: true);
        alc.Unload();
        return weakRef;
    }

    private static Task DrainUiAsync() => Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background).GetTask();

    private sealed class CollectibleAssemblyLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    public sealed class CollectibleProvider : IWebSearchEngineProvider
    {
        public string Id => "CollectibleSearch";
        public IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey("Collectible Search");
        public string? IconUrl => null;
        public string? DocumentsUrl => "https://example.invalid/collectible";
        public SettingsItems SettingsItems { get; } = [];
        public bool Validate() => true;
        public IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) => new StaticConnector("CollectibleResult");
    }

    private sealed class TestWebSearchEngineProvider(string id, string? iconUrl) : IWebSearchEngineProvider
    {
        public string Id => id;
        public IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey(id);
        public string? IconUrl => iconUrl;
        public string? DocumentsUrl => "https://example.invalid/docs";
        public SettingsItems SettingsItems { get; } = [];
        public bool Validate() => true;
        public IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) => new StaticConnector(id);
    }

    public sealed class TestApiKeyProvider(string id, ObservableCollection<ApiKey> apiKeys)
        : ApiKeyWebSearchEngineProvider(id, new DirectLocaleKey(id), null, null, "https://example.invalid/search", apiKeys)
    {
        public override IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) => new StaticConnector(Id);
    }

    private sealed class BlockingWebSearchEngineProvider(
        string id,
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) : IWebSearchEngineProvider
    {
        public string Id => id;
        public IDynamicLocaleKey HeaderKey { get; } = new DirectLocaleKey(id);
        public string? IconUrl => null;
        public string? DocumentsUrl => null;
        public SettingsItems SettingsItems { get; } = [];
        public bool Validate() => true;
        public IWebSearchEngineConnector CreateConnector(IHttpClientFactory httpClientFactory) => new BlockingConnector(entered, release);
    }

    private sealed class BlockingConnector(
        TaskCompletionSource entered,
        TaskCompletionSource release
    ) : IWebSearchEngineConnector
    {
        public async Task<IEnumerable<WebSearchResult>> SearchAsync(
            string query,
            int count,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return [new WebSearchResult("Snippet") { Name = "BlockingResult", Link = "https://example.invalid" }];
        }

        public void Dispose() { }
    }

    private sealed class StaticConnector(string name) : IWebSearchEngineConnector
    {
        public Task<IEnumerable<WebSearchResult>> SearchAsync(
            string query,
            int count,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IEnumerable<WebSearchResult>>([new WebSearchResult("Body") { Name = name, Link = "https://example.invalid" }]);

        public void Dispose() { }
    }
}
