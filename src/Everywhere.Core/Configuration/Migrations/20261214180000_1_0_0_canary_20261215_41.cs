using System.Globalization;
using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Configuration.Migrations;

/// <summary>
/// Migrates legacy reasoning toggle settings (<c>OpenAIOptions.ThinkingType</c> and
/// <c>AnthropicOptions.ThinkingConfig = Disabled</c>) into the unified <c>ReasoningToggle</c>
/// and <c>ThinkingToggleFormat</c> fields without creating absent options sections.
/// </summary>
public sealed class _20261214180000_1_0_0_canary_20261215_41 : SettingsMigration, ISettingsMigrationMetadata
{
    private static readonly string[] SystemAssistantKeys =
    [
        "TitleGeneration",
        "ToolApproval",
        "Subagent",
        "ImageUnderstanding"
    ];

    /// <inheritdoc />
    public static SemanticVersion Version { get; } = new(1, 0, 0, 0, "canary.20261215.41");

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
            hasChanged |= PreserveExplicitEffortToggle(openAIOptions, nameof(OpenAIOptions.ReasoningEffort));
        }

        if (assistant[nameof(Assistant.AnthropicOptions)] is JsonObject anthropicOptions)
        {
            hasChanged |= MigrateAnthropicOptions(anthropicOptions);
            hasChanged |= PreserveExplicitEffortToggle(anthropicOptions, nameof(AnthropicOptions.ThinkingEffort));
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
            if (openAIOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] is null)
            {
                openAIOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.On);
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
            if (openAIOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] is null)
            {
                openAIOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.Off);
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
                (string.Equals(configName.Trim(), "Disabled", StringComparison.OrdinalIgnoreCase) ||
                    (int.TryParse(configName.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configNameNumber) && configNameNumber == 1))) ||
            (thinkingConfigNode.TryGetValue<int>(out var configNumber) && configNumber == 1);

        if (!isDisabled)
        {
            return false;
        }

        if (anthropicOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] is null)
        {
            anthropicOptions[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.Off);
        }

        anthropicOptions[nameof(AnthropicOptions.ThinkingConfig)] = nameof(AnthropicRequestThinkingConfig.Default);
        return true;
    }

    private static bool PreserveExplicitEffortToggle(JsonObject options, string effortPropertyName)
    {
        if (options[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] is not null)
        {
            return false;
        }

        if (HasNonWhiteSpaceString(options, nameof(ReasoningModelSchemaOptions.SelectedReasoningEffort)) ||
            HasNonWhiteSpaceString(options, effortPropertyName))
        {
            options[nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle)] = nameof(ReasoningToggleState.On);
            return true;
        }

        return false;
    }

    private static bool HasNonWhiteSpaceString(JsonObject options, string propertyName) =>
        options[propertyName] is JsonValue value &&
        value.TryGetValue<string>(out var text) &&
        !string.IsNullOrWhiteSpace(text);
}