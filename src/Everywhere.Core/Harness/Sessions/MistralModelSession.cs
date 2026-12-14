using System.Globalization;
using Everywhere.AI;
using Everywhere.Harness.Providers.Mistral;
using Microsoft.Extensions.AI;

namespace Everywhere.Harness;

/// <summary>
/// <see cref="ModelSession"/> implementation for Mistral AI models via native <see cref="MistralChatClient"/>.
/// </summary>
public sealed class MistralModelSession : ModelSession
{
    /// <inheritdoc />
    public override IChatClient ChatClient { get; }

    /// <inheritdoc />
    public override string Dialect => MistralChatClient.DialectName;

    /// <summary>
    /// Initializes a new instance of the <see cref="MistralModelSession"/> class.
    /// </summary>
    public MistralModelSession(
        AssistantConfiguration configuration,
        MistralOptions options,
        ModelConnection connection
    ) : base(configuration, connection)
    {
        var resolution = options.ResolveReasoning(Configuration);
        ChatClient = new MistralChatClient(
            connection.HttpClient,
            new Uri(Endpoint, UriKind.Absolute),
            Configuration.ModelId ?? string.Empty,
            ApiKey)
        {
            Temperature = float.TryParse(options.Temperature, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature) ? temperature : 0.7f,
            TopP = float.TryParse(options.TopP, NumberStyles.Float, CultureInfo.InvariantCulture, out var topP) ? topP : 1f,
            ReasoningEffort = !options.IncludeReasoningContent || resolution.Mode == ReasoningMode.Disabled
                ? "none"
                : resolution.Mode == ReasoningMode.Enabled && resolution.EffectiveEffort is null
                    ? "high"
                    : resolution.EffectiveEffort
        };
    }

    /// <inheritdoc />
    public override bool HasToolCallUpdate(ChatResponseUpdate update) =>
        base.HasToolCallUpdate(update) ||
        update.RawRepresentation is MistralChatClient.ToolDeltaMarker;
}