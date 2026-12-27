using System.Text.Json.Serialization;
using Everywhere.Configuration;

namespace Everywhere.AI;

/// <summary>
/// Built-in static seed combining immutable provider metadata with offline fallback models
/// and optional per-model connection overrides.
/// </summary>
internal sealed record BuiltInPresetProvider
{
    public required PresetProvider Provider { get; init; }

    public required IReadOnlyList<ModelDefinitionTemplate> FallbackModels { get; init; }

    public IReadOnlyDictionary<string, ModelConnectionOverrides>? ModelOverrides { get; init; }

    public PresetCatalogModelEntry[] CreateFallbackEntries()
    {
        var sorted = FallbackModels
            .OrderBy(static model => model, ModelDefinitionComparer.Shared)
            .ToArray();
        var entries = new PresetCatalogModelEntry[sorted.Length];
        for (var index = 0; index < sorted.Length; index++)
        {
            var model = sorted[index];
            var overrides = default(ModelConnectionOverrides);
            ModelOverrides?.TryGetValue(model.ModelId, out overrides);
            entries[index] = new PresetCatalogModelEntry(model, overrides);
        }

        return entries;
    }
}

public static class PresetModelTemplates
{
    /// <summary>
    /// Built-in provider seeds used as offline fallbacks before remote catalogs load.
    /// </summary>
    internal static BuiltInPresetProvider[] Seeds { get; } =
    [
        new()
        {
            Provider = new PresetProvider
            {
                Id = "openai",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_OpenAI),
                SearchKeywords = ["gpt", "o4", "chatgpt", "openai"],
                OfficialWebsiteUrl = "https://openai.com",
                ApiKeyUrl = "https://platform.openai.com/api-keys",
                DocumentationUrl = "https://developers.openai.com/api/docs/models",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/openai-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/openai-light.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAIResponses, "https://api.openai.com/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.5",
                    Name = "GPT-5.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_050_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.4",
                    Name = "GPT-5.4",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_050_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.4-mini",
                    Name = "GPT-5.4 mini",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.4-nano",
                    Name = "GPT-5.4 nano",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"],
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.2",
                    Name = "GPT-5.2",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5.1",
                    Name = "GPT-5.1",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    // InputLimit = 272_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high"],
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5",
                    Name = "GPT-5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    // InputLimit = 272_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"],
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5-mini",
                    Name = "GPT-5 mini",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    // InputLimit = 272_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-5-nano",
                    Name = "GPT-5 nano",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 400_000,
                    // InputLimit = 272_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "o4-mini",
                    Name = "o4-mini",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200_000,
                    OutputLimit = 100_000,
                    ReasoningEffortValues = ["low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-4.1",
                    Name = "GPT 4.1",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_047_576,
                    OutputLimit = 32_768
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-4.1-mini",
                    Name = "GPT 4.1 mini",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_047_576,
                    OutputLimit = 32_768
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-4o",
                    Name = "GPT-4o",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 128_000,
                    OutputLimit = 16_384
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "anthropic",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Anthropic),
                SearchKeywords = ["claude", "anthropic"],
                OfficialWebsiteUrl = "https://www.anthropic.com",
                ApiKeyUrl = "https://platform.claude.com/keys/api-keys",
                DocumentationUrl = "https://platform.claude.com/docs/en/models/overview",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/anthropic-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/anthropic-light.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.Anthropic, "https://api.anthropic.com")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-fable-5",
                    Name = "Claude Fable 5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-opus-4-8",
                    Name = "Claude Opus 4.8",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-opus-4-7",
                    Name = "Claude Opus 4.7",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-opus-4-6",
                    Name = "Claude Opus 4.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-opus-4-5",
                    Name = "Claude Opus 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200_000,
                    OutputLimit = 64_000,
                    ReasoningEffortValues = ["low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-sonnet-4-6",
                    Name = "Claude Sonnet 4.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-sonnet-4-5",
                    Name = "Claude Sonnet 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 64_000
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-haiku-4-5",
                    Name = "Claude Haiku 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200_000,
                    OutputLimit = 64_000,
                    Specializations = ModelSpecializations.TitleGeneration
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "google",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Google),
                SearchKeywords = ["gemini", "google", "gemma"],
                OfficialWebsiteUrl = "https://gemini.google.com",
                ApiKeyUrl = "https://aistudio.google.com/api-keys",
                DocumentationUrl = "https://aistudio.google.com/docs/models",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/google-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/google-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.GoogleInteractions, "https://generativelanguage.googleapis.com/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-3.5-flash",
                    Name = "Gemini 3.5 Flash",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-3.1-pro-preview",
                    Name = "Gemini 3.1 Pro Preview",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-3-flash-preview",
                    Name = "Gemini 3 Flash Preview",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-2.5-pro",
                    Name = "Gemini 2.5 Pro",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-2.5-flash",
                    Name = "Gemini 2.5 Flash",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-3.1-flash-lite",
                    Name = "Gemini 3.1 Flash-Lite",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"],
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-2.5-flash-lite",
                    Name = "Gemini 2.5 Flash-Lite",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "xai",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_XAI),
                SearchKeywords = ["grok", "xai", "x.ai"],
                OfficialWebsiteUrl = "https://x.ai",
                ApiKeyUrl = "https://console.x.ai/",
                DocumentationUrl = "https://docs.x.ai/docs/models",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/xai-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/xai-light.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAIResponses, "https://api.x.ai/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "grok-4.7",
                    Name = "Grok 4.7",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 500_000,
                    OutputLimit = 500_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "grok-4.6",
                    Name = "Grok 4.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 500_000,
                    OutputLimit = 500_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "grok-4.5",
                    Name = "Grok 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 500_000,
                    OutputLimit = 500_000,
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "grok-4.3",
                    Name = "Grok 4.3",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 30_000,
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh"],
                    Specializations = ModelSpecializations.TitleGeneration
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "mistral",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Mistral),
                SearchKeywords = ["mistral", "magistral"],
                OfficialWebsiteUrl = "https://mistral.ai",
                ApiKeyUrl = "https://console.mistral.ai/api-keys",
                DocumentationUrl = "https://docs.mistral.ai/models",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/mistral-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/mistral-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.Mistral, "https://api.mistral.ai/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "mistral-medium-latest",
                    Name = "Mistral Medium",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262_144,
                    OutputLimit = 262_144,
                    ReasoningEffortValues = ["none", "high"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mistral-small-latest",
                    Name = "Mistral Small",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 256_000,
                    OutputLimit = 256_000,
                    ReasoningEffortValues = ["none", "high"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mistral-large-latest",
                    Name = "Mistral Large",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262_144,
                    OutputLimit = 262_144
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "deepseek",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_DeepSeek),
                SearchKeywords = ["deepseek", "深度求索"],
                OfficialWebsiteUrl = "https://www.deepseek.com",
                ApiKeyUrl = "https://platform.deepseek.com/api_keys",
                DocumentationUrl = "https://api-docs.deepseek.com/",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/deepseek-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/deepseek-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.deepseek.com", OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "deepseek-v4-pro",
                    Name = "DeepSeek V4 Pro",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 384_000,
                    ReasoningEffortValues = ["low", "high", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "deepseek-v4-flash",
                    Name = "DeepSeek V4 Flash",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 384_000,
                    ReasoningEffortValues = ["low", "high", "max"],
                    IsDefault = true,
                    Specializations = ModelSpecializations.TitleGeneration | ModelSpecializations.ContextCompression
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "moonshotai",
                GroupId = "moonshot",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MoonshotInternational),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Moonshot),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_International),
                SearchKeywords = ["kimi", "moonshot", "月之暗面"],
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/moonshot-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/moonshot-light.svg",
                OfficialWebsiteUrl = "https://platform.kimi.ai",
                ApiKeyUrl = "https://platform.kimi.ai/console/api-keys",
                DocumentationUrl = "https://platform.kimi.ai/docs/api/chat",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.moonshot.ai/v1", OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "kimi-k2.6",
                    Name = "Kimi K2.6",
                    SupportsToolCall = true,
                    IsDefault = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262144,
                    OutputLimit = 262144
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "kimi-k2.7-code",
                    Name = "Kimi K2.7 Code",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262144,
                    OutputLimit = 262144,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "kimi-k2.7-code-highspeed",
                    Name = "Kimi K2.7 Code HighSpeed",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262144,
                    OutputLimit = 262144,
                    Specializations = ModelSpecializations.ImageUnderstanding
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "moonshotai-cn",
                GroupId = "moonshot",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MoonshotChina),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Moonshot),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_China),
                SearchKeywords = ["kimi", "moonshot", "月之暗面"],
                OfficialWebsiteUrl = "https://www.moonshot.cn",
                ApiKeyUrl = "https://platform.kimi.com/console/api-keys",
                DocumentationUrl = "https://platform.kimi.com/docs/api/chat",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/moonshot-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/moonshot-light.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.moonshot.cn/v1", OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "kimi-k2.6",
                    Name = "Kimi K2.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262_144,
                    OutputLimit = 262_144,
                    IsDefault = true
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "minimax",
                GroupId = "minimax",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MiniMaxInternational),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MiniMax),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_International),
                SearchKeywords = ["minimax", "海螺"],
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/minimax-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/minimax-color.svg",
                OfficialWebsiteUrl = "https://www.minimax.io",
                ApiKeyUrl = "https://platform.minimax.io/console/keys",
                DocumentationUrl = "https://platform.minimax.io/docs/guides/quickstart",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.Anthropic, "https://api.minimax.io/anthropic")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.7",
                    Name = "MiniMax-M2.7",
                    SupportsToolCall = true,
                    IsDefault = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204800,
                    OutputLimit = 131072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.5",
                    Name = "MiniMax-M2.5",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204800,
                    OutputLimit = 131072,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.1",
                    Name = "MiniMax-M2.1",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204800,
                    OutputLimit = 131072,
                    Specializations = ModelSpecializations.Default
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "minimax-cn",
                GroupId = "minimax",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MiniMaxChina),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_MiniMax),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_China),
                SearchKeywords = ["minimax", "海螺"],
                OfficialWebsiteUrl = "https://minimaxi.com",
                ApiKeyUrl = "https://platform.minimax.cn/console/keys",
                DocumentationUrl = "https://platform.minimax.cn/docs/guides/quickstart-preparation",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/minimax-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/minimax-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.Anthropic, "https://api.minimaxi.com/anthropic")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M3",
                    Name = "MiniMax-M3",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 512_000,
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.7",
                    Name = "MiniMax-M2.7",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.7-highspeed",
                    Name = "MiniMax-M2.7-highspeed",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.5",
                    Name = "MiniMax-M2.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072,
                    Specializations = ModelSpecializations.TitleGeneration | ModelSpecializations.ContextCompression
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.5-highspeed",
                    Name = "MiniMax-M2.5-highspeed",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2.1",
                    Name = "MiniMax-M2.1",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "MiniMax-M2",
                    Name = "MiniMax-M2",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "openrouter",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_OpenRouter),
                SearchKeywords = ["openrouter", "router"],
                OfficialWebsiteUrl = "https://openrouter.ai",
                ApiKeyUrl = "https://openrouter.ai/settings/keys",
                DocumentationUrl = "https://openrouter.ai/models",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/openrouter-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/openrouter-light.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://openrouter.ai/api/v1", OpenAIReasoningToggleFormat.OpenRouterReasoning)
            },
            FallbackModels =
            [
                // According to 2026/03/31 Rankings
                new ModelDefinitionTemplate
                {
                    ModelId = "minimax/minimax-m2.7",
                    Name = "MiniMax: MiniMax M2.7",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 131_072,
                    IsDefault = true,
                    Specializations = ModelSpecializations.TitleGeneration | ModelSpecializations.ContextCompression
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "deepseek/deepseek-v3.2",
                    Name = "DeepSeek: DeepSeek V3.2",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 163_840,
                    OutputLimit = 65_536,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "anthropic/claude-sonnet-4.6",
                    Name = "Anthropic: Claude Sonnet 4.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "max"],
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "anthropic/claude-opus-4.6",
                    Name = "Anthropic: Claude Opus 4.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReasoningEffortValues = ["low", "medium", "high", "max"],
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "google/gemini-3-flash-preview",
                    Name = "Google: Gemini 3 Flash Preview",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["minimal", "low", "medium", "high"],
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "z-ai/glm-5-turbo",
                    Name = "Z.ai: GLM 5 Turbo",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 202_752,
                    OutputLimit = 131_072,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "minimax/minimax-m2.5",
                    Name = "MiniMax: MiniMax M2.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204_800,
                    OutputLimit = 128_000,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "google/gemini-2.5-flash",
                    Name = "Google: Gemini 2.5 Flash",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_535,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "anthropic/claude-opus-4.5",
                    Name = "Anthropic: Claude Opus 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200_000,
                    OutputLimit = 64_000,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "anthropic/claude-sonnet-4.5",
                    Name = "Anthropic: Claude Sonnet 4.5",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 64_000,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "openai/gpt-oss-120b",
                    Name = "OpenAI: GPT-OSS 120B",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 131_072,
                    OutputLimit = 65_536,
                    ReasoningEffortValues = ["low", "medium", "high"],
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "a6api",
                DisplayNameKey = new DirectLocaleKey("A6API"),
                BadgeKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Badge_Sponsor),
                CatalogSource = PresetModelCatalogSource.Cloud,
                SearchKeywords = ["a6api", "a6", "relay", "中转", "claude", "gpt", "gemini", "deepseek"],
                OfficialWebsiteUrl = "https://a6api.ai/?auth=register&aff=SkE5",
                ApiKeyUrl = "https://a6api.ai/?auth=register&aff=SkE5",
                DocumentationUrl = "https://a6api.cc/#/docs",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/a6api-dark.png",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/a6api-light.png",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api-a6api.asia/v1")
            },
            ModelOverrides = new Dictionary<string, ModelConnectionOverrides>(StringComparer.Ordinal)
            {
                ["claude-sonnet-5-6"] = new(Schema: ModelProviderSchema.Anthropic),
                ["claude-opus-5-6"] = new(Schema: ModelProviderSchema.Anthropic),
                ["gpt-6.3-astra"] = new(Schema: ModelProviderSchema.OpenAIResponses),
                ["gpt-6-sol"] = new(Schema: ModelProviderSchema.OpenAIResponses),
                ["deepseek-v4.1-flash"] = new(OpenAIReasoningToggleFormat: OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-sonnet-5-6",
                    Name = "Claude Sonnet 5.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReleaseDate = new DateOnly(2026, 12, 21),
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"],
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "claude-opus-5-6",
                    Name = "Claude Opus 5.6",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_000_000,
                    OutputLimit = 128_000,
                    ReleaseDate = new DateOnly(2026, 12, 21),
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-6.3-astra",
                    Name = "GPT-6.3 Astra",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf | Modalities.Audio,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_050_000,
                    OutputLimit = 128_000,
                    ReleaseDate = new DateOnly(2026, 12, 11),
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gpt-6-sol",
                    Name = "GPT-6 Sol",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_050_000,
                    OutputLimit = 128_000,
                    ReleaseDate = new DateOnly(2026, 9, 22),
                    ReasoningEffortValues = ["none", "low", "medium", "high", "xhigh", "max"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "gemini-4-hydrogen",
                    Name = "Gemini 4 Hydrogen",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video | Modalities.Audio | Modalities.Pdf,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 65_536,
                    ReleaseDate = new DateOnly(2026, 11, 12),
                    ReasoningEffortValues = ["low", "medium", "high", "xhigh"]
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "deepseek-v4.1-flash",
                    Name = "DeepSeek V4.1 Flash",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 393_216,
                    ReleaseDate = new DateOnly(2026, 12, 14),
                    ReasoningEffortValues = ["low", "high", "max"],
                    Specializations = ModelSpecializations.TitleGeneration | ModelSpecializations.ContextCompression
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "siliconflow",
                GroupId = "siliconflow",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_SiliconFlowInternational),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_SiliconFlow),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_International),
                SearchKeywords = ["siliconflow", "siliconcloud", "硅基流动"],
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/siliconcloud-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/siliconcloud-color.svg",
                OfficialWebsiteUrl = "https://www.siliconflow.com",
                ApiKeyUrl = "https://cloud.siliconflow.com/me/account/ak",
                DocumentationUrl = "https://docs.siliconflow.com/en/userguide/introduction",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.siliconflow.com/v1", OpenAIReasoningToggleFormat.EnableThinking)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "Qwen/Qwen3-8B",
                    Name = "Qwen/Qwen3-8B",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 131000,
                    OutputLimit = 131000
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Qwen/Qwen3.5-35B-A3B",
                    Name = "Qwen3.5 35B-A3B",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262144,
                    OutputLimit = 262144,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Qwen/Qwen3.5-397B-A17B",
                    Name = "Qwen3.5 397B-A17B",
                    SupportsToolCall = true,
                    IsDefault = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262144,
                    OutputLimit = 262144,
                    Specializations = ModelSpecializations.Default
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "siliconflow-cn",
                GroupId = "siliconflow",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_SiliconFlowChina),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_SiliconFlow),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_China),
                SearchKeywords = ["siliconflow", "siliconcloud", "硅基流动"],
                OfficialWebsiteUrl = "https://www.siliconflow.cn",
                ApiKeyUrl = "https://cloud.siliconflow.cn/me/account/ak",
                DocumentationUrl = "https://docs.siliconflow.cn/docs/userguide/introduction",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/siliconcloud-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/siliconcloud-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.siliconflow.cn/v1", OpenAIReasoningToggleFormat.EnableThinking)
            },
            FallbackModels =
            [
                // According to 2026/03/31 Models
                new ModelDefinitionTemplate
                {
                    ModelId = "Pro/MiniMaxAI/MiniMax-M2.5",
                    Name = "MiniMax-M2.5 (Pro)",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 192_000,
                    OutputLimit = 131_000,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Pro/zai-org/GLM-5",
                    Name = "GLM-5 (Pro)",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 205_000,
                    OutputLimit = 205_000,
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Pro/moonshotai/Kimi-K2.5",
                    Name = "Kimi-K2.5 (Pro)",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text | Modalities.Image,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 262_000,
                    OutputLimit = 262_000
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "deepseek-ai/DeepSeek-V3.2",
                    Name = "DeepSeek-V3.2",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 164_000,
                    OutputLimit = 164_000,
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Pro/deepseek-ai/DeepSeek-V3.2",
                    Name = "DeepSeek-V3.2 (Pro)",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 164_000,
                    OutputLimit = 164_000
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "Qwen/Qwen3-8B",
                    Name = "Qwen3-8B (free)",
                    SupportsToolCall = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 131_000,
                    OutputLimit = 131_000,
                    Specializations = ModelSpecializations.TitleGeneration
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "zai",
                GroupId = "zhipu",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_ZhipuInternational),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Zhipu),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_International),
                SearchKeywords = ["glm", "zhipu", "zai", "z.ai", "智谱"],
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/zai-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/zai-light.svg",
                OfficialWebsiteUrl = "https://z.ai",
                ApiKeyUrl = "https://z.ai/manage-apikey/apikey-list",
                DocumentationUrl = "https://docs.z.ai/guides/overview/pricing",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://api.z.ai/api/paas/v4", OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.7",
                    Name = "GLM-4.7",
                    SupportsToolCall = true,
                    IsDefault = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204800,
                    OutputLimit = 131072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.7-flash",
                    Name = "GLM-4.7-Flash",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200000,
                    OutputLimit = 131072,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.6v",
                    Name = "GLM-4.6V",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 128000,
                    OutputLimit = 32768,
                    Specializations = ModelSpecializations.ImageUnderstanding
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "zhipuai",
                GroupId = "zhipu",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_ZhipuChina),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Zhipu),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_China),
                SearchKeywords = ["glm", "zhipu", "bigmodel", "智谱"],
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/zai-dark.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/zai-light.svg",
                OfficialWebsiteUrl = "https://open.bigmodel.cn",
                ApiKeyUrl = "https://open.bigmodel.cn/usercenter/proj-mgmt/apikeys",
                DocumentationUrl = "https://docs.bigmodel.cn/cn/guide/start/model-overview",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAI, "https://open.bigmodel.cn/api/paas/v4", OpenAIReasoningToggleFormat.ThinkingType)
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.7",
                    Name = "GLM-4.7",
                    SupportsToolCall = true,
                    IsDefault = true,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 204800,
                    OutputLimit = 131072
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.7-flash",
                    Name = "GLM-4.7-Flash",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 200000,
                    OutputLimit = 131072,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "glm-4.6v",
                    Name = "GLM-4.6V",
                    SupportsToolCall = true,
                    IsDefault = false,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 128000,
                    OutputLimit = 32768,
                    Specializations = ModelSpecializations.ImageUnderstanding
                },
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "xiaomi",
                GroupId = "xiaomi",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_XiaomiMiMo),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_XiaomiMiMo),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_Standard),
                SearchKeywords = ["mimo", "xiaomi", "小米"],
                OfficialWebsiteUrl = "https://mimo.mi.com",
                ApiKeyUrl = "https://mimo.mi.com/platform/#/console/api-keys",
                DocumentationUrl = "https://mimo.mi.com/docs/zh-CN/api/chat/responses-post",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/xiaomi-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/xiaomi-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAIResponses, "https://api.xiaomimimo.com/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-pro",
                    Name = "MiMo-V2.6-Pro",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072,
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-flash",
                    Name = "MiMo-V2.6-Flash",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-pro-ultraspeed",
                    Name = "MiMo-V2.6-Pro-UltraSpeed",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072
                }
            ]
        },
        new()
        {
            Provider = new PresetProvider
            {
                Id = "xiaomi-token-plan-cn",
                GroupId = "xiaomi",
                DisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_XiaomiMiMoTokenPlanChina),
                GroupDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_XiaomiMiMo),
                VariantDisplayNameKey = new DynamicLocaleKey(LocaleKey.PresetModelProvider_Variant_TokenPlanChina),
                SearchKeywords = ["mimo", "xiaomi", "token", "plan", "小米"],
                OfficialWebsiteUrl = "https://mimo.mi.com",
                ApiKeyUrl = "https://mimo.mi.com/platform/#/console/plan-manage",
                DocumentationUrl = "https://mimo.mi.com/docs/zh-CN/tokenplan/Token%20Plan/quick-access",
                DarkIconUrl = "avares://Everywhere.Core/Assets/Icons/xiaomi-color.svg",
                LightIconUrl = "avares://Everywhere.Core/Assets/Icons/xiaomi-color.svg",
                DefaultConnection = new ModelConnectionProfile(ModelProviderSchema.OpenAIResponses, "https://token-plan-cn.xiaomimimo.com/v1")
            },
            FallbackModels =
            [
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-pro",
                    Name = "MiMo-V2.6-Pro",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072,
                    IsDefault = true
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-flash",
                    Name = "MiMo-V2.6-Flash",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072,
                    Specializations = ModelSpecializations.TitleGeneration
                },
                new ModelDefinitionTemplate
                {
                    ModelId = "mimo-v2.6-pro-ultraspeed",
                    Name = "MiMo-V2.6-Pro-UltraSpeed",
                    SupportsToolCall = true,
                    SupportsReasoningToggle = true,
                    InputModalities = Modalities.Text | Modalities.Image | Modalities.Audio | Modalities.Video,
                    OutputModalities = Modalities.Text,
                    ContextLimit = 1_048_576,
                    OutputLimit = 131_072
                }
            ]
        }
    ];

    /// <summary>
    /// Gets all built-in preset provider metadata entries.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    public static PresetProvider[] Providers { get; } = [.. Seeds.Select(static seed => seed.Provider)];

    /// <summary>
    /// Gets the ordered brand-level groupings derived from <see cref="Providers"/>.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    public static IReadOnlyList<PresetModelProviderGroup> ProviderGroups { get; } = BuildProviderGroups(Providers);

    /// <summary>
    /// Groups an ordered sequence of preset providers into brand-level accordion groups.
    /// </summary>
    public static PresetModelProviderGroup[] BuildProviderGroups(IEnumerable<PresetProvider> providers)
    {
        var groupOrder = new List<string>();
        var grouped = new Dictionary<string, List<PresetProvider>>(StringComparer.Ordinal);

        foreach (var provider in providers)
        {
            var groupId = provider.EffectiveGroupId;
            if (!grouped.TryGetValue(groupId, out var variants))
            {
                variants = [];
                grouped[groupId] = variants;
                groupOrder.Add(groupId);
            }

            variants.Add(provider);
        }

        return [.. groupOrder.Select(groupId => new PresetModelProviderGroup(grouped[groupId]))];
    }

    internal static BuiltInPresetProvider? FindSeed(string? providerId) =>
        providerId is null ? null : Seeds.FirstOrDefault(seed => string.Equals(seed.Provider.Id, providerId, StringComparison.Ordinal));
}