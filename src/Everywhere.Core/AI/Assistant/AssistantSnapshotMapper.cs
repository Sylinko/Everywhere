using System.Text.Json.Nodes;
using Everywhere.Harness;
using Riok.Mapperly.Abstractions;

namespace Everywhere.AI;

/// <summary>
/// Creates data-only copies used by a <see cref="ModelSession"/> for its complete lifetime.
/// Generated mappings keep snapshot membership aligned with the configuration types.
/// </summary>
[Mapper(UseDeepCloning = true, RequiredMappingStrategy = RequiredMappingStrategy.Both)]
public static partial class AssistantSnapshotMapper
{
    public static AssistantConfiguration Copy(AssistantConfiguration source) => source switch
    {
        OfficialAssistantConfiguration official => Copy(official),
        PresetAssistantConfiguration preset => Copy(preset),
        AdvancedAssistantConfiguration advanced => Copy(advanced),
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static AssistantAuthentication Copy(AssistantAuthentication source) => source switch
    {
        NoAuthentication => new NoAuthentication(),
        ApiKeyAuthentication apiKey => new ApiKeyAuthentication { ApiKeyId = apiKey.ApiKeyId },
        ExternalAuthentication external => new ExternalAuthentication
        {
            ProviderId = external.ProviderId,
            AccountId = external.AccountId,
            AccountDisplayName = external.AccountDisplayName,
            Parameters = external.Parameters?.DeepClone() as JsonObject
        },
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    private static partial OfficialAssistantConfiguration MapToOfficial(AssistantConfiguration source);

    public static OfficialAssistantConfiguration ToOfficial(AssistantConfiguration source) => MapToOfficial(source);

    [MapperIgnoreTarget(nameof(PresetAssistantConfiguration.ProviderId))]
    [MapperIgnoreTarget(nameof(PresetAssistantConfiguration.Authentication))]
    private static partial PresetAssistantConfiguration MapToPreset(AssistantConfiguration source);

    public static PresetAssistantConfiguration ToPreset(AssistantConfiguration source)
    {
        var target = MapToPreset(source);
        if (source is PresetAssistantConfiguration sourcePreset)
        {
            target.ProviderId = sourcePreset.ProviderId;
        }

        if (source is UserAssistantConfiguration userSource)
        {
            target.Authentication = Copy(userSource.Authentication);
        }

        return target;
    }

    [MapperIgnoreTarget(nameof(AdvancedAssistantConfiguration.Authentication))]
    private static partial AdvancedAssistantConfiguration MapToAdvanced(AssistantConfiguration source);

    public static AdvancedAssistantConfiguration ToAdvanced(AssistantConfiguration source)
    {
        var target = MapToAdvanced(source);
        if (source is UserAssistantConfiguration userSource)
        {
            target.Authentication = Copy(userSource.Authentication);
        }

        return target;
    }

    public static partial OfficialAssistantConfiguration Copy(OfficialAssistantConfiguration source);

    public static partial PresetAssistantConfiguration Copy(PresetAssistantConfiguration source);

    public static partial AdvancedAssistantConfiguration Copy(AdvancedAssistantConfiguration source);

    public static partial OpenAIOptions Copy(OpenAIOptions source);

    public static partial OpenAIResponsesOptions Copy(OpenAIResponsesOptions source);

    public static partial AnthropicOptions Copy(AnthropicOptions source);

    public static partial GoogleOptions Copy(GoogleOptions source);

    public static partial GoogleInteractionsOptions Copy(GoogleInteractionsOptions source);

    public static partial MistralOptions Copy(MistralOptions source);

    private static ReasoningCapabilities Copy(ReasoningCapabilities source) => source;
}
