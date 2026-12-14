using System.Net;
using System.Text;
using System.Text.Json;
using Everywhere.AI;
using Everywhere.Harness;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Everywhere.Core.Tests.Harness;

public sealed class ReasoningToggleSessionTests
{
    private const string OpenAIResponsesSse =
        "event: response.created\n" +
        "data: {\"type\":\"response.created\",\"sequence_number\":0,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n" +
        "event: response.completed\n" +
        "data: {\"type\":\"response.completed\",\"sequence_number\":1,\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1,\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n";

    private const string OpenAISse =
        "data: {\"id\":\"cmpl-1\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"ok\"},\"finish_reason\":\"stop\"}]}\n\n" +
        "data: [DONE]\n\n";

    private const string AnthropicSse =
        "event: message_start\n" +
        "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"type\":\"message\",\"role\":\"assistant\",\"model\":\"m\",\"content\":[],\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":1,\"output_tokens\":0}}}\n\n" +
        "event: message_delta\n" +
        "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\",\"stop_sequence\":null},\"usage\":{\"output_tokens\":1}}\n\n" +
        "event: message_stop\n" +
        "data: {\"type\":\"message_stop\"}\n\n";

    [Test]
    public async Task OpenAIResponsesSession_ToggleStates_EmitExpectedReasoningPayload()
    {
        var config = new PresetAssistantConfiguration
        {
            ProviderId = "xiaomi",
            Schema = ModelProviderSchema.OpenAIResponses,
            ModelId = "mimo-v2.6-pro",
            DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
        };

        // Off -> reasoning.effort = "none" and no encrypted reasoning include
        using (var handler = new ScriptedHttpHandler(OpenAIResponsesSse))
        using (var session = new OpenAIResponsesModelSession(
            config,
            new OpenAIResponsesOptions { ReasoningToggle = ReasoningToggleState.Off },
            new ModelConnection(ModelProviderSchema.OpenAIResponses, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null, 0),
            NullLoggerFactory.Instance))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.GetProperty("reasoning").GetProperty("effort").GetString(), Is.EqualTo("none"));
            Assert.That(req.TryGetProperty("include", out _), Is.False);
        }

        // Default -> omits reasoning.effort override
        using (var handler = new ScriptedHttpHandler(OpenAIResponsesSse))
        using (var session = new OpenAIResponsesModelSession(
            config,
            new OpenAIResponsesOptions { ReasoningToggle = ReasoningToggleState.Default },
            new ModelConnection(ModelProviderSchema.OpenAIResponses, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null, 0),
            NullLoggerFactory.Instance))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.TryGetProperty("reasoning", out _), Is.False);
            Assert.That(req.GetProperty("include").EnumerateArray().Select(static e => e.GetString()), Does.Contain("reasoning.encrypted_content"));
        }

        // On (pure toggle) -> reasoning.effort = "medium"
        using (var handler = new ScriptedHttpHandler(OpenAIResponsesSse))
        using (var session = new OpenAIResponsesModelSession(
            config,
            new OpenAIResponsesOptions { ReasoningToggle = ReasoningToggleState.On },
            new ModelConnection(ModelProviderSchema.OpenAIResponses, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null, 0),
            NullLoggerFactory.Instance))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.GetProperty("reasoning").GetProperty("effort").GetString(), Is.EqualTo("medium"));
        }
    }

    [Test]
    public async Task OpenAISession_AllToggleFormats_EmitExpectedWireFields()
    {
        // Preset Auto -> deepseek uses ThinkingType
        await AssertOpenAIPayload(
            new PresetAssistantConfiguration
            {
                ProviderId = "deepseek",
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "deepseek-v4-pro",
                DefaultReasoningCapabilities = new ReasoningCapabilities(true, ["low", "high", "max"])
            },
            new OpenAIOptions { ReasoningToggle = ReasoningToggleState.Off, SelectedReasoningEffort = "max" },
            req =>
            {
                Assert.That(req.GetProperty("thinking").GetProperty("type").GetString(), Is.EqualTo("disabled"));
                Assert.That(req.TryGetProperty("reasoning_effort", out _), Is.False);
            });

        // Preset Auto -> siliconflow-cn uses EnableThinking
        await AssertOpenAIPayload(
            new PresetAssistantConfiguration
            {
                ProviderId = "siliconflow-cn",
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "Qwen/Qwen3-8B",
                DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
            },
            new OpenAIOptions { ReasoningToggle = ReasoningToggleState.On },
            req => Assert.That(req.GetProperty("enable_thinking").GetBoolean(), Is.True));

        // Preset Auto -> openrouter uses OpenRouterReasoning
        await AssertOpenAIPayload(
            new PresetAssistantConfiguration
            {
                ProviderId = "openrouter",
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "minimax/minimax-m3",
                DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
            },
            new OpenAIOptions { ReasoningToggle = ReasoningToggleState.Off },
            req => Assert.That(req.GetProperty("reasoning").GetProperty("enabled").GetBoolean(), Is.False));

        // Default -> omits toggle fields
        await AssertOpenAIPayload(
            new PresetAssistantConfiguration
            {
                ProviderId = "siliconflow-cn",
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "Qwen/Qwen3-8B",
                DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
            },
            new OpenAIOptions { ReasoningToggle = ReasoningToggleState.Default },
            req =>
            {
                Assert.That(req.TryGetProperty("enable_thinking", out _), Is.False);
                Assert.That(req.TryGetProperty("thinking", out _), Is.False);
            });

        // Explicit ReasoningEffortNone format
        await AssertOpenAIPayload(
            new AdvancedAssistantConfiguration
            {
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "custom",
                DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
            },
            new OpenAIOptions
            {
                ThinkingToggleFormat = OpenAIReasoningToggleFormat.ReasoningEffortNone,
                ReasoningToggle = ReasoningToggleState.Off
            },
            req => Assert.That(req.GetProperty("reasoning_effort").GetString(), Is.EqualTo("none")));

        // Custom format preserves custom string when not Off
        await AssertOpenAIPayload(
            new AdvancedAssistantConfiguration
            {
                Schema = ModelProviderSchema.OpenAI,
                ModelId = "custom"
            },
            new OpenAIOptions
            {
                ThinkingToggleFormat = OpenAIReasoningToggleFormat.Custom,
                ThinkingType = "auto",
                ReasoningToggle = ReasoningToggleState.Default
            },
            req => Assert.That(req.GetProperty("thinking").GetProperty("type").GetString(), Is.EqualTo("auto")));
    }

    [Test]
    public async Task AnthropicSession_ToggleStates_EmitExpectedThinkingAndOutputConfig()
    {
        var hybridClaude = new PresetAssistantConfiguration
        {
            ProviderId = "anthropic",
            Schema = ModelProviderSchema.Anthropic,
            ModelId = "claude-opus-4-7",
            DefaultReasoningCapabilities = new ReasoningCapabilities(true, ["low", "medium", "high", "xhigh", "max"])
        };

        // Off -> thinking disabled, no output_config
        using (var handler = new ScriptedHttpHandler(AnthropicSse))
        using (var session = new AnthropicModelSession(
            hybridClaude,
            new AnthropicOptions { ReasoningToggle = ReasoningToggleState.Off, SelectedReasoningEffort = "xhigh" },
            new ModelConnection(ModelProviderSchema.Anthropic, "https://fixture.invalid", "k", new HttpClient(handler, false), null, 0)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.GetProperty("thinking").GetProperty("type").GetString(), Is.EqualTo("disabled"));
            Assert.That(req.TryGetProperty("output_config", out _), Is.False);
        }

        // Default on toggle model -> omits thinking and output_config
        using (var handler = new ScriptedHttpHandler(AnthropicSse))
        using (var session = new AnthropicModelSession(
            hybridClaude,
            new AnthropicOptions { ReasoningToggle = ReasoningToggleState.Default, SelectedReasoningEffort = "xhigh" },
            new ModelConnection(ModelProviderSchema.Anthropic, "https://fixture.invalid", "k", new HttpClient(handler, false), null, 0)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.TryGetProperty("thinking", out _), Is.False);
            Assert.That(req.TryGetProperty("output_config", out _), Is.False);
        }

        // On -> adaptive + effort
        using (var handler = new ScriptedHttpHandler(AnthropicSse))
        using (var session = new AnthropicModelSession(
            hybridClaude,
            new AnthropicOptions { ReasoningToggle = ReasoningToggleState.On, SelectedReasoningEffort = "xhigh" },
            new ModelConnection(ModelProviderSchema.Anthropic, "https://fixture.invalid", "k", new HttpClient(handler, false), null, 0)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            var req = handler.Requests.Single();
            Assert.That(req.GetProperty("thinking").GetProperty("type").GetString(), Is.EqualTo("adaptive"));
            Assert.That(req.GetProperty("output_config").GetProperty("effort").GetString(), Is.EqualTo("xhigh"));
        }
    }

    [Test]
    public async Task GoogleSession_WhenToggleOff_SendsZeroThinkingBudgetAndDisablesThoughts()
    {
        using var handler = new ScriptedHttpHandler(
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}]}\n\n");
        var config = new AdvancedAssistantConfiguration
        {
            Schema = ModelProviderSchema.Google,
            ModelId = "gemini-2.5-flash",
            DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
        };
        using var session = new GoogleModelSession(
            config,
            new GoogleOptions { ReasoningToggle = ReasoningToggleState.Off, IncludeThoughts = true },
            new ModelConnection(ModelProviderSchema.Google, "https://fixture.invalid/v1beta", "k", new HttpClient(handler, false), null));

        await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
        var thinkingConfig = handler.Requests.Single().GetProperty("generationConfig").GetProperty("thinkingConfig");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thinkingConfig.GetProperty("thinkingBudget").GetInt32(), Is.Zero);
            Assert.That(thinkingConfig.GetProperty("includeThoughts").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task MistralSession_ToggleOffDefaultAndPureOn_EmitsExpectedReasoningEffort()
    {
        var config = new AdvancedAssistantConfiguration
        {
            Schema = ModelProviderSchema.Mistral,
            ModelId = "mistral-large-latest",
            DefaultReasoningCapabilities = new ReasoningCapabilities(true, default)
        };

        // Off -> reasoning_effort = "none"
        using (var handler = new ScriptedHttpHandler(OpenAISse))
        using (var session = new MistralModelSession(
            config,
            new MistralOptions { ReasoningToggle = ReasoningToggleState.Off },
            new ModelConnection(ModelProviderSchema.Mistral, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            Assert.That(handler.Requests.Single().GetProperty("reasoning_effort").GetString(), Is.EqualTo("none"));
        }

        // Default -> omits reasoning_effort
        using (var handler = new ScriptedHttpHandler(OpenAISse))
        using (var session = new MistralModelSession(
            config,
            new MistralOptions { ReasoningToggle = ReasoningToggleState.Default },
            new ModelConnection(ModelProviderSchema.Mistral, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            Assert.That(handler.Requests.Single().TryGetProperty("reasoning_effort", out _), Is.False);
        }

        // On (pure toggle) -> reasoning_effort = "high"
        using (var handler = new ScriptedHttpHandler(OpenAISse))
        using (var session = new MistralModelSession(
            config,
            new MistralOptions { ReasoningToggle = ReasoningToggleState.On },
            new ModelConnection(ModelProviderSchema.Mistral, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null)))
        {
            await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
            Assert.That(handler.Requests.Single().GetProperty("reasoning_effort").GetString(), Is.EqualTo("high"));
        }
    }

    private static async Task AssertOpenAIPayload(
        AssistantConfiguration config,
        OpenAIOptions options,
        Action<JsonElement> assertRequest)
    {
        using var handler = new ScriptedHttpHandler(OpenAISse);
        using var session = new OpenAIModelSession(
            config,
            options,
            new ModelConnection(ModelProviderSchema.OpenAI, "https://fixture.invalid/v1", "k", new HttpClient(handler, false), null, 0),
            NullLoggerFactory.Instance);

        await session.ChatClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]).ToListAsync();
        assertRequest(handler.Requests.Single());
    }

    private sealed class ScriptedHttpHandler(string body) : HttpMessageHandler
    {
        public List<JsonElement> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Requests.Add(doc.RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}