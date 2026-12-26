using Everywhere.Configuration;
using Microsoft.Extensions.Logging;

namespace Everywhere.AI;

/// <summary>
/// Describes the assistant resolved for a <see cref="HybridAssistant"/> task together with resolution provenance.
/// </summary>
public sealed record ResolvedAssistant(
    Assistant Assistant,
    bool IsExplicitlyConfigured,
    bool IsMissingCustomAssistant = false
);

/// <summary>
/// Resolves the runtime <see cref="Assistant"/> for <see cref="HybridAssistant"/> slots.
/// </summary>
public sealed class AssistantSpecializationResolver(
    AssistantCatalog catalog,
    Settings settings,
    ILogger<AssistantSpecializationResolver>? logger = null)
{
    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> for <paramref name="systemAssistant"/>.
    /// </summary>
    public Assistant Resolve(SystemAssistant systemAssistant, Assistant currentAssistant) =>
        ResolveDetailed(systemAssistant, currentAssistant).Assistant;

    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> for <paramref name="systemAssistant"/> along with whether
    /// an explicit user configuration (<see cref="ManualHybridAssistant"/> or a found
    /// <see cref="CustomHybridAssistant"/>) was used.
    /// </summary>
    public ResolvedAssistant ResolveDetailed(SystemAssistant systemAssistant, Assistant currentAssistant) =>
        TryResolveDetailed(systemAssistant, currentAssistant)
        ?? new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false);

    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> for <paramref name="systemAssistant"/> when
    /// <paramref name="currentAssistant"/> may be <see langword="null"/>, returning <see langword="null"/>
    /// when fallback/auto mode has no active chat assistant.
    /// </summary>
    public ResolvedAssistant? TryResolveDetailed(SystemAssistant systemAssistant, Assistant? currentAssistant) =>
        TryResolveDetailedCore(systemAssistant.HybridAssistant, currentAssistant, systemAssistant.RequiredSpecializations);

    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> for <paramref name="hybridAssistant"/>.
    /// </summary>
    public Assistant Resolve(HybridAssistant hybridAssistant, Assistant currentAssistant) =>
        ResolveDetailed(hybridAssistant, currentAssistant).Assistant;

    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> for <paramref name="hybridAssistant"/> along with whether
    /// an explicit user configuration (<see cref="ManualHybridAssistant"/> or a found
    /// <see cref="CustomHybridAssistant"/>) was used.
    /// </summary>
    public ResolvedAssistant ResolveDetailed(HybridAssistant hybridAssistant, Assistant currentAssistant) =>
        TryResolveDetailed(hybridAssistant, currentAssistant)
        ?? new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false);

    /// <summary>
    /// Resolves the runtime <see cref="Assistant"/> when <paramref name="currentAssistant"/> may be <see langword="null"/>,
    /// returning <see langword="null"/> when fallback/auto mode has no active chat assistant.
    /// </summary>
    public ResolvedAssistant? TryResolveDetailed(HybridAssistant hybridAssistant, Assistant? currentAssistant) =>
        TryResolveDetailedCore(hybridAssistant, currentAssistant, ModelSpecializations.Default);

    private ResolvedAssistant? TryResolveDetailedCore(
        HybridAssistant hybridAssistant,
        Assistant? currentAssistant,
        ModelSpecializations requiredSpecializations)
    {
        var isMissingCustomAssistant = false;
        switch (hybridAssistant)
        {
            case ManualHybridAssistant manual:
            {
                return new ResolvedAssistant(manual.Assistant, IsExplicitlyConfigured: true);
            }
            case CustomHybridAssistant { AssistantId: var id }:
            {
                if (id != Guid.Empty)
                {
                    var customAssistant = settings.Model.CustomAssistants.FirstOrDefault(assistant => assistant.Id == id);
                    if (customAssistant is not null)
                    {
                        return new ResolvedAssistant(customAssistant, IsExplicitlyConfigured: true);
                    }

                    logger?.LogWarning(
                        "Custom assistant {CustomAssistantId} referenced by assistant slot ({RequiredSpecializations}) was not found; falling back to auto selection.",
                        id,
                        requiredSpecializations);
                    isMissingCustomAssistant = true;
                }

                break;
            }
        }

        return TryResolveAutoCore(currentAssistant, requiredSpecializations, isMissingCustomAssistant);
    }

    /// <summary>
    /// Resolves the assistant that automatic selection would choose for <paramref name="requiredSpecializations"/>.
    /// </summary>
    public ResolvedAssistant? TryResolveAuto(
        Assistant? currentAssistant,
        ModelSpecializations requiredSpecializations = ModelSpecializations.Default
    ) =>
        TryResolveAutoCore(currentAssistant, requiredSpecializations, isMissingCustomAssistant: false);

    private ResolvedAssistant? TryResolveAutoCore(
        Assistant? currentAssistant,
        ModelSpecializations specialization,
        bool isMissingCustomAssistant
    )
    {
        if (currentAssistant is null)
        {
            return null;
        }

        if (specialization is ModelSpecializations.Default or ModelSpecializations.ToolApproval)
        {
            return new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false, isMissingCustomAssistant);
        }

        var sourceConfiguration = currentAssistant.Configuration;
        lock (sourceConfiguration)
        {
            var currentModel = catalog.ResolveModel(sourceConfiguration);
            var selectedSpecializations = currentModel.Model?.Specializations ?? sourceConfiguration.Specializations;
            if (selectedSpecializations.HasFlag(specialization))
            {
                return new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false, isMissingCustomAssistant);
            }

            var candidate = catalog.ResolveSpecializedModel(sourceConfiguration, specialization);
            if (candidate.Model is not { } model || candidate.Schema is not { } schema)
            {
                return new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false, isMissingCustomAssistant);
            }

            var configuration = CreateConfiguration(sourceConfiguration);
            if (configuration is null)
            {
                return new ResolvedAssistant(currentAssistant, IsExplicitlyConfigured: false, isMissingCustomAssistant);
            }

            lock (configuration)
            {
                configuration.Schema = schema;
                configuration.DefaultOpenAIReasoningToggleFormat = candidate.OpenAIReasoningToggleFormat;
                configuration.Apply(model);
                if (configuration is PresetAssistantConfiguration preset) preset.Endpoint = candidate.Endpoint;
            }

            return new ResolvedAssistant(
                new Assistant { Configuration = configuration },
                IsExplicitlyConfigured: false,
                isMissingCustomAssistant);
        }
    }

    private static AssistantConfiguration? CreateConfiguration(AssistantConfiguration source) => source switch
    {
        OfficialAssistantConfiguration => new OfficialAssistantConfiguration(),
        PresetAssistantConfiguration preset => new PresetAssistantConfiguration
        {
            Authentication = AssistantSnapshotMapper.Copy(preset.Authentication),
            ProviderId = preset.ProviderId
        },
        _ => null
    };
}
