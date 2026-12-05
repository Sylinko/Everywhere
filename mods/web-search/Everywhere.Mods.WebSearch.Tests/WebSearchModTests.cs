using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Testing;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Everywhere.Mods.WebSearch.Tests;

/// <summary>
/// Exercises all six web search provider mods inside <see cref="ModTestHost"/>,
/// validating HTTP request/response handling, icon packaging, settings integration, and collectible hot unload.
/// </summary>
[NonParallelizable]
public sealed class WebSearchModTests
{
    private static readonly (string ModId, string ProviderId)[] ExpectedMods =
    [
        ("everywhere.websearch.jina", "Jina"),
        ("everywhere.websearch.keenable", "Keenable"),
        ("everywhere.websearch.parallel", "Parallel"),
        ("everywhere.websearch.serply", "Serply"),
        ("everywhere.websearch.sofya", "Sofya"),
        ("everywhere.websearch.unifuncs", "UniFuncs"),
    ];

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        Dictionary<string, string[]> Headers,
        string? Body
    );

    [Test]
    public async Task PackagedWebSearchMods_LoadExecuteAllConnectorsAndUnloadCleanly()
    {
        using var secretScope = new TestSecretStoreScope();

        await ModTestHost.RunAsync(async host =>
        {
            var registry = host.Services.GetRequiredService<IWebSearchEngineRegistry>();
            var settings = host.Services.GetRequiredService<Settings>();

            var apiKey = new ApiKey { Name = "Web Search Test Key" };
            secretScope.Store.GetSecret(ApiKey.ServiceName, apiKey.Id.ToString("N")).Returns("test-secret-key");
            settings.Plugin.WebSearchEngine.ApiKeys.Add(apiKey);

            foreach (var (modId, providerId) in ExpectedMods)
            {
                Assert.That(host.Mods.TryGetInfo(modId, out var info), Is.True, $"Missing mod '{modId}'.");
                Assert.That(info?.State, Is.EqualTo(ModState.Active), $"Mod '{modId}' was not active.");
                AssertProviderMetadata(registry, providerId);
            }

            await ExerciseJinaAsync(registry, apiKey.Id);
            await ExerciseKeenableAsync(registry, apiKey.Id);
            await ExerciseSerplyAsync(registry, apiKey.Id);
            await ExerciseUniFuncsAsync(registry, apiKey.Id);
            await ExerciseParallelAsync(registry, apiKey.Id);
            await ExerciseSofyaAsync(registry, apiKey.Id);

            // Selecting a mod provider preserves SelectedProviderId across mod disable / collectible unload.
            using var selection = new WebSearchEngineSelection(settings.Plugin.WebSearchEngine, registry);
            settings.Plugin.WebSearchEngine.SelectedProviderId = "Parallel";
            await host.DrainUIAsync();
            Assert.That(selection.SelectedProvider?.Id, Is.EqualTo("Parallel"));

            foreach (var (modId, providerId) in ExpectedMods)
            {
                var result = await host.ModManager.SetEnabledAsync(modId, isEnabled: false);
                await host.DrainUIAsync();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Status, Is.EqualTo(ModOperationStatus.Applied), $"{modId}: {result.Message}");
                    Assert.That(host.ModManager.IsRestartRequired, Is.False);
                    Assert.That(host.ModManager.RestartDiagnostics, Is.Empty);
                    Assert.That(registry.TryGetProvider(providerId), Is.Null);
                }
            }

            Assert.That(settings.Plugin.WebSearchEngine.SelectedProviderId, Is.EqualTo("Parallel"));
            Assert.That(selection.SelectedProvider, Is.Null);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssertProviderMetadata(IWebSearchEngineRegistry registry, string providerId)
    {
        var provider = registry.TryGetProvider(providerId);
        Assert.That(provider, Is.Not.Null, $"Provider '{providerId}' was not registered.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(provider!.Id, Is.EqualTo(providerId));
            Assert.That(provider.IconUrl, Does.StartWith("file://"));
            Assert.That(File.Exists(new Uri(provider.IconUrl!).LocalPath), Is.True, $"Missing icon for '{providerId}': {provider.IconUrl}");
            Assert.That(provider.SettingsItems, Is.Not.Empty);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseJinaAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (ApiKeyWebSearchEngineProvider)registry.TryGetProvider("Jina")!;
        provider.ApiKey = keyId;

        CapturedRequest? captured = null;
        var factory = CreateHttpClientFactory(request =>
        {
            captured = Capture(request);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "code": 200,
                  "data": [
                    { "title": "Jina AI", "url": "https://jina.ai", "description": "Neural search" }
                  ]
                }
                """);
        });

        using (var connector = provider.CreateConnector(factory))
        {
            var results = (await connector.SearchAsync("jina search", 100)).ToList();
            using var doc = JsonDocument.Parse(captured?.Body ?? "{}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured?.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(captured?.RequestUri?.ToString(), Is.EqualTo("https://s.jina.ai/"));
                Assert.That(captured?.AuthorizationScheme, Is.EqualTo("Bearer"));
                Assert.That(captured?.AuthorizationParameter, Is.EqualTo("test-secret-key"));
                Assert.That(doc.RootElement.GetProperty("q").GetString(), Is.EqualTo("jina search"));
                Assert.That(doc.RootElement.GetProperty("count").GetInt32(), Is.EqualTo(50));
                Assert.That(results, Has.Count.EqualTo(1));
                Assert.That(results[0].Name, Is.EqualTo("Jina AI"));
                Assert.That(results[0].Link, Is.EqualTo("https://jina.ai"));
                Assert.That(results[0].Value, Is.EqualTo("Neural search"));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.Unauthorized, """{ "message": "Invalid key" }"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => errorConnector.SearchAsync("query", 3));
        Assert.That(ex?.Message, Does.Not.Contain("test-secret-key"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseKeenableAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (OptionalApiKeyWebSearchEngineProvider)registry.TryGetProvider("Keenable")!;
        provider.ApiKey = Guid.Empty;

        const string resultsJson = """
            {
              "results": [
                { "title": "Keenable", "url": "https://keenable.ai", "description": "", "snippet": "Search API for AI agents" },
                { "title": "No url", "snippet": "dropped" },
                { "title": "Docs", "url": "https://docs.keenable.ai", "description": "Keenable docs" }
              ]
            }
            """;

        CapturedRequest? captured = null;
        var publicFactory = CreateHttpClientFactory(request =>
        {
            captured = Capture(request);
            return JsonResponse(HttpStatusCode.OK, resultsJson);
        });

        using (var connector = provider.CreateConnector(publicFactory))
        {
            var results = (await connector.SearchAsync("what is keenable?", 100)).ToList();
            using var json = JsonDocument.Parse(captured?.Body ?? "{}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured?.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(captured?.RequestUri?.ToString(), Is.EqualTo("https://api.keenable.ai/v1/search/public"));
                Assert.That(captured?.Headers["X-Keenable-Title"].Single(), Is.EqualTo("Everywhere"));
                Assert.That(captured?.Headers.ContainsKey("X-API-Key"), Is.False);
                Assert.That(json.RootElement.GetProperty("max_results").GetInt32(), Is.EqualTo(50));
                Assert.That(results, Has.Count.EqualTo(2));
                Assert.That(results[0].Value, Is.EqualTo("Search API for AI agents"));
                Assert.That(results[1].Value, Is.EqualTo("Keenable docs"));
            }
        }

        provider.ApiKey = keyId;
        CapturedRequest? keyedCaptured = null;
        var keyedFactory = CreateHttpClientFactory(request =>
        {
            keyedCaptured = Capture(request);
            return JsonResponse(HttpStatusCode.OK, """{ "results": [] }""");
        });
        using (var connector = provider.CreateConnector(keyedFactory))
        {
            await connector.SearchAsync("query", 3);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyedCaptured?.RequestUri?.ToString(), Is.EqualTo("https://api.keenable.ai/v1/search"));
                Assert.That(keyedCaptured?.Headers["X-API-Key"].Single(), Is.EqualTo("test-secret-key"));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.TooManyRequests, """{ "code": "rate_limit" }"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => errorConnector.SearchAsync("query", 3));
        Assert.That(ex?.Message, Does.Contain("rate_limit").And.Not.Contain("test-secret-key"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseSerplyAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (ApiKeyWebSearchEngineProvider)registry.TryGetProvider("Serply")!;
        provider.ApiKey = keyId;

        CapturedRequest? captured = null;
        const string json = """
            {
              "results": [
                { "title": "Serply", "link": "https://serply.io", "description": "Google search API" },
                { "title": "No link", "description": "dropped" },
                { "title": "Docs", "link": "https://serply.io/docs" }
              ]
            }
            """;
        var factory = CreateHttpClientFactory(request =>
        {
            captured = Capture(request);
            return JsonResponse(HttpStatusCode.OK, json);
        });

        using (var connector = provider.CreateConnector(factory))
        {
            var results = (await connector.SearchAsync("what is serply?", 25)).ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured?.Method, Is.EqualTo(HttpMethod.Get));
                Assert.That(captured?.RequestUri?.GetLeftPart(UriPartial.Path), Is.EqualTo("https://api.serply.io/v1/search"));
                Assert.That(captured?.RequestUri?.Query, Is.EqualTo("?q=what%20is%20serply%3F&num=10"));
                Assert.That(captured?.Headers["X-Api-Key"].Single(), Is.EqualTo("test-secret-key"));
                Assert.That(results, Has.Count.EqualTo(2));
                Assert.That(results[0].Name, Is.EqualTo("Serply"));
                Assert.That(results[0].Value, Is.EqualTo("Google search API"));
                Assert.That(results[1].Value, Is.EqualTo(string.Empty));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.Unauthorized, """{ "detail": "Invalid API key" }"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => errorConnector.SearchAsync("query", 3));
        Assert.That(ex?.Message, Does.Contain("Invalid API key").And.Not.Contain("test-secret-key"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseUniFuncsAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (ApiKeyWebSearchEngineProvider)registry.TryGetProvider("UniFuncs")!;
        provider.ApiKey = keyId;

        CapturedRequest? captured = null;
        var factory = CreateHttpClientFactory(request =>
        {
            captured = Capture(request);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "code": 0,
                  "data": {
                    "webPages": [
                      { "name": "UniFuncs", "url": "https://www.unifuncs.com", "snippet": "Fallback", "summary": "Primary Summary" }
                    ]
                  }
                }
                """);
        });

        using (var connector = provider.CreateConnector(factory))
        {
            var results = (await connector.SearchAsync("unifuncs", 0)).ToList();
            using var json = JsonDocument.Parse(captured?.Body ?? "{}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured?.AuthorizationParameter, Is.EqualTo("test-secret-key"));
                Assert.That(json.RootElement.GetProperty("count").GetInt32(), Is.EqualTo(1));
                Assert.That(results.Single().Value, Is.EqualTo("Primary Summary"));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.OK, """{ "code": 4001, "message": "Quota exceeded" }"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => errorConnector.SearchAsync("query", 5));
        Assert.That(ex?.InnerException, Is.TypeOf<HttpRequestException>());
        Assert.That(ex?.InnerException?.Message, Does.Contain("4001").And.Contain("Quota exceeded"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseParallelAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (OptionalApiKeyWebSearchEngineProvider)registry.TryGetProvider("Parallel")!;
        provider.ApiKey = Guid.Empty;

        var requests = new List<CapturedRequest>();
        var keylessFactory = CreateHttpClientFactory(request =>
        {
            var snapshot = Capture(request);
            requests.Add(snapshot);

            using var doc = JsonDocument.Parse(snapshot.Body ?? "{}");
            var method = doc.RootElement.GetProperty("method").GetString();
            if (method == "initialize")
            {
                var initResponse = JsonResponse(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-03-26"}}""");
                initResponse.Headers.TryAddWithoutValidation("Mcp-Session-Id", "session-123");
                return initResponse;
            }

            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "jsonrpc": "2.0",
                  "id": 2,
                  "result": {
                    "content": [
                      {
                        "text": "{\"search_id\":\"s1\",\"results\":[{\"title\":\"Parallel Docs\",\"url\":\"https://docs.parallel.ai\",\"excerpts\":[\"Line 1\",\"Line 2\"]},{\"title\":\"Second\",\"url\":\"https://parallel.ai\",\"description\":\"Overview\"}]}"
                      }
                    ]
                  }
                }
                """);
        });

        using (var connector = provider.CreateConnector(keylessFactory))
        {
            var results = (await connector.SearchAsync("parallel mcp", 1)).ToList();
            using var callDoc = JsonDocument.Parse(requests[1].Body ?? "{}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(requests, Has.Count.EqualTo(2));
                Assert.That(requests[0].AuthorizationScheme, Is.Null);
                Assert.That(requests[1].Headers["Mcp-Session-Id"].Single(), Is.EqualTo("session-123"));
                Assert.That(callDoc.RootElement.GetProperty("params").GetProperty("name").GetString(), Is.EqualTo("web_search"));
                Assert.That(callDoc.RootElement.GetProperty("params").GetProperty("arguments").GetProperty("objective").GetString(), Is.EqualTo("parallel mcp"));
                Assert.That(results, Has.Count.EqualTo(1));
                Assert.That(results[0].Name, Is.EqualTo("Parallel Docs"));
                Assert.That(results[0].Value, Is.EqualTo("Line 1\n\nLine 2"));
            }
        }

        // Keyed request + SSE text/event-stream + structuredContent parsing.
        provider.ApiKey = keyId;
        CapturedRequest? keyedCall = null;
        var sseFactory = CreateHttpClientFactory(request =>
        {
            var snapshot = Capture(request);
            using var doc = JsonDocument.Parse(snapshot.Body ?? "{}");
            if (doc.RootElement.GetProperty("method").GetString() == "initialize")
            {
                return JsonResponse(HttpStatusCode.OK, """{"jsonrpc":"2.0","id":1,"result":{}}""");
            }

            keyedCall = snapshot;
            const string ssePayload =
                "event: message\n" +
                "data: {\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"structuredContent\":{\"results\":[{\"title\":\"SSE Item\",\"url\":\"https://parallel.ai/sse\",\"description\":\"From SSE\"}]}}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
        });

        using (var sseConnector = provider.CreateConnector(sseFactory))
        {
            var results = (await sseConnector.SearchAsync("sse query", 5)).ToList();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(keyedCall?.AuthorizationScheme, Is.EqualTo("Bearer"));
                Assert.That(keyedCall?.AuthorizationParameter, Is.EqualTo("test-secret-key"));
                Assert.That(results.Single().Name, Is.EqualTo("SSE Item"));
                Assert.That(results.Single().Value, Is.EqualTo("From SSE"));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"error":"bad key"}"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => errorConnector.SearchAsync("query", 3));
        Assert.That(ex?.Message, Does.Not.Contain("test-secret-key"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ExerciseSofyaAsync(IWebSearchEngineRegistry registry, Guid keyId)
    {
        var provider = (ApiKeyWebSearchEngineProvider)registry.TryGetProvider("Sofya")!;
        provider.ApiKey = keyId;

        CapturedRequest? captured = null;
        var factory = CreateHttpClientFactory(request =>
        {
            captured = Capture(request);
            return JsonResponse(
                HttpStatusCode.OK,
                """
                {
                  "results": [
                    { "title": "Sofya", "url": "https://sofya.co", "content": "Extracted markdown" },
                    { "title": "No url", "content": "dropped" },
                    { "title": "Docs", "url": "https://sofya.co/docs", "snippet": "Snippet text" }
                  ]
                }
                """);
        });

        using (var connector = provider.CreateConnector(factory))
        {
            var results = (await connector.SearchAsync("sofya api", 50)).ToList();
            using var json = JsonDocument.Parse(captured?.Body ?? "{}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured?.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(captured?.RequestUri?.ToString(), Is.EqualTo("https://sofya.co/v1/search"));
                Assert.That(captured?.AuthorizationScheme, Is.EqualTo("Bearer"));
                Assert.That(captured?.AuthorizationParameter, Is.EqualTo("test-secret-key"));
                Assert.That(json.RootElement.GetProperty("query").GetString(), Is.EqualTo("sofya api"));
                Assert.That(json.RootElement.GetProperty("max_results").GetInt32(), Is.EqualTo(20));
                Assert.That(results, Has.Count.EqualTo(2));
                Assert.That(results[0].Name, Is.EqualTo("Sofya"));
                Assert.That(results[0].Value, Is.EqualTo("Extracted markdown"));
                Assert.That(results[1].Value, Is.EqualTo("Snippet text"));
            }
        }

        var errorFactory = CreateHttpClientFactory(_ => JsonResponse(HttpStatusCode.PaymentRequired, """{"detail":"No credits"}"""));
        using var errorConnector = provider.CreateConnector(errorFactory);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => errorConnector.SearchAsync("query", 5));
        Assert.That(ex?.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
        Assert.That(ex?.Message, Does.Contain("No credits").And.Not.Contain("test-secret-key"));
    }

    private static CapturedRequest Capture(HttpRequestMessage request)
    {
        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = [.. header.Value];
        }

        var body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
        return new CapturedRequest(
            request.Method,
            request.RequestUri,
            request.Headers.Authorization?.Scheme,
            request.Headers.Authorization?.Parameter,
            headers,
            body);
    }

    private static IHttpClientFactory CreateHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
        new TestHttpClientFactory(handler);

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class TestHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new DelegateHandler(handler));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class TestSecretStoreScope : IDisposable
    {
        public NativeSecretStore Store { get; } = Substitute.For<NativeSecretStore>();

        private static readonly FieldInfo InstanceField =
            typeof(NativeSecretStore).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new MissingFieldException(nameof(NativeSecretStore));

        private readonly object? _previousStore;

        public TestSecretStoreScope()
        {
            _previousStore = InstanceField.GetValue(null);
            InstanceField.SetValue(null, Store);
        }

        public void Dispose()
        {
            InstanceField.SetValue(null, _previousStore);
        }
    }
}
