using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Configuration.Migrations;

/// <summary>
/// Migrates legacy reasoning toggle settings (<c>OpenAIOptions.ThinkingType</c> and
/// <c>AnthropicOptions.ThinkingConfig = Disabled</c>) into the unified <c>ReasoningToggle</c>
/// and <c>ThinkingToggleFormat</c> fields without creating absent options sections.
/// </summary>
public sealed class _20261214180000_0_9_1_canary_20261214_33 : SettingsMigration, ISettingsMigrationMetadata
{
    private static readonly string[] SystemAssistantKeys =
    [
        "TitleGeneration",
        "ToolApproval",
        "Subagent",
        "ImageUnderstanding"
    ];

    private static readonly string[] ReasoningOptionKeys =
    [
        nameof(Assistant.OpenAIOptions),
        nameof(Assistant.OpenAIResponsesOptions),
        nameof(Assistant.AnthropicOptions),
        nameof(Assistant.GoogleOptions),
        nameof(Assistant.GoogleInteractionsOptions),
        nameof(Assistant.MistralOptions)
    ];

    /// <inheritdoc />
    public static SemanticVersion Version { get; } = new(0, 9, 1, 0, "canary.20261214.33");

    /// <inheritdoc />
    protected override IEnumerable<Func<JsonObject, bool>> MigrationTasks => [MigrateReasoningToggleSettings];

    private static bool MigrateReasoningToggleSettings(JsonObject root)
    {
        var hasChanged = false;

        if (root["Model"]?["CustomAssistants"] is JsonArray customAssistants)
        {
            foreach (var assistant in customAssistants.OfType<JsonObject>())
            {
                hasChanged |= MigrateAssistantObject(assistant);
            }
        }

        if (root["SystemAssistant"] is JsonObject systemAssistant)
        {
            foreach (var key in SystemAssistantKeys)
            {
                if (systemAssistant[key] is JsonObject slot)
                {
                    hasChanged |= MigrateHybridAssistantSlot(slot);
                }
            }
        }

        if (root["TextSelection"]?["Assistant"] is JsonObject textSelectionSlot)
        {
            hasChanged |= MigrateHybridAssistantSlot(textSelectionSlot);
        }

        return hasChanged;
    }

    private static bool MigrateHybridAssistantSlot(JsonObject slot)
    {
        if (slot["Assistant"] is JsonObject nestedAssistant)
        {
            return MigrateAssistantObject(nestedAssistant);
        }

        return MigrateAssistantObject(slot);
    }

    private static bool MigrateAssistantObject(JsonObject assistant)
    {
        var hasChanged = false;

        if (assistant[nameof(Assistant.OpenAIOptions)] is JsonObject openAIOptions)
        {
            hasChanged |= MigrateOpenAIOptions(openAIOptions);
        }

        if (assistant[nameof(Assistant.AnthropicOptions)] is JsonObject anthropicOptions)
        {
            hasChanged |= MigrateAnthropicOptions(anthropicOptions);
        }

        foreach (var optionKey in ReasoningOptionKeys)
        {
            if (assistant[optionKey] is JsonObject options)
            {
                hasChanged |= PreserveExplicitEffortToggle(options);
            }
        }

        return hasChanged;
    }

    private static bool MigrateOpenAIOptions(JsonObject openAIOptions)
    {
        if (openAIOptions[nameof(OpenAIOptions.ThinkingType)] is not JsonValue thinkingTypeValue ||
            !thinkingTypeValue.TryGetValue<string>(out var thinkingType) ||
            string.IsNullOrWhiteSpace(thinkingType))
        {
            return false;
        }

        var trimmed = thinkingType.Trim();
        var hasChanged = false;

        if (string.Equals(trimmed, "enabled", StringComparison.OrdinalIgnoreCase))
        {
            if (openAIOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] is null)
            {
                openAIOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.On);
            }
            if (openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] is null)
            {
                openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] = nameof(OpenAIReasoningToggleFormat.ThinkingType);
            }
            openAIOptions.Remove(nameof(OpenAIOptions.ThinkingType));
            hasChanged = true;
        }
        else if (string.Equals(trimmed, "disabled", StringComparison.OrdinalIgnoreCase))
        {
            if (openAIOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] is null)
            {
                openAIOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.Off);
            }
            if (openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] is null)
            {
                openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] = nameof(OpenAIReasoningToggleFormat.ThinkingType);
            }
            openAIOptions.Remove(nameof(OpenAIOptions.ThinkingType));
            hasChanged = true;
        }
        else if (openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] is null)
        {
            openAIOptions[nameof(OpenAIOptions.ThinkingToggleFormat)] = nameof(OpenAIReasoningToggleFormat.Custom);
            hasChanged = true;
        }

        return hasChanged;
    }

    private static bool MigrateAnthropicOptions(JsonObject anthropicOptions)
    {
        if (anthropicOptions[nameof(AnthropicOptions.ThinkingConfig)] is not JsonValue thinkingConfigNode)
        {
            return false;
        }

        var isDisabled =
            (thinkingConfigNode.TryGetValue<string>(out var configName) &&
                string.Equals(configName, "Disabled", StringComparison.OrdinalIgnoreCase)) ||
            (thinkingConfigNode.TryGetValue<int>(out var configNumber) && configNumber == 1);

        if (!isDisabled)
        {
            return false;
        }

        if (anthropicOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] is null)
        {
            anthropicOptions[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.Off);
        }

        anthropicOptions[nameof(AnthropicOptions.ThinkingConfig)] = nameof(AnthropicRequestThinkingConfig.Default);
        return true;
    }

    private static bool PreserveExplicitEffortToggle(JsonObject options)
    {
        if (options[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] is not null)
        {
            return false;
        }

        if (options[nameof(ReasoningModelSchemaOptions.SelectedReasoningEffort)] is JsonValue selectedValue &&
            selectedValue.TryGetValue<string>(out var effort) &&
            !string.IsNullOrWhiteSpace(effort))
        {
            options[nameof(ReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.On);
            return true;
        }

        return false;
    }
}