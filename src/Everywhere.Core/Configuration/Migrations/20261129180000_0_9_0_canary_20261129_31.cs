using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Configuration.Migrations;

/// <summary>
/// Migrates legacy system assistant objects containing <c>AutoSelect</c> (and inline
/// <see cref="Assistant"/> properties) into the polymorphic <see cref="HybridAssistant"/> representation.
/// </summary>
public sealed class _20261129180000_0_9_1_canary_20261130_31 : SettingsMigration
{
    private static readonly string[] SystemAssistantKeys =
    [
        "TitleGeneration",
        "ToolApproval",
        "Subagent",
        "ImageUnderstanding"
    ];

    public override SemanticVersion Version => new(0, 9, 1, 0, "canary.20261130.31");

    protected override IEnumerable<Func<JsonObject, bool>> MigrationTasks => [MigrateSystemAssistantSlots];

    private static bool MigrateSystemAssistantSlots(JsonObject root)
    {
        if (root["SystemAssistant"] is not JsonObject systemAssistantObj)
        {
            return false;
        }

        var hasChanged = false;

        if (systemAssistantObj.TryGetPropertyValue("DefaultSubagent", out var legacySubagentNode))
        {
            systemAssistantObj.Remove("DefaultSubagent");
            if (!systemAssistantObj.ContainsKey("Subagent") && legacySubagentNode is not null)
            {
                systemAssistantObj["Subagent"] = legacySubagentNode;
            }

            hasChanged = true;
        }

        foreach (var key in SystemAssistantKeys)
        {
            if (systemAssistantObj[key] is not JsonObject slotObj || slotObj.ContainsKey("$type"))
            {
                continue;
            }

            var isAutoSelect = slotObj.TryGetPropertyValue("AutoSelect", out var autoSelectNode) &&
                autoSelectNode is JsonValue val &&
                val.TryGetValue<bool>(out var flag) &&
                flag;
            slotObj.Remove("AutoSelect");

            if (isAutoSelect)
            {
                systemAssistantObj[key] = new JsonObject
                {
                    ["$type"] = "auto"
                };
            }
            else
            {
                var assistantObj = new JsonObject();
                foreach (var property in slotObj.ToArray())
                {
                    slotObj.Remove(property.Key);
                    assistantObj[property.Key] = property.Value;
                }

                systemAssistantObj[key] = new JsonObject
                {
                    ["$type"] = "manual",
                    [nameof(ManualHybridAssistant.Assistant)] = assistantObj
                };
            }

            hasChanged = true;
        }

        return hasChanged;
    }
}
