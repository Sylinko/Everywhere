using System.ComponentModel;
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
using Everywhere.Core.Tests.Configuration;
using Everywhere.Harness;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Views;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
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

            // A non-empty cloud model map whose entries all fail mapping must retain built-in fallback models
            // while still applying accepted provider-level connection updates.
            const string allMalformedJson = """
            {
              "version": 1,
              "providers": {
                "a6api": {
                  "id": "a6api",
                  "catalog_source": "cloud",
                  "api": "https://rotated.a6api.example/v1",
                  "schema": "OpenAIResponses",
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
                Assert.That(
                    malformedA6.Definitions.Single(static d => d.ModelId == "gemini-4-hydrogen").Endpoint,
                    Is.EqualTo("https://rotated.a6api.example/v1"));
                Assert.That(
                    malformedA6.Definitions.Single(static d => d.ModelId == "gemini-4-hydrogen").Schema,
                    Is.EqualTo(ModelProviderSchema.OpenAIResponses));
                // Per-model overrides remain intact even when provider defaults rotate.
                Assert.That(
                    malformedA6.Definitions.Single(static d => d.ModelId == "claude-sonnet-5-6").Schema,
                    Is.EqualTo(ModelProviderSchema.Anthropic));
            }
        }
        finally
        {
            if (File.Exists(cloudCache)) File.Delete(cloudCache);
        }
    }

    [Test]
    public async Task CompositeProvider_WhenCloudUpdatesProviderDefaultsWithoutModels_RecomputesInheritedDefinitionsAndKeepsOverrides()
    {
        const string patchWithoutModelsJson = """
        {
          "version": 1,
          "providers": {
            "a6api": {
              "id": "a6api",
              "catalog_source": "cloud",
              "api": "https://edge.a6api.example/v1",
              "schema": "OpenAIResponses",
              "openai_reasoning_toggle_format": "EnableThinking"
            }
          }
        }
        """;
        var cloudBaseUri = new Uri("https://everywhere-cloud.sylinko.com");
        var cachePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            using var handler = new DelegateHandler((_, _) => Task.FromResult(Response(patchWithoutModelsJson)));
            using var source = new CloudPresetModelCatalogSource(
                new ClientFactory(handler, cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                cachePath,
                new SemanticVersion(1));
            using var composite = new CompositePresetModelProvider([source]);

            await source.RefreshAsync();

            var a6 = composite.Catalog.GetProvider("a6api")!;
            var gemini = a6.Definitions.Single(static d => d.ModelId == "gemini-4-hydrogen");
            var claude = a6.Definitions.Single(static d => d.ModelId == "claude-sonnet-5-6");
            var deepSeek = a6.Definitions.Single(static d => d.ModelId == "deepseek-v4.1-flash");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(gemini.Endpoint, Is.EqualTo("https://edge.a6api.example/v1"));
                Assert.That(gemini.Schema, Is.EqualTo(ModelProviderSchema.OpenAIResponses));
                Assert.That(gemini.OpenAIReasoningToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.EnableThinking));

                Assert.That(claude.Endpoint, Is.EqualTo("https://edge.a6api.example/v1"));
                Assert.That(claude.Schema, Is.EqualTo(ModelProviderSchema.Anthropic));

                Assert.That(deepSeek.OpenAIReasoningToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.ThinkingType));
            }
        }
        finally
        {
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
    }

    [Test]
    public async Task CompositeProvider_WhenCloudSpecifiesDefaultSpecializations_ClearsBuiltInFlagsWhileOmittedInheritsThem()
    {
        const string explicitDefaultJson = """
        {
          "version": 1,
          "providers": {
            "a6api": {
              "id": "a6api",
              "catalog_source": "cloud",
              "models": {
                "deepseek-v4.1-flash": {
                  "id": "deepseek-v4.1-flash",
                  "name": "DeepSeek V4.1 Flash",
                  "tool_call": true,
                  "modalities": { "input": ["text"], "output": ["text"] },
                  "limit": { "context": 1048576, "output": 393216 },
                  "specializations": ["Default"]
                }
              }
            }
          }
        }
        """;
        const string omittedSpecializationsJson = """
        {
          "version": 1,
          "providers": {
            "a6api": {
              "id": "a6api",
              "catalog_source": "cloud",
              "models": {
                "deepseek-v4.1-flash": {
                  "id": "deepseek-v4.1-flash",
                  "name": "DeepSeek V4.1 Flash",
                  "tool_call": true,
                  "modalities": { "input": ["text"], "output": ["text"] },
                  "limit": { "context": 1048576, "output": 393216 }
                }
              }
            }
          }
        }
        """;
        var cloudBaseUri = new Uri("https://everywhere-cloud.sylinko.com");
        var explicitCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var omittedCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            using var explicitHandler = new DelegateHandler((_, _) => Task.FromResult(Response(explicitDefaultJson)));
            using var explicitSource = new CloudPresetModelCatalogSource(
                new ClientFactory(explicitHandler, cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                explicitCache,
                new SemanticVersion(1));
            using var explicitComposite = new CompositePresetModelProvider([explicitSource]);
            await explicitSource.RefreshAsync();

            using var omittedHandler = new DelegateHandler((_, _) => Task.FromResult(Response(omittedSpecializationsJson)));
            using var omittedSource = new CloudPresetModelCatalogSource(
                new ClientFactory(omittedHandler, cloudBaseUri),
                NullLogger<CloudPresetModelCatalogSource>.Instance,
                cloudBaseUri,
                omittedCache,
                new SemanticVersion(1));
            using var omittedComposite = new CompositePresetModelProvider([omittedSource]);
            await omittedSource.RefreshAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    explicitComposite.Catalog.GetDefinitions("a6api").Single().Model.Specializations,
                    Is.EqualTo(ModelSpecializations.Default));
                Assert.That(
                    omittedComposite.Catalog.GetDefinitions("a6api").Single().Model.Specializations,
                    Is.EqualTo(ModelSpecializations.TitleGeneration | ModelSpecializations.ContextCompression));
            }
        }
        finally
        {
            if (File.Exists(explicitCache)) File.Delete(explicitCache);
            if (File.Exists(omittedCache)) File.Delete(omittedCache);
        }
    }

    [Test]
    public void CompositeProvider_WhenMultipleSourcesRefresh_SettlesIsRefreshingToFalse()
    {
        var sourceA = new ToggleableRefreshingSource();
        var sourceB = new ToggleableRefreshingSource();
        using var composite = new CompositePresetModelProvider([sourceA, sourceB]);

        sourceA.SetRefreshing(true);
        Assert.That(composite.IsRefreshing, Is.True);

        sourceB.SetRefreshing(true);
        Assert.That(composite.IsRefreshing, Is.True);

        sourceA.SetRefreshing(false);
        Assert.That(composite.IsRefreshing, Is.True);

        sourceB.SetRefreshing(false);
        Assert.That(composite.IsRefreshing, Is.False);
    }

    [Test]
    public async Task CompositeProvider_WhenModelsDevRestoresUnvalidatedCache_PublishesCachedModelsWithUnknownStatus()
    {
        var modelsDevCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            // Seed a valid models.dev cache file first.
            const string modelsDevJson =
                """{"openai":{"models":{"cached-gpt":{"id":"cached-gpt","name":"Cached GPT","tool_call":true,"modalities":{"input":["text"],"output":["text"]},"limit":{"context":200000,"output":32768}}}}}""";
            using (var seedHandler = new DelegateHandler((_, _) => Task.FromResult(Response(modelsDevJson))))
            using (var seedSource = new ModelsDevPresetModelProvider(
                new ClientFactory(seedHandler),
                NullLogger<ModelsDevPresetModelProvider>.Instance))
            {
                RedirectModelsDevCache(seedSource, modelsDevCache);
                await seedSource.RefreshAsync();
            }

            // Restore the cache without network revalidation and verify CompositePresetModelProvider publishes it.
            using var restoredSource = new ModelsDevPresetModelProvider(
                new ClientFactory(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))),
                NullLogger<ModelsDevPresetModelProvider>.Instance);
            RedirectModelsDevCache(restoredSource, modelsDevCache);
            using var composite = new CompositePresetModelProvider([restoredSource]);

            await restoredSource.RestoreCacheAsync();

            var openAi = composite.Catalog.GetProvider("openai");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(openAi, Is.Not.Null);
                Assert.That(openAi!.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unknown));
                Assert.That(openAi.Definitions.Select(static d => d.ModelId), Is.EqualTo((string[])["cached-gpt"]));
            }
        }
        finally
        {
            if (File.Exists(modelsDevCache)) File.Delete(modelsDevCache);
        }
    }

    [Test]
    public async Task AssistantCatalog_WhenSwitchingProviderFromExternalAuth_SelectsTargetDefaultWithoutOldAccountFilter()
    {
        var openAiSeed = PresetModelTemplates.FindSeed("openai")!;
        var a6Seed = PresetModelTemplates.FindSeed("a6api")!;
        var catalogSnapshot = new PresetModelCatalog(
            [
                ModelsDevPresetModelProvider.CreateInitialProviderCatalog(openAiSeed),
                ModelsDevPresetModelProvider.CreateInitialProviderCatalog(a6Seed)
            ],
            isValidated: true);
        var presetProvider = Substitute.For<IPresetModelProvider>();
        presetProvider.Catalog.Returns(catalogSnapshot);
        var officialProvider = Substitute.For<IOfficialModelProvider>();
        officialProvider.Catalog.Returns(OfficialModelCatalog.Empty);

        var authRegistry = new AuthenticationProviderRegistry();
        var context = Substitute.For<IModContext>();
        context.ModId.Returns("acme.oauth");
        context.Stopping.Returns(CancellationToken.None);
        var authProvider = Substitute.For<IAuthenticationProvider, IAccountModelCatalogProvider>();
        authProvider.Id.Returns("acme.oauth");
        var accountCatalog = (IAccountModelCatalogProvider)authProvider;
        accountCatalog.GetCatalog("acct_1").Returns(new AccountModelCatalogState(
            [new AccountModelCatalogEntry("account-only-model", "Account Only")],
            IsAuthoritative: true,
            IsSignInRequired: false));
        await using var registration = authRegistry.Register(context, authProvider);

        var assistantCatalog = new AssistantCatalog(presetProvider, officialProvider, authRegistry);
        var config = new PresetAssistantConfiguration
        {
            ProviderId = openAiSeed.Provider.Id,
            ModelId = "account-only-model",
            Authentication = new ExternalAuthentication
            {
                ProviderId = "acme.oauth",
                AccountId = "acct_1",
                AccountDisplayName = "Alice"
            }
        };

        assistantCatalog.ApplyPresetProvider(config, a6Seed.Provider);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.ProviderId, Is.EqualTo("a6api"));
            Assert.That(config.ModelId, Is.EqualTo("claude-sonnet-5-6"));
            Assert.That(config.Schema, Is.EqualTo(ModelProviderSchema.Anthropic));
            Assert.That(config.Authentication, Is.InstanceOf<ApiKeyAuthentication>());
            Assert.That(config.GetApiKeyId(), Is.EqualTo(Guid.Empty));
        }
    }

    [Test]
    public async Task CompositeProvider_WhenModelsDevBecomesUnmappableAfterValidRefresh_RetainsLastValidModels()
    {
        var modelsDevCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var cloudCache = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var cloudBaseUri = new Uri("https://everywhere-cloud.sylinko.com");
        var refreshIndex = 0;

        using var modelsDevHandler = new DelegateHandler((_, _) =>
        {
            var payload = Interlocked.Increment(ref refreshIndex) == 1
                ? """
                  {
                    "openai": { "models": { "live-only": { "id": "live-only", "name": "Live Only", "tool_call": true, "modalities": { "input": ["text"], "output": ["text"] }, "limit": { "context": 200000, "output": 32768 } } } },
                    "deepseek": { "models": { "ds-1": { "id": "ds-1", "name": "DS 1", "tool_call": true, "modalities": { "input": ["text"], "output": ["text"] }, "limit": { "context": 128000, "output": 8192 } } } }
                  }
                  """
                : """
                  {
                    "openai": { "models": null },
                    "deepseek": { "models": { "ds-1": { "id": "ds-1", "name": "DS 1", "tool_call": true, "modalities": { "input": ["text"], "output": ["text"] }, "limit": { "context": 128000, "output": 8192 } } } }
                  }
                  """;
            return Task.FromResult(Response(payload));
        });
        using var cloudHandler = new DelegateHandler((_, _) => Task.FromResult(Response(
            """{"version":1,"providers":{"openai":{"id":"openai","catalog_source":"models_dev","api":"https://edge.openai.example/v1"}}}""")));

        using var modelsDevSource = new ModelsDevPresetModelProvider(
            new ClientFactory(modelsDevHandler),
            NullLogger<ModelsDevPresetModelProvider>.Instance);
        RedirectModelsDevCache(modelsDevSource, modelsDevCache);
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
            await modelsDevSource.RefreshAsync();

            var openAi = composite.Catalog.GetProvider("openai");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(openAi, Is.Not.Null);
                Assert.That(openAi!.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unmappable));
                Assert.That(openAi.Definitions.Select(static d => d.ModelId), Is.EqualTo((string[])["live-only"]));
                Assert.That(openAi.Definitions.Single().Endpoint, Is.EqualTo("https://edge.openai.example/v1"));
            }
        }
        finally
        {
            if (File.Exists(modelsDevCache)) File.Delete(modelsDevCache);
            if (File.Exists(cloudCache)) File.Delete(cloudCache);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task OpenAIModelSession_WhenCloudExplicitlySetsAutoToggleFormat_DoesNotFallBackToStaticSeed()
    {
        using var secretScope = new SecretStoreScope();
        var keyId = Guid.CreateVersion7();
        secretScope.Store.GetSecret(ApiKey.ServiceName, keyId.ToString("N")).Returns("sk-deepseek-auto");

        var deepSeekSeed = PresetModelTemplates.FindSeed("deepseek")!;
        var updatedDeepSeek = deepSeekSeed.Provider with
        {
            DefaultConnection = deepSeekSeed.Provider.DefaultConnection with
            {
                OpenAIReasoningToggleFormat = OpenAIReasoningToggleFormat.Auto
            }
        };
        var model = deepSeekSeed.FallbackModels.Single(static m => m.ModelId == "deepseek-v4-flash") with
        {
            SupportsReasoningToggle = true
        };
        var catalogSnapshot = new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                updatedDeepSeek,
                ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                [
                    KeyValuePair.Create(
                        model.ModelId,
                        new PresetModelDefinition(model, updatedDeepSeek.DefaultConnection))
                ]),
                PresetModelSourceStatus.Available,
                new HashSet<string>([model.ModelId], StringComparer.Ordinal))],
            isValidated: true);

        var presetProvider = Substitute.For<IPresetModelProvider>();
        presetProvider.Catalog.Returns(catalogSnapshot);
        var officialProvider = Substitute.For<IOfficialModelProvider>();
        officialProvider.Catalog.Returns(OfficialModelCatalog.Empty);
        var authRegistry = new AuthenticationProviderRegistry();
        var assistantCatalog = new AssistantCatalog(presetProvider, officialProvider, authRegistry);

        var config = new PresetAssistantConfiguration
        {
            ProviderId = updatedDeepSeek.Id,
            ModelId = model.ModelId,
            Authentication = new ApiKeyAuthentication { ApiKeyId = keyId }
        };
        Assert.That(assistantCatalog.Synchronize(config), Is.True);
        Assert.That(config.DefaultOpenAIReasoningToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.Auto));

        string? capturedBody = null;
        using var handler = new DelegateHandler(async (request, token) =>
        {
            capturedBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"id":"1","object":"chat.completion","created":0,"model":"deepseek-v4-flash","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""")
            };
        });

        var factory = new ModelSessionFactory(
            new ClientFactory(handler),
            NullLoggerFactory.Instance,
            authRegistry,
            Substitute.For<IAuthenticationHttpHandlerFactory>());
        var assistant = new Assistant
        {
            Configuration = config,
            OpenAIOptions = { ReasoningToggle = ReasoningToggleState.Off }
        };

        using var session = factory.Create(assistant);
        var response = await session.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Text, Is.EqualTo("ok"));
            Assert.That(capturedBody, Is.Not.Null);
            Assert.That(capturedBody, Does.Not.Contain("\"thinking\""));
        }
    }

    [AvaloniaTest]
    public void AssistantCatalog_AndDynamicUrls_ApplyPerModelOverridesAndRefreshLinks()
    {
        var a6Seed = PresetModelTemplates.FindSeed("a6api")!;
        var baseA6 = a6Seed.Provider;
        var initialCatalog = new PresetModelCatalog(
            [ModelsDevPresetModelProvider.CreateInitialProviderCatalog(a6Seed)],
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

        // Selecting GPT-6 switches schema to OpenAIResponses; specialized DeepSeek uses OpenAI with ThinkingType.
        var selection = assistantCatalog.Resolve(config);
        config.Apply(selection.Items.Single(static i => i.ModelId == "gpt-6.3-astra"));
        var titleModel = assistantCatalog.ResolveSpecializedModel(config, ModelSpecializations.TitleGeneration);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.Schema, Is.EqualTo(ModelProviderSchema.OpenAIResponses));
            Assert.That(titleModel.Model?.ModelId, Is.EqualTo("deepseek-v4.1-flash"));
            Assert.That(titleModel.Schema, Is.EqualTo(ModelProviderSchema.OpenAI));
            Assert.That(titleModel.OpenAIReasoningToggleFormat, Is.EqualTo(OpenAIReasoningToggleFormat.ThinkingType));
        }

        // Cloud refresh updating website/endpoint propagates on Synchronize.
        var updatedA6 = baseA6 with
        {
            DefaultConnection = baseA6.DefaultConnection with { Endpoint = "https://edge.a6api.example/v1" },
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
                            a6Seed.FallbackModels.Single(static m => m.ModelId == "gpt-6.3-astra"),
                            new ModelConnectionProfile(ModelProviderSchema.OpenAIResponses, "https://edge.a6api.example/v1")))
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
    [NonParallelizable]
    public async Task HasAuthentication_AndModelSessionFactory_FollowSelectedModelSchemaForMixedProvider()
    {
        using var secretScope = new SecretStoreScope();
        var keyId = Guid.CreateVersion7();
        secretScope.Store.GetSecret(ApiKey.ServiceName, keyId.ToString("N")).Returns("sk-mixed-test");

        var mixedProvider = new PresetProvider
        {
            Id = "mixed-ollama",
            DisplayNameKey = new DirectLocaleKey("Mixed Ollama"),
            CatalogSource = PresetModelCatalogSource.Cloud,
            DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.Ollama, "https://mixed.example/v1")
        };
        var openAiModel = new ModelDefinitionTemplate
        {
            ModelId = "cloud-gpt",
            Name = "Cloud GPT",
            SupportsToolCall = true,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text,
            ContextLimit = 128_000,
            OutputLimit = 8_192
        };

        var config = new PresetAssistantConfiguration
        {
            ProviderId = mixedProvider.Id,
            CatalogProvider = mixedProvider,
            ModelId = openAiModel.ModelId,
            Endpoint = "https://mixed.example/v1",
            Schema = ModelProviderSchema.OpenAI,
            Authentication = new ApiKeyAuthentication { ApiKeyId = keyId }
        };

        using var authHandler = new DelegateHandler((request, _) =>
        {
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("sk-mixed-test"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"1","object":"chat.completion","created":0,"model":"cloud-gpt","choices":[{"index":0,"message":{"role":"assistant","content":"ok"},"finish_reason":"stop"}]}""")
            });
        });

        var factory = new ModelSessionFactory(
            new ClientFactory(authHandler),
            NullLoggerFactory.Instance,
            new AuthenticationProviderRegistry(),
            Substitute.For<IAuthenticationHttpHandlerFactory>());

        Assert.That(config.HasAuthentication, Is.True);
        using (var session = factory.Create(new Assistant { Configuration = config }))
        {
            var response = await session.ChatClient.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);
            Assert.That(response.Text, Is.EqualTo("ok"));
        }

        // Clearing ModelId falls back to provider default schema (Ollama), hiding auth again.
        config.ModelId = null;
        Assert.That(config.HasAuthentication, Is.False);
    }

    [AvaloniaTest]
    public async Task AssistantCatalogSynchronizer_WhenSwitchingMixedOpenAIAndOllamaModels_DoesNotRollBackSchemaOrAuthentication()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var settings = new Settings(services);
        var mixedProvider = new PresetProvider
        {
            Id = "mixed-provider",
            DisplayNameKey = new DirectLocaleKey("Mixed Provider"),
            CatalogSource = PresetModelCatalogSource.Cloud,
            DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://mixed.example/v1")
        };
        var openAiModel = new ModelDefinitionTemplate
        {
            ModelId = "openai-model",
            Name = "OpenAI Model",
            SupportsToolCall = true,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text,
            ContextLimit = 128_000,
            OutputLimit = 8_192
        };
        var ollamaModel = new ModelDefinitionTemplate
        {
            ModelId = "ollama-model",
            Name = "Ollama Model",
            SupportsToolCall = true,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text,
            ContextLimit = 128_000,
            OutputLimit = 8_192
        };
        var catalogSnapshot = new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                mixedProvider,
                ModelCatalogSnapshot<PresetModelDefinition, string>.Create(
                [
                    KeyValuePair.Create(
                        openAiModel.ModelId,
                        new PresetModelDefinition(openAiModel, mixedProvider.DefaultConnection)),
                    KeyValuePair.Create(
                        ollamaModel.ModelId,
                        new PresetModelDefinition(ollamaModel, new ModelConnectionProfile(ModelProviderSchema.Ollama, "https://ollama.example")))
                ]),
                PresetModelSourceStatus.Available,
                new HashSet<string>([openAiModel.ModelId, ollamaModel.ModelId], StringComparer.Ordinal))],
            isValidated: true);

        var presetSource = Substitute.For<IPresetModelProvider>();
        presetSource.Catalog.Returns(catalogSnapshot);
        var officialSource = Substitute.For<IOfficialModelProvider>();
        officialSource.Catalog.Returns(OfficialModelCatalog.Empty);
        var authRegistry = new AuthenticationProviderRegistry();
        var assistantCatalog = new AssistantCatalog(presetSource, officialSource, authRegistry);
        using var synchronizer = new AssistantCatalogSynchronizer(settings, assistantCatalog, presetSource, officialSource, authRegistry);

        var keyId = Guid.CreateVersion7();
        var config = new PresetAssistantConfiguration
        {
            ProviderId = mixedProvider.Id,
            ModelId = openAiModel.ModelId,
            Endpoint = mixedProvider.Endpoint,
            Schema = ModelProviderSchema.OpenAI,
            Authentication = new ApiKeyAuthentication { ApiKeyId = keyId }
        };
        var assistant = new CustomAssistant { Configuration = config };
        settings.Model.CustomAssistants.Add(assistant);
        await ((IAsyncInitializer)synchronizer).InitializeAsync(CancellationToken.None);

        var targetItem = assistantCatalog.Resolve(config).Items.Single(static i => i.ModelId == "ollama-model");
        config.Apply(targetItem);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(config.ModelId, Is.EqualTo("ollama-model"));
            Assert.That(config.Schema, Is.EqualTo(ModelProviderSchema.Ollama));
            Assert.That(config.Authentication, Is.InstanceOf<NoAuthentication>());
            Assert.That(config.HasAuthentication, Is.False);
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

            var a6Api = composite.Catalog.GetPresetProvider("a6api");
            var newRelay = composite.Catalog.GetPresetProvider("new-relay");
            var config = new PresetAssistantConfiguration { ProviderId = "new-relay" };
            config.CatalogProvider = newRelay;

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
    public void ProviderSelector_WhenCatalogUpdatesMetadataForExistingIds_RefreshesSelectedProviderAndVariantRow()
    {
        var openAiSeed = PresetModelTemplates.FindSeed("openai")!;
        var moonshotIntlSeed = PresetModelTemplates.FindSeed("moonshotai")!;
        var moonshotCnSeed = PresetModelTemplates.FindSeed("moonshotai-cn")!;
        var added = new PresetProvider
        {
            Id = "sponsor-x",
            DisplayNameKey = new DirectLocaleKey("Sponsor X"),
            BadgeKey = new DirectLocaleKey("Sponsor"),
            CatalogSource = PresetModelCatalogSource.Cloud,
            DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://sponsor-x.example/v1")
        };

        var currentCatalog = new PresetModelCatalog(
            [
                ModelsDevPresetModelProvider.CreateInitialProviderCatalog(openAiSeed),
                ModelsDevPresetModelProvider.CreateInitialProviderCatalog(moonshotIntlSeed),
                ModelsDevPresetModelProvider.CreateInitialProviderCatalog(moonshotCnSeed)
            ],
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
                Assert.That(selector.FilteredGroups.Select(static g => g.Group.GroupId), Is.EqualTo((string[])["openai", "moonshot"]));
                Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("openai"));
            }

            var updatedOpenAi = openAiSeed.Provider with { OfficialWebsiteUrl = "https://updated-openai.example" };
            var updatedMoonshotCn = moonshotCnSeed.Provider with { VariantDisplayNameKey = new DirectLocaleKey("China Updated") };

            currentCatalog = new PresetModelCatalog(
                [
                    ModelsDevPresetModelProvider.CreateInitialProviderCatalog(openAiSeed with { Provider = updatedOpenAi }),
                    ModelsDevPresetModelProvider.CreateInitialProviderCatalog(moonshotIntlSeed),
                    ModelsDevPresetModelProvider.CreateInitialProviderCatalog(moonshotCnSeed with { Provider = updatedMoonshotCn }),
                    ModelsDevPresetModelProvider.CreateEmptyProviderCatalog(added)
                ],
                isValidated: true);
            provider.CatalogChanged += Raise.Event<EventHandler>(provider, EventArgs.Empty);

            var moonshotVariant = selector.FilteredGroups
                .Single(static g => g.Group.GroupId == "moonshot")
                .Variants
                .Single(static v => v.Provider.Id == "moonshotai-cn");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(selector.FilteredGroups.Select(static g => g.Group.GroupId), Is.EqualTo((string[])["openai", "moonshot", "sponsor-x"]));
                Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("openai"));
                Assert.That(selector.SelectedProvider?.OfficialWebsiteUrl, Is.EqualTo("https://updated-openai.example"));
                Assert.That(moonshotVariant.Provider.VariantDisplayNameKey?.ToString(), Is.EqualTo("China Updated"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    private static void RedirectModelsDevCache(ModelsDevPresetModelProvider source, string cachePath)
    {
        var cacheField = typeof(ModelCatalogProvider<Dictionary<string, ModelsDevProvider>, ModelsDevPresetModelProvider.PreparedCatalog>)
            .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(static field => typeof(IModelCatalogCacheStore<Dictionary<string, ModelsDevProvider>>).IsAssignableFrom(field.FieldType));
        cacheField.SetValue(source, new ModelsDevCatalogCacheStore(cachePath, 32 * 1024 * 1024));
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
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RefreshAsync(IExceptionHandler? exceptionHandler = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ToggleableRefreshingSource : IPresetModelCatalogSource
    {
        public bool IsRefreshing { get; private set; }
        public PresetModelCatalogContribution Contribution => PresetModelCatalogContribution.Empty;
        public event EventHandler? CatalogChanged { add { } remove { } }
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetRefreshing(bool isRefreshing)
        {
            IsRefreshing = isRefreshing;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRefreshing)));
        }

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
