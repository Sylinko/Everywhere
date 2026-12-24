using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Common;
using Microsoft.Extensions.Logging.Abstractions;
using ModelsDevPresetModelProvider = Everywhere.AI.ModelsDevPresetModelProvider;

namespace Everywhere.Core.Tests.AI;

public class ModelsDevPresetModelProviderTests
{
    private const string Catalog = """
    {"deepseek":{"models":{
      "new-model":{"id":"new-model","name":"New model","tool_call":true,"modalities":{"input":["text","image"],"output":["text"]},"limit":{"context":128000,"output":8192},"knowledge":"2025-05","reasoning_options":[{"type":"toggle"},{"type":"effort","values":["low","medium","low"," high "]},{"type":"budget_tokens","min":1024}],"cost":{"input":1,"output":2}},
      "image-only":{"id":"image-only","name":"Image","modalities":{"input":["text"],"output":["image"]},"limit":{"context":128000,"output":8192}},
      "invalid":{"id":"invalid","modalities":{"input":["text"],"output":["text"]},"limit":{"context":0,"output":8192}}
    }}}
    """;

    [AvaloniaTest]
    public async Task Refresh_WhenProviderExplicitlyHasNoModels_MarksItAuthoritativeAndEmpty()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Response("""{"deepseek":{"models":{}}}""")));
        using var provider = Create(handler, path);
        try
        {
            await provider.RefreshAsync();
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Available));
            Assert.That(provider.Catalog.GetDefinitions("deepseek"), Is.Empty);
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Refresh_WhenValid_FiltersNonChatAndKeepsOtherProviders()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Response(Catalog)));
        using var provider = Create(handler, path);
        try
        {
            await provider.RefreshAsync();
            Assert.That(provider.Catalog.IsValidated, Is.True);
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Select(m => m.ModelId), Is.EqualTo(new[] { "new-model" }));
            Assert.That(provider.Catalog.GetDefinitions("openai"), Is.Empty);
            Assert.That(provider.Catalog.GetProvider("openai")?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Missing));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Available));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceModelIds, Does.Contain("invalid"));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceModelIds, Does.Contain("image-only"));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceModelIds, Does.Not.Contain("removed"));
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Single().Model.KnowledgeCutoff, Is.EqualTo(new DateOnly(2025, 5, 1)));
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Single().Model.ReasoningEffortValues.ToArray(),
                Is.EqualTo(new[] { "low", "medium", "high" }));
            Assert.That(File.Exists(path), Is.True);
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Startup_WithCache_RevalidatesWithETagBeforeMarkingModelsCurrent()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            using (var firstHandler = new DelegateHandler((_, _) => Task.FromResult(Response(Catalog))))
            using (var first = Create(firstHandler, path)) await first.RefreshAsync();
            var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? etag = null;
            using var handler = new DelegateHandler(async (request, token) =>
            {
                etag = request.Headers.IfNoneMatch.SingleOrDefault()?.ToString();
                requestStarted.SetResult();
                await releaseResponse.Task.WaitAsync(token);
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            });
            using var provider = Create(handler, path);
            var validated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.CatalogChanged += (_, _) => { if (provider.Catalog.IsValidated) validated.TrySetResult(); };
            await ((IAsyncInitializer)provider).InitializeAsync(CancellationToken.None);
            await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Single().ModelId, Is.EqualTo("new-model"));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unknown));
            Assert.That(etag, Is.EqualTo("\"catalog-v1\""));
            releaseResponse.SetResult();
            await validated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(provider.Catalog.GetProvider("deepseek")?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Available));
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task ConcurrentRefresh_ThenMalformedResponse_PreservesPublishedData()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DelegateHandler(async (_, token) =>
        {
            if (++calls == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(token);
                return Response(Catalog);
            }
            return Response("not json");
        });
        using var provider = Create(handler, path);
        try
        {
            var refresh = provider.RefreshAsync();
            await started.Task;
            var joined = provider.RefreshAsync();
            Assert.That(calls, Is.EqualTo(1));
            release.SetResult();
            await Task.WhenAll(refresh, joined);
            var models = provider.Catalog.GetDefinitions("deepseek");
            await provider.RefreshAsync();
            Assert.That(provider.Catalog.GetDefinitions("deepseek"), Is.SameAs(models));
            Assert.That(provider.IsRefreshing, Is.False);
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Startup_WhenTransientFailure_RetriesWithoutBlockingInitialization()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var calls = 0;
        using var handler = new DelegateHandler((_, _) => Task.FromResult(++calls == 1 ?
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Response(Catalog)));
        using var provider = Create(handler, path);
        var validated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.CatalogChanged += (_, _) => { if (provider.Catalog.IsValidated) validated.TrySetResult(); };
        try
        {
            var initialization = ((IAsyncInitializer)provider).InitializeAsync(CancellationToken.None);
            Assert.That(initialization.IsCompletedSuccessfully, Is.True);
            await validated.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(calls, Is.EqualTo(2));
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task CancelWaitingCaller_DoesNotCancelSharedRefresh()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new DelegateHandler(async (_, token) =>
        {
            started.SetResult();
            await release.Task.WaitAsync(token);
            return Response(Catalog);
        });
        using var provider = Create(handler, path);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var original = provider.RefreshAsync();
            await started.Task;
            var waiter = provider.RefreshAsync(cancellationToken: cancellation.Token);
            cancellation.Cancel();
            await waiter;
            Assert.That(original.IsCompleted, Is.False);
            release.SetResult();
            await original;
            Assert.That(provider.Catalog.IsValidated, Is.True);
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Refresh_WhenProviderModelsCannotBeMapped_RetainsPreviousDefinitionsAndMarksSourceUnmappable()
    {
        const string catalog = """
        {
          "deepseek":{"models":{"broken":{"id":"broken","modalities":{"output":["text"]},"limit":{"context":0,"output":4096}}}},
          "openai":{"models":{"usable":{"id":"usable","modalities":{"input":["text"],"output":["text"]},"limit":{"context":32000,"output":4096}}}}
        }
        """;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Response(catalog)));
        using var provider = Create(handler, path);
        try
        {
            var previous = provider.Catalog.GetDefinitions("deepseek");
            await provider.RefreshAsync();

            var current = provider.Catalog.GetProvider("deepseek");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(current?.SourceStatus, Is.EqualTo(PresetModelSourceStatus.Unmappable));
                Assert.That(current?.Definitions, Is.SameAs(previous));
                Assert.That(current?.SourceModelIds, Does.Contain("broken"));
            }
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Refresh_WithMixedModalitiesAndDates_KeepsTextOutputAndOrdersWithoutPromotingOldDefault()
    {
        var rows = new[]
        {
            ("deepseek", "deepseek-v4-flash", "Default", "2025-01-01", new[] { "text" }),
            ("deepseek", "month", "Month", "2026-08", new[] { "text" }),
            ("deepseek", "new", "Newest", "2026-08-02", new[] { "text" }),
            ("deepseek", "unknown", "Unknown", "invalid", new[] { "text" }),
            ("deepseek", "tie-b", "Month", "2026-08-01", new[] { "text" }),
            ("deepseek", "tie-a", "Month", "2026-08-01", new[] { "text" }),
            ("openai", "gpt-realtime-test", "Realtime", "2026-08-01", new[] { "text" }),
            ("openai", "audio", "Audio", "2026-08-01", new[] { "text", "audio" }),
            ("openai", "image", "Image", "2026-08-01", new[] { "text", "image" }),
            ("google", "deep-research-test", "Agent", "2026-08-01", new[] { "text" }),
            ("google", "gemini-test", "Chat", "2026-08-01", new[] { "text" }),
            ("mistral", "voxtral-small-latest", "Chat", "2026-08-01", new[] { "text" }),
            ("alibaba-cn", "qwen-mt-plus", "Translation", "2026-08-01", new[] { "text" }),
            ("alibaba", "qwen-deep-research", "Agent", "2026-08-01", new[] { "text" }),
            ("openrouter", "perplexity/sonar-deep-research", "Chat", "2026-08-01", new[] { "text" }),
            ("mistral", "audio-input", "Transcription", "2026-08-01", new[] { "text" }),
            ("openai", "audio-only", "Excluded", "2026-08-01", new[] { "audio" }),
            ("openai", "image-only", "Excluded", "2026-08-01", new[] { "image" }),
            ("openai", "video-only", "Excluded", "2026-08-01", new[] { "video" }),
            ("openai", "empty-output", "Excluded", "2026-08-01", Array.Empty<string>())
        };
        var catalog = System.Text.Json.JsonSerializer.Serialize(rows.GroupBy(r => r.Item1).ToDictionary(g => g.Key, g => new
        {
            models = g.ToDictionary(r => r.Item2, r => new
            {
                id = r.Item2, name = r.Item3, release_date = r.Item4,
                modalities = new { input = r.Item2 == "audio-input" ? new[] { "audio" } : new[] { "text", "audio" }, output = r.Item5 },
                limit = new { context = 32000, output = 4096 }
            })
        }));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Response(catalog)));
        using var provider = Create(handler, path);
        try
        {
            await provider.RefreshAsync();
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Select(m => m.ModelId),
                Is.EqualTo(new[] { "new", "month", "tie-a", "tie-b", "deepseek-v4-flash", "unknown" }));
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Single(model => model.ModelId == "month").Model.ReleaseDate,
                Is.EqualTo(new DateOnly(2026, 8, 1)));
            Assert.That(provider.Catalog.GetDefinitions("deepseek").Single(model => model.ModelId == "deepseek-v4-flash").Model.IsDefault, Is.True);
            foreach (var row in rows.Skip(6))
            {
                var included = row.Item3 != "Excluded" && PresetModelTemplates.Providers.Any(provider => provider.Id == row.Item1);
                Assert.That(provider.Catalog.GetDefinitions(row.Item1).Any(model => model.ModelId == row.Item2), Is.EqualTo(included), row.Item2);
            }
        }
        finally { File.Delete(path); }
    }

    [AvaloniaTest]
    public async Task Refresh_XaiAndXiaomiPresets_MapsCapabilitiesAndFiltersNonTextModels()
    {
        const string catalog = """
        {
          "xai": {
            "models": {
              "grok-4.7": {
                "id": "grok-4.7",
                "name": "Grok 4.7",
                "tool_call": true,
                "release_date": "2026-09-21",
                "modalities": { "input": ["text", "image", "pdf"], "output": ["text"] },
                "limit": { "context": 500000, "output": 500000 },
                "reasoning_options": [{ "type": "effort", "values": ["low", "medium", "high", "xhigh"] }]
              },
              "grok-imagine-image": {
                "id": "grok-imagine-image",
                "name": "Grok Imagine Image",
                "modalities": { "input": ["text", "image"], "output": ["image"] },
                "limit": { "context": 16000, "output": 0 }
              }
            }
          },
          "xiaomi": {
            "models": {
              "mimo-v2.6-pro": {
                "id": "mimo-v2.6-pro",
                "name": "MiMo-V2.6-Pro",
                "tool_call": true,
                "release_date": "2026-09-22",
                "modalities": { "input": ["text", "image", "audio", "video"], "output": ["text"] },
                "limit": { "context": 1048576, "output": 131072 },
                "reasoning_options": [{ "type": "toggle" }]
              },
              "mimo-v2.6-flash": {
                "id": "mimo-v2.6-flash",
                "name": "MiMo-V2.6-Flash",
                "tool_call": true,
                "release_date": "2026-09-22",
                "modalities": { "input": ["text", "image", "audio", "video"], "output": ["text"] },
                "limit": { "context": 1048576, "output": 131072 },
                "reasoning_options": [{ "type": "toggle" }]
              }
            }
          },
          "xiaomi-token-plan-cn": {
            "models": {
              "mimo-v2.6-pro": {
                "id": "mimo-v2.6-pro",
                "name": "MiMo-V2.6-Pro",
                "tool_call": true,
                "release_date": "2026-09-22",
                "modalities": { "input": ["text", "image", "audio", "video"], "output": ["text"] },
                "limit": { "context": 1048576, "output": 131072 },
                "reasoning_options": [{ "type": "toggle" }]
              }
            }
          }
        }
        """;

        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        using var handler = new DelegateHandler((_, _) => Task.FromResult(Response(catalog)));
        using var provider = Create(handler, path);
        try
        {
            await provider.RefreshAsync();

            var xaiModels = provider.Catalog.GetDefinitions("xai");
            var xiaomiModels = provider.Catalog.GetDefinitions("xiaomi");
            var tokenPlanModels = provider.Catalog.GetDefinitions("xiaomi-token-plan-cn");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(xaiModels.Select(static m => m.ModelId), Is.EqualTo(new[] { "grok-4.7" }));
                Assert.That(xaiModels[0].Model.IsDefault, Is.True);
                Assert.That(xaiModels[0].Model.ReasoningCapabilities.EffortValues.ToArray(), Is.EqualTo(new[] { "low", "medium", "high", "xhigh" }));

                Assert.That(xiaomiModels.Select(static m => m.ModelId), Is.EquivalentTo(new[] { "mimo-v2.6-pro", "mimo-v2.6-flash" }));
                Assert.That(xiaomiModels.Single(static m => m.ModelId == "mimo-v2.6-pro").Model.IsDefault, Is.True);
                Assert.That(xiaomiModels.Single(static m => m.ModelId == "mimo-v2.6-pro").Model.SupportsReasoningToggle, Is.True);
                Assert.That(xiaomiModels.Single(static m => m.ModelId == "mimo-v2.6-flash").Model.Specializations, Is.EqualTo(ModelSpecializations.TitleGeneration));

                Assert.That(tokenPlanModels.Single().ModelId, Is.EqualTo("mimo-v2.6-pro"));
                Assert.That(tokenPlanModels.Single().Model.SupportsReasoningToggle, Is.True);
                Assert.That(ModelProviderSchema.OpenAIResponses.PreviewEndpoint("https://api.x.ai/v1"), Is.EqualTo("https://api.x.ai/v1/responses"));
                Assert.That(ModelProviderSchema.OpenAIResponses.PreviewEndpoint("https://api.xiaomimimo.com/v1"), Is.EqualTo("https://api.xiaomimimo.com/v1/responses"));
                Assert.That(ModelProviderSchema.OpenAIResponses.PreviewEndpoint("https://token-plan-cn.xiaomimimo.com/v1"), Is.EqualTo("https://token-plan-cn.xiaomimimo.com/v1/responses"));
            }
        }
        finally { File.Delete(path); }
    }

    private static ModelsDevPresetModelProvider Create(HttpMessageHandler handler, string path)
    {
        var provider = new ModelsDevPresetModelProvider(new ClientFactory(handler), NullLogger<ModelsDevPresetModelProvider>.Instance);
        var cacheStoreType = typeof(IModelCatalogCacheStore<Dictionary<string, ModelsDevProvider>>);
        typeof(ModelCatalogProvider<Dictionary<string, ModelsDevProvider>, ModelsDevPresetModelProvider.PreparedCatalog>)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(field => cacheStoreType.IsAssignableFrom(field.FieldType))
            .SetValue(provider, new ModelsDevCatalogCacheStore(path, 32 * 1024 * 1024));
        return provider;
    }

    private static HttpResponseMessage Response(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json), Headers = { ETag = new EntityTagHeaderValue("\"catalog-v1\"") }
    };

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
