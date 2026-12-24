using System.Net;
using System.Net.Http.Headers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml.Styling;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.I18N;
using Everywhere.Views;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.AI;

public class CloudPresetCatalogTests
{
    private const string CloudCatalogJson = """
    {
      "version": 1,
      "generated_at": "2026-12-23",
      "providers": {
        "a6api": {
          "id": "a6api",
          "catalog_source": "cloud",
          "name": "A6API",
          "api": "https://cdn.a6api.example/v1",
          "website_url": "https://a6api.example/ref/abc",
          "api_key_url": "https://a6api.example/keys",
          "doc": "https://a6api.example/docs",
          "schema": "OpenAI",
          "badge": { "en": "Sponsor", "zh-Hans": "赞助商" },
          "models": {
            "claude-sonnet-5-6": {
              "id": "claude-sonnet-5-6",
              "name": "Claude Sonnet 5.6",
              "tool_call": true,
              "modalities": { "input": ["text", "image", "pdf"], "output": ["text"] },
              "limit": { "context": 1000000, "output": 128000 },
              "schema": "Anthropic",
              "is_default": true
            },
            "gpt-6.3-astra": {
              "id": "gpt-6.3-astra",
              "name": "GPT-6.3 Astra",
              "tool_call": true,
              "modalities": { "input": ["text", "image"], "output": ["text"] },
              "limit": { "context": 1050000, "output": 128000 },
              "schema": "OpenAIResponses",
              "api": "https://responses.a6api.example/v1"
            },
            "deepseek-v4.1-flash": {
              "id": "deepseek-v4.1-flash",
              "name": "DeepSeek V4.1 Flash",
              "tool_call": true,
              "modalities": { "input": ["text"], "output": ["text"] },
              "limit": { "context": 1048576, "output": 393216 },
              "openai_reasoning_toggle_format": "ThinkingType",
              "specializations": ["TitleGeneration"],
              "client_version": "[1.0.0, 99.0.0)"
            },
            "future-protocol-model": {
              "id": "future-protocol-model",
              "name": "Future Protocol Model",
              "tool_call": true,
              "modalities": { "input": ["text"], "output": ["text"] },
              "limit": { "context": 128000, "output": 8192 },
              "schema": "FutureProtocolV9"
            },
            "future-client-model": {
              "id": "future-client-model",
              "name": "Future Client Model",
              "tool_call": true,
              "modalities": { "input": ["text"], "output": ["text"] },
              "limit": { "context": 128000, "output": 8192 },
              "client_version": "99.0.0"
            },
            "bad-endpoint-model": {
              "id": "bad-endpoint-model",
              "name": "Bad Endpoint Model",
              "tool_call": true,
              "modalities": { "input": ["text"], "output": ["text"] },
              "limit": { "context": 128000, "output": 8192 },
              "api": "https://[::ffff:127.0.0.1]/v1"
            }
          }
        },
        "openai": {
          "id": "openai",
          "catalog_source": "models_dev",
          "api": "https://edge.openai.example/v1",
          "doc": "http://insecure.example/docs"
        },
        "mistral": {
          "id": "mistral",
          "hidden": true
        },
        "future-provider": {
          "id": "future-provider",
          "catalog_source": "cloud",
          "name": "Future Provider",
          "api": "https://future.example/v1",
          "schema": "OpenAI",
          "client_version": "99.0.0"
        },
        "new-relay": {
          "id": "new-relay",
          "catalog_source": "cloud",
          "name": { "en": "New Relay", "zh-Hans": "新中转站" },
          "api": "https://relay.example/v1",
          "website_url": "https://relay.example",
          "schema": "OpenAI",
          "models": {
            "relay-model": {
              "id": "relay-model",
              "name": "Relay Model",
              "tool_call": true,
              "modalities": { "input": ["text"], "output": ["text"] },
              "limit": { "context": 128000, "output": 8192 }
            }
          }
        }
      }
    }
    """;

    [AvaloniaTest]
    public async Task CompositeProvider_WhenCloudAndModelsDevMerge_AppliesOverridesAndForwardCompatibilityGates()
    {
        var modelsDevCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var cloudCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var modelsDevHandler = new DelegateHandler((_, _) => Task.FromResult(Response(
            """{"openai":{"models":{"gpt-5.4":{"id":"gpt-5.4","name":"GPT-5.4","tool_call":true,"modalities":{"input":["text"],"output":["text"]},"limit":{"context":1000000,"output":128000}}}}}""")));
        using var cloudHandler = new DelegateHandler((_, _) => Task.FromResult(Response(CloudCatalogJson)));

        using var modelsDevSource = new ModelsDevPresetModelProvider(
            new ClientFactory(modelsDevHandler),
            NullLogger<ModelsDevPresetModelProvider>.Instance);
        // Redirect cache path via reflection so the test leaves user cache untouched.
        var modelsDevCacheField = typeof(ModelCatalogProvider<Dictionary<string, ModelsDevProvider>, ModelsDevPresetModelProvider.PreparedCatalog>)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(static field => typeof(IModelCatalogCacheStore<Dictionary<string, ModelsDevProvider>>).IsAssignableFrom(field.FieldType));
        modelsDevCacheField.SetValue(modelsDevSource, new ModelsDevCatalogCacheStore(modelsDevCache, 32 * 1024 * 1024));

        var cloudBaseUri = new Uri("https://everywhere-cloud.sylinko.com");
        using var cloudSource = new CloudPresetModelCatalogSource(
            new ClientFactory(cloudHandler, cloudBaseUri),
            NullLogger<CloudPresetModelCatalogSource>.Instance,
            cloudBaseUri,
            cloudCache,
            new SemanticVersion(1));

        using var composite = new CompositePresetModelProvider([modelsDevSource, cloudSource]);
        try
        {
            await composite.RefreshAsync();

            var a6 = composite.Catalog.GetProvider("a6api");
            var openAi = composite.Catalog.GetProvider("openai");
            var newRelay = composite.Catalog.GetProvider("new-relay");

            using (Assert.EnterMultipleScope())
            {
                // Cloud-managed provider is never wiped by models.dev missing entry.
                Assert.That(a6, Is.Not.Null);
                Assert.That(a6!.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Available));
                Assert.That(a6.Provider.Endpoint, Is.EqualTo("https://cdn.a6api.example/v1"));
                Assert.That(a6.Provider.OfficialWebsiteUrl, Is.EqualTo("https://a6api.example/ref/abc"));
                Assert.That(a6.Provider.DocumentationUrl, Is.EqualTo("https://a6api.example/docs"));
                Assert.That(a6.Provider.BadgeKey?.ToString(), Is.Not.Empty);

                Assert.That(a6.Definitions.Select(static d => d.ModelId),
                    Is.EquivalentTo(["claude-sonnet-5-6", "gpt-6.3-astra", "deepseek-v4.1-flash"]));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "claude-sonnet-5-6").Schema, Is.EqualTo(ModelProviderSchema.Anthropic));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "claude-sonnet-5-6").Endpoint, Is.EqualTo("https://cdn.a6api.example/v1"));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "gpt-6.3-astra").Schema, Is.EqualTo(ModelProviderSchema.OpenAIResponses));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "gpt-6.3-astra").Endpoint, Is.EqualTo("https://responses.a6api.example/v1"));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "deepseek-v4.1-flash").Schema, Is.EqualTo(ModelProviderSchema.OpenAI));
                Assert.That(a6.Definitions.Single(static d => d.ModelId == "deepseek-v4.1-flash").OpenAIReasoningToggleFormat,
                    Is.EqualTo(OpenAIReasoningToggleFormat.ThinkingType));

                // First-party cloud may update built-in HTTPS endpoint, while non-HTTPS URLs are still rejected.
                Assert.That(openAi, Is.Not.Null);
                Assert.That(openAi!.Provider.Endpoint, Is.EqualTo("https://edge.openai.example/v1"));
                Assert.That(openAi.Provider.DocumentationUrl, Is.EqualTo("https://developers.openai.com/api/docs/models"));

                // hidden: true removes built-in provider; future client_version provider is skipped.
                Assert.That(composite.Catalog.GetProvider("mistral"), Is.Null);
                Assert.That(composite.Catalog.Providers.Any(static p => p.Id == "mistral"), Is.False);
                Assert.That(composite.Catalog.GetProvider("future-provider"), Is.Null);

                // New cloud-only provider is appended dynamically.
                Assert.That(newRelay, Is.Not.Null);
                Assert.That(newRelay!.Definitions.Single().ModelId, Is.EqualTo("relay-model"));
            }
        }
        finally
        {
            if (File.Exists(modelsDevCache)) File.Delete(modelsDevCache);
            if (File.Exists(cloudCache)) File.Delete(cloudCache);
        }
    }

    [AvaloniaTest]
    public async Task CompositeProvider_WhenCloudCacheIsUnvalidatedOrAllModelsFailMapping_PreservesUnknownStatusAndFallback()
    {
        var cloudCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var cloudBaseUri = new Uri("https://everywhere-cloud.sylinko.com");
        try
        {
            // Seed disk cache via a validated fetch, then reload it without revalidation.
            using (var seedHandler = new DelegateHandler((_, _) => Task.FromResult(Response(CloudCatalogJson))))
            using (var seedSource = new CloudPresetModelCatalogSource(
                new ClientFactory(seedHandler, cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                cloudCache,
                new SemanticVersion(1)))
            {
                await seedSource.RefreshAsync();
            }

            using var restoredSource = new CloudPresetModelCatalogSource(
                new ClientFactory(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))), cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                cloudCache,
                new SemanticVersion(1));
            var validatedModelsDev = new StaticValidatedModelsDevSource();
            using var compositeFromCache = new CompositePresetModelProvider([validatedModelsDev, restoredSource]);
            await restoredSource.RestoreCacheAsync();

            var cachedA6 = compositeFromCache.Catalog.GetProvider("a6api");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cachedA6, Is.Not.Null);
                Assert.That(cachedA6!.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unknown));
                Assert.That(cachedA6.SourceModelIds, Is.Empty);
            }

            // A non-empty cloud model map whose entries all fail mapping must retain built-in fallback models.
            const string allMalformedJson = """
            {
              "version": 1,
              "providers": {
                "a6api": {
                  "id": "a6api",
                  "catalog_source": "cloud",
                  "models": {
                    "broken": {
                      "id": "broken",
                      "modalities": { "input": ["text"], "output": ["text"] },
                      "limit": { "context": 0, "output": 4096 }
                    }
                  }
                }
              }
            }
            """;
            using var malformedHandler = new DelegateHandler((_, _) => Task.FromResult(Response(allMalformedJson)));
            using var malformedSource = new CloudPresetModelCatalogSource(
                new ClientFactory(malformedHandler, cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"),
                new SemanticVersion(1));
            using var compositeMalformed = new CompositePresetModelProvider([malformedSource]);
            await malformedSource.RefreshAsync();

            var malformedA6 = compositeMalformed.Catalog.GetProvider("a6api");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(malformedA6, Is.Not.Null);
                Assert.That(malformedA6!.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unmappable));
                Assert.That(malformedA6.Definitions, Is.Not.Empty);
                Assert.That(malformedA6.SourceModelIds, Does.Contain("broken"));
            }
        }
        finally
        {
            if (File.Exists(cloudCache)) File.Delete(cloudCache);
        }
    }

    [AvaloniaTest]
    public void AssistantCatalog_AndDynamicUrls_ApplyPerModelOverridesAndRefreshLinks()
    {
        var baseA6 = PresetModelTemplates.Providers.Single(static p => p.Id == "a6api");
        var initialCatalog = new PresetModelCatalog(
            [ModelsDevPresetModelProvider.CreateInitialProviderCatalog(baseA6)],
            isValidated: false);

        var presetProvider = Substitute.For<IPresetModelProvider>();
        var currentCatalog = initialCatalog;
        // ReSharper disable once AccessToModifiedClosure -- NSubstitute returns the swapped catalog snapshot dynamically.
        presetProvider.Catalog.Returns(_ => currentCatalog);
        var officialProvider = Substitute.For<IOfficialModelProvider>();
        officialProvider.Catalog.Returns(OfficialModelCatalog.Empty);
        var authRegistry = new AuthenticationProviderRegistry();
        var assistantCatalog = new AssistantCatalog(presetProvider, officialProvider, authRegistry);

        var config = new PresetAssistantConfiguration();
        assistantCatalog.ApplyPresetProvider(config, baseA6);

        using (Assert.EnterMultipleScope())
        {
            // Default offline A6API model is claude-sonnet-5-6 on Anthropic schema.
            Assert.That(config.ModelId, Is.EqualTo("claude-sonnet-5-6"));
            Assert.That(config.Schema, Is.EqualTo(ModelProviderSchema.Anthropic));
            Assert.That(config.Endpoint, Is.EqualTo("https://api-a6api.asia/v1"));
            Assert.That(config.ProviderWebsiteUrl, Is.EqualTo("https://a6api.ai/?auth=register&aff=SkE5"));
            Assert.That(config.ProviderDocumentationUrl, Is.EqualTo("https://a6api.cc/#/docs"));
        }

        var settingsItems = FlattenSettingsItems(config.SettingsItems);
        var providerItem = settingsItems.Single(static item =>
            item.HeaderKey is DynamicLocaleKey { Key: Everywhere.Core.I18N.LocaleKey.CustomAssistant_ModelProviderTemplate_Header });
        var modelItem = settingsItems.Single(static item =>
            item.HeaderKey is DynamicLocaleKey { Key: Everywhere.Core.I18N.LocaleKey.CustomAssistant_ModelDefinitionTemplate_Header });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(providerItem.DocumentUrl, Is.EqualTo("https://a6api.ai/?auth=register&aff=SkE5"));
            Assert.That(modelItem.DocumentUrl, Is.EqualTo("https://a6api.cc/#/docs"));
        }

        // Selecting GPT-6 switches schema to OpenAIResponses; specialized DeepSeek switches back to OpenAI.
        var selection = assistantCatalog.Resolve(config);
        config.Apply(selection.Items.Single(static i => i.ModelId == "gpt-6.3-astra"));
        var titleModel = assistantCatalog.ResolveSpecializedModel(config, ModelSpecializations.TitleGeneration);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.Schema, Is.EqualTo(ModelProviderSchema.OpenAIResponses));
            Assert.That(titleModel.Model?.ModelId, Is.EqualTo("deepseek-v4.1-flash"));
            Assert.That(titleModel.Schema, Is.EqualTo(ModelProviderSchema.OpenAI));
        }

        // Cloud refresh updating website/endpoint propagates on Synchronize.
        var updatedA6 = baseA6 with
        {
            Endpoint = "https://edge.a6api.example/v1",
            OfficialWebsiteUrl = "https://a6api.example/?ref=ever",
            ApiKeyUrl = "https://a6api.example/keys",
            DocumentationUrl = "https://a6api.example/docs"
        };
        currentCatalog = new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                updatedA6,
                ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                [
                    KeyValuePair.Create(
                        "gpt-6.3-astra",
                        new PresetModelDefinition(
                            baseA6.ModelDefinitions.Single(static m => m.ModelId == "gpt-6.3-astra"),
                            ModelProviderSchema.OpenAIResponses,
                            "https://edge.a6api.example/v1"))
                ]),
                PresetModelSourceStatus.Available,
                new HashSet<string>(["gpt-6.3-astra"]))],
            isValidated: true);

        Assert.That(assistantCatalog.Synchronize(config), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.Endpoint, Is.EqualTo("https://edge.a6api.example/v1"));
            Assert.That(config.ProviderWebsiteUrl, Is.EqualTo("https://a6api.example/?ref=ever"));
            Assert.That(config.ProviderApiKeyUrl, Is.EqualTo("https://a6api.example/keys"));
            Assert.That(config.ProviderDocumentationUrl, Is.EqualTo("https://a6api.example/docs"));
            Assert.That(providerItem.DocumentUrl, Is.EqualTo("https://a6api.example/?ref=ever"));
            Assert.That(providerItem.DocumentTextKey, Is.EqualTo(new DynamicLocaleKey(Everywhere.Core.I18N.LocaleKey.Common_OfficialWebsite)));
            Assert.That(modelItem.DocumentUrl, Is.EqualTo("https://a6api.example/docs"));
            Assert.That(modelItem.DocumentTextKey, Is.Null);
        }
    }

    [Test]
    public async Task CloudCatalogSource_ApiKeyUrl_SanitizesAndMergesWithFallback()
    {
        var tempDir = Directory.CreateTempSubdirectory("ew-cloud-apikeyurl-");
        try
        {
            var source = new CloudPresetModelCatalogSource(
                new ClientFactory(new DelegateHandler((_, _) => Task.FromResult(Response(CloudCatalogJson))), new Uri("https://cloud.example/")),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                new Uri("https://cloud.example/"),
                Path.Combine(tempDir.FullName, "cache.json"),
                new SemanticVersion(1, 0, 0));
            using var composite = new CompositePresetModelProvider(
                [new StaticValidatedModelsDevSource(), source],
                NullLogger<CompositePresetModelProvider>.Instance);

            await source.RefreshAsync();

            var a6Api = composite.Catalog.GetProviderTemplate("a6api");
            var newRelay = composite.Catalog.GetProviderTemplate("new-relay");
            var config = new PresetAssistantConfiguration { ProviderId = "new-relay" };
            config.CatalogProviderTemplate = newRelay;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(a6Api?.ApiKeyUrl, Is.EqualTo("https://a6api.example/keys"));
                Assert.That(newRelay?.ApiKeyUrl, Is.Null);
                Assert.That(config.ProviderApiKeyUrl, Is.EqualTo("https://relay.example"));
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [AvaloniaTest]
    public void ProviderSelector_WhenCatalogAddsProvider_UpdatesGroupsWhilePreservingSelection()
    {
        var openAi = PresetModelTemplates.Providers.Single(static p => p.Id == "openai");
        var added = new ModelProviderTemplate
        {
            Id = "sponsor-x",
            DisplayNameKey = new DirectLocaleKey("Sponsor X"),
            BadgeKey = new DirectLocaleKey("Sponsor"),
            CatalogSource = PresetModelCatalogSource.Cloud,
            Endpoint = "https://sponsor-x.example/v1",
            Schema = ModelProviderSchema.OpenAI,
            ModelDefinitions = []
        };

        var currentCatalog = new PresetModelCatalog(
            [ModelsDevPresetModelProvider.CreateInitialProviderCatalog(openAi)],
            isValidated: true);
        var provider = Substitute.For<IPresetModelProvider>();
        // ReSharper disable once AccessToModifiedClosure -- NSubstitute returns the swapped catalog snapshot dynamically.
        provider.Catalog.Returns(_ => currentCatalog);
        var official = Substitute.For<IOfficialModelProvider>();
        official.Catalog.Returns(OfficialModelCatalog.Empty);
        var assistantCatalog = new AssistantCatalog(provider, official, new AuthenticationProviderRegistry());
        var config = new PresetAssistantConfiguration { ProviderId = "openai" };

        var selector = new PresetModelProviderSelector(config, assistantCatalog);
        var window = new Window { Content = selector, Width = 480, Height = 160 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelProviderSelector.axaml")
        });

        try
        {
            window.Show();
            window.UpdateLayout();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.FilteredGroups.Select(static g => g.Group.GroupId), Is.EqualTo((string[])["openai"]));
                Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("openai"));
            }

            currentCatalog = new PresetModelCatalog(
                [
                    ModelsDevPresetModelProvider.CreateInitialProviderCatalog(openAi),
                    ModelsDevPresetModelProvider.CreateInitialProviderCatalog(added)
                ],
                isValidated: true);
            provider.CatalogChanged += Raise.Event<EventHandler>(provider, EventArgs.Empty);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.FilteredGroups.Select(static g => g.Group.GroupId), Is.EqualTo((string[])["openai", "sponsor-x"]));
                Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("openai"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static List<SettingsItem> FlattenSettingsItems(IEnumerable<SettingsItem> items)
    {
        var result = new List<SettingsItem>();
        foreach (var item in items)
        {
            result.Add(item);
            if (item is SettingsGroupItem { Children: { } children })
            {
                result.AddRange(FlattenSettingsItems(children));
            }
        }

        return result;
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json),
        Headers = { ETag = new EntityTagHeaderValue("\"v1\"") }
    };

    private sealed class StaticValidatedModelsDevSource : IPresetModelCatalogSource
    {
        public bool IsRefreshing => false;
        public PresetModelCatalogContribution Contribution { get; } = new(IsValidated: true);
        public event EventHandler? CatalogChanged { add { } remove { } }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshAsync(IExceptionHandler? exceptionHandler = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ClientFactory(HttpMessageHandler handler, Uri? baseAddress = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = baseAddress
        };
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
