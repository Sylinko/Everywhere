using System.Globalization;
using Everywhere.Collections;

namespace Everywhere.AI;

/// <summary>
/// Shared conversion helpers for <c>models.dev</c>-compatible model metadata used by both
/// <see cref="ModelsDevPresetModelProvider"/> and remote cloud preset catalog sources.
/// </summary>
public static class PresetModelCatalogMapping
{
    public static PresetModelDefinition CreateDefinition(ModelProviderTemplate provider, ModelDefinitionTemplate model)
    {
        PresetModelOverride? modelOverride = null;
        provider.ModelOverrides?.TryGetValue(model.ModelId, out modelOverride);
        return new PresetModelDefinition(
            model,
            modelOverride?.Schema ?? provider.Schema,
            modelOverride?.Endpoint ?? provider.Endpoint,
            modelOverride?.OpenAIReasoningToggleFormat ?? provider.OpenAIReasoningToggleFormat);
    }

    public static ModelDefinitionTemplate? ConvertCatalogModel(
        RemoteCatalogModel value,
        ModelDefinitionTemplate? policy,
        DateOnly? deprecationDate = null,
        ModelSpecializations? specializations = null,
        bool? isDefault = null,
        string? iconUrl = null)
    {
        var id = value.Id;
        var context = value.Limit?.Context ?? 0;
        var maxOutput = value.Limit?.Output ?? 0;
        var output = ReadModalities(value.Modalities?.Output ?? default);
        // Output modalities describe capabilities, not mandatory response formats.
        if (string.IsNullOrWhiteSpace(id) || !output.HasFlag(Modalities.Text) || context <= 0 || maxOutput <= 0)
        {
            return null;
        }

        var reasoningCapabilities = ReasoningCapabilitiesParser.Parse(
            value.ReasoningOptions.Select(static option => (option.Type, (IEnumerable<string?>?)option.Values)));
        return new ModelDefinitionTemplate
        {
            ModelId = id,
            Name = value.Name ?? id,
            SupportsToolCall = value.ToolCall,
            InputModalities = ReadModalities(value.Modalities?.Input ?? default),
            OutputModalities = output,
            ContextLimit = context,
            OutputLimit = maxOutput,
            KnowledgeCutoff = ParseDate(value.Knowledge),
            ReleaseDate = ParseDate(value.ReleaseDate),
            DeprecationDate = deprecationDate ?? policy?.DeprecationDate,
            Specializations = specializations ?? policy?.Specializations ?? ModelSpecializations.Default,
            IsDefault = isDefault ?? policy?.IsDefault ?? false,
            IconUrl = iconUrl ?? policy?.IconUrl,
            DescriptionKey = value.Description is { } description ? new DirectLocaleKey(description) : null,
            Pricing = ReadPricing(value.Cost),
            SupportsReasoningToggle = reasoningCapabilities.SupportsToggle,
            ReasoningEffortValues = reasoningCapabilities.EffortValues
        };
    }

    public static ModelPricing? ReadPricing(RemoteCatalogCost? cost)
    {
        if (cost is null) return null;

        var tiers = new List<PricingTier> { new(0, Tokens(cost.Input, cost.Output, cost.CacheRead)) };
        if (cost.Tiers is { } sourceTiers)
        {
            foreach (var tier in sourceTiers)
            {
                if (tier.Tier is { Type: "context", Size: > 0 } boundary)
                {
                    tiers.Add(new PricingTier(boundary.Size, Tokens(tier.Input, tier.Output, tier.CacheRead)));
                }
            }
        }
        else if (cost.ContextOver200K is { } legacy)
        {
            tiers.Add(new PricingTier(200000, Tokens(legacy.Input, legacy.Output, legacy.CacheRead)));
        }

        return new ModelPricing([.. tiers.OrderBy(static tier => tier.Threshold)], ModelPricingUnit.UsdPerMToken);
    }

    public static DateOnly? ParseDate(string? value)
    {
        if (value is { Length: 7 }) value += "-01";
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    public static Modalities ReadModalities(ValueArray<string> values)
    {
        return values.AsValueEnumerable().Aggregate(
            Modalities.None,
            static (current, value) => current | value switch
            {
                "text" => Modalities.Text,
                "image" => Modalities.Image,
                "audio" => Modalities.Audio,
                "video" => Modalities.Video,
                "pdf" => Modalities.Pdf,
                _ => Modalities.None
            });
    }

    // NaN represents unknown pricing and must not be shown as free usage.
    private static TokenPricing Tokens(double? input, double? output, double? cacheRead) =>
        new(input ?? double.NaN, output ?? double.NaN, cacheRead ?? double.NaN);
}
