using System.Net;
using System.Text;
using Avalonia.Headless.NUnit;
using Everywhere.AI;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Harness;
using Everywhere.Initialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Everywhere.Core.Tests.Harness;

[TestFixture]
public sealed class ModelSessionFactoryTests
{
    [Test]
    public async Task Create_UserAssistantWithNetworkPipeline_AppliesCustomHeadersAndRespectsCustomUserAgent()
    {
        using var captureHandler = new CaptureHandler();
        var services = new ServiceCollection();
        services.AddSingleton(sp => new Settings(sp));
        services.ConfigureNetwork();
        services.AddHttpClient(Options.DefaultName).ConfigurePrimaryHttpMessageHandler(() => captureHandler);

        await using var provider = services.BuildServiceProvider();
        var factory = new ModelSessionFactory(
            provider.GetRequiredService<IHttpClientFactory>(),
            NullLoggerFactory.Instance,
            new Everywhere.Authentication.AuthenticationProviderRegistry(),
            new Everywhere.Authentication.AuthenticationHttpHandlerFactory(Substitute.For<System.Net.IWebProxy>()));

        var assistant = CreateUserAssistant(
            headers =>
            {
                headers.Add(new ObservableKeyValuePair<string, string>("  ", "ignored"));
                headers.Add(new ObservableKeyValuePair<string, string>("Bad Name", "ignored"));
                headers.Add(new ObservableKeyValuePair<string, string>("Content-Type", "application/json"));
                headers.Add(new ObservableKeyValuePair<string, string>("X-Custom-Header", "two\nlines"));
                headers.Add(new ObservableKeyValuePair<string, string>("X-Custom-Header", "first-value"));
                headers.Add(new ObservableKeyValuePair<string, string>("x-custom-header", "duplicate-ignored"));
                headers.Add(new ObservableKeyValuePair<string, string>("User-Agent", "CustomAgent/1.0"));
            });

        using var session = factory.Create(assistant);
        await SendMinimalChatRequestAsync(session);

        Assert.That(captureHandler.CapturedHeaders, Has.Count.EqualTo(1));
        var sentHeaders = captureHandler.CapturedHeaders[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentHeaders["X-Custom-Header"], Is.EqualTo(new[] { "first-value" }));
            Assert.That(sentHeaders["User-Agent"], Is.EqualTo(new[] { "CustomAgent/1.0" }));
            Assert.That(sentHeaders.ContainsKey("  "), Is.False);
        }

        // Without a custom User-Agent, UserAgentHandler still injects the default Everywhere User-Agent.
        var plainAssistant = CreateUserAssistant(headers =>
        {
            headers.Add(new ObservableKeyValuePair<string, string>("User-Agent", "unfinished (comment"));
        });
        using var plainSession = factory.Create(plainAssistant);
        await SendMinimalChatRequestAsync(plainSession);

        Assert.That(captureHandler.CapturedHeaders, Has.Count.EqualTo(2));
        Assert.That(string.Join(" ", captureHandler.CapturedHeaders[1]["User-Agent"]), Does.Contain("Everywhere/"));
    }

    [Test]
    public async Task Create_UserAssistantWithMockedHttpClientFactory_AppliesDefaultRequestHeaders()
    {
        using var captureHandler = new CaptureHandler();
        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(_ =>
        {
            var client = new HttpClient(captureHandler, false);
            client.DefaultRequestHeaders.Add("X-Default", "original");
            return client;
        });

        var factory = new ModelSessionFactory(
            httpClientFactory,
            NullLoggerFactory.Instance,
            new Everywhere.Authentication.AuthenticationProviderRegistry(),
            new Everywhere.Authentication.AuthenticationHttpHandlerFactory(Substitute.For<System.Net.IWebProxy>()));
        var assistant = CreateUserAssistant(
            headers =>
            {
                headers.Add(new ObservableKeyValuePair<string, string>("X-Tenant", "acme"));
                headers.Add(new ObservableKeyValuePair<string, string>("X-Default", "two\nlines"));
            });

        using var session = factory.Create(assistant);
        await SendMinimalChatRequestAsync(session);

        Assert.That(captureHandler.CapturedHeaders, Has.Count.EqualTo(1));
        Assert.That(captureHandler.CapturedHeaders[0]["X-Tenant"], Is.EqualTo(new[] { "acme" }));
        Assert.That(captureHandler.CapturedHeaders[0]["X-Default"], Is.EqualTo(new[] { "original" }));
    }

    [AvaloniaTest]
    public void RequestHeaders_WhenSwitchingProviders_OnlyUserProvidersShowTheEditor()
    {
        var assistant = new Assistant
        {
            Configuration = new OfficialAssistantConfiguration()
        };
        assistant.RequestHeaders.Add(new ObservableKeyValuePair<string, string>(string.Empty, string.Empty));

        var headersItem = assistant.SettingsItems
            .SelectMany(static item => item is SettingsGroupItem group ? group.Children ?? [] : [item])
            .OfType<SettingsTemplatedItem>()
            .Single(item => ReferenceEquals(item.Value, assistant.RequestHeaders));

        Assert.That(headersItem.IsVisible, Is.False);

        assistant.Configuration = new AdvancedAssistantConfiguration
        {
            Schema = ModelProviderSchema.OpenAI,
            Endpoint = "https://example.invalid/v1",
            ModelId = "gpt-4o"
        };
        Assert.That(headersItem.IsVisible, Is.True);
        Assert.That(assistant.RequestHeaders.FirstErrorKey, Is.Not.Null);
        Assert.That(assistant.GetErrors(nameof(Assistant.RequestHeaders)), Is.Empty);

        assistant.Configuration = new OfficialAssistantConfiguration();
        Assert.That(headersItem.IsVisible, Is.False);
        Assert.That(assistant.GetErrors(nameof(Assistant.RequestHeaders)), Is.Empty);
    }

    private static CustomAssistant CreateUserAssistant(Action<ObservableHttpHeaderCollection>? configureHeaders = null)
    {
        var assistant = new CustomAssistant
        {
            Name = "Test Assistant",
            Configuration = new AdvancedAssistantConfiguration
            {
                Schema = ModelProviderSchema.OpenAI,
                Endpoint = "https://example.invalid/v1",
                ModelId = "gpt-4o"
            }
        };
        configureHeaders?.Invoke(assistant.RequestHeaders);
        return assistant;
    }

    private static async Task SendMinimalChatRequestAsync(ModelSession session)
    {
        await foreach (var _ in session.StreamRequestAsync(
                           [new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, "hi")],
                           session.CreateChatOptions(),
                           new ChatRequestOptions(0),
                           CancellationToken.None))
        {
        }
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<Dictionary<string, string[]>> CapturedHeaders { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CapturedHeaders.Add(
                request.Headers.ToDictionary(
                    static h => h.Key,
                    static h => h.Value.ToArray(),
                    StringComparer.OrdinalIgnoreCase));

            const string sse =
                "data: {\"id\":\"chatcmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1,\"model\":\"gpt-4o\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: [DONE]\n\n";
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
        }
    }
}
