using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Configuration.Migrations;

/// <summary>
/// Moves flat assistant <c>ApiKey</c> references into the polymorphic <see cref="AssistantAuthentication"/> subtree.
/// </summary>
public sealed class _20261204120000_0_9_1_canary_20261204_32 : SettingsMigration, ISettingsMigrationMetadata
{
    private static readonly string[] SystemAssistantKeys =
    [
        "TitleGeneration",
        "ToolApproval",
        "Subagent",
        "ImageUnderstanding"
    ];

    /// <inheritdoc />
    public static SemanticVersion Version { get; } = new(0, 9, 1, 0, "canary.20261204.32");

    /// <inheritdoc />
    protected override IEnumerable<Func<JsonObject, bool>> MigrationTasks => [MigrateAssistantAuthentication];

    private static bool MigrateAssistantAuthentication(JsonObject root)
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
        if (assistant["Configuration"] is not JsonObject configuration)
        {
            return false;
        }

        var hasChanged = false;
        var typeDiscriminator = configuration["$type"]?.ToString();
        var isOfficial = string.Equals(typeDiscriminator, "official", StringComparison.Ordinal);

        if (isOfficial)
        {
            hasChanged |= configuration.Remove("Authentication");
            hasChanged |= configuration.Remove("ApiKey");
            return hasChanged;
        }

        if (configuration["Authentication"] is null)
        {
            var schema = configuration["Schema"]?.ToString();
            var isPreset = string.Equals(typeDiscriminator, "preset", StringComparison.Ordinal);
            var isOllama = string.Equals(schema, nameof(ModelProviderSchema.Ollama), StringComparison.Ordinal) ||
                string.Equals(schema, ((int)ModelProviderSchema.Ollama).ToString(), StringComparison.Ordinal);
            var hasValidApiKey = Guid.TryParse(configuration["ApiKey"]?.ToString(), out var apiKeyId) &&
                apiKeyId != Guid.Empty;

            if (isOllama)
            {
                configuration["Authentication"] = new JsonObject
                {
                    ["$type"] = "none"
                };
            }
            else if (hasValidApiKey)
            {
                configuration["Authentication"] = new JsonObject
                {
                    ["$type"] = "apiKey",
                    [nameof(ApiKeyAuthentication.ApiKeyId)] = JsonValue.Create(apiKeyId)
                };
            }
            else if (isPreset)
            {
                configuration["Authentication"] = new JsonObject
                {
                    ["$type"] = "apiKey",
                    [nameof(ApiKeyAuthentication.ApiKeyId)] = JsonValue.Create(Guid.Empty)
                };
            }
            else
            {
                configuration["Authentication"] = new JsonObject
                {
                    ["$type"] = "none"
                };
            }

            hasChanged = true;
        }

        hasChanged |= configuration.Remove("ApiKey");
        return hasChanged;
    }
}
