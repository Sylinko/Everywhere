using System.Text.Json.Nodes;
using Everywhere.AI;
using Everywhere.Common;

namespace Everywhere.Configuration.Migrations;

/// <summary>
/// Migrates legacy system assistant objects containing <c>AutoSelect</c> (and inline
/// <see cref="Assistant"/> properties) into the polymorphic <see cref="HybridAssistant"/> representation,
/// and folds top-level <c>Proxy</c> settings into <c>Common.Proxy</c> with <see cref="ProxyMode"/>.
/// </summary>
public sealed class _20261129180000_0_9_1_canary_20261201_31 : SettingsMigration, ISettingsMigrationMetadata
{
    private static readonly string[] SystemAssistantKeys =
    [
        "TitleGeneration",
        "ToolApproval",
        "Subagent",
        "ImageUnderstanding"
    ];

    /// <inheritdoc />
    public static SemanticVersion Version { get; } = new(0, 9, 1, 0, "canary.20261201.31");

    protected override IEnumerable<Func<JsonObject, bool>> MigrationTasks =>
    [
        MigrateSystemAssistantSlots,
        MigrateProxySettings
    ];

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

            // Legacy SystemAssistant.AutoSelect defaulted to true, so absent AutoSelect preserves auto mode.
            var isAutoSelect = !slotObj.TryGetPropertyValue("AutoSelect", out var autoSelectNode) ||
                (autoSelectNode is JsonValue val && val.TryGetValue<bool>(out var flag) && flag);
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

    private static bool MigrateProxySettings(JsonObject root)
    {
        var hasChanged = false;

        if (root.TryGetPropertyValue("Proxy", out _))
        {
            if (root.TryGetPropertyValue("Common", out var commonNode))
            {
                if (commonNode is JsonObject existingCommon)
                {
                    if (existingCommon.ContainsKey("Proxy"))
                    {
                        root.Remove("Proxy");
                        hasChanged = true;
                    }
                    else
                    {
                        hasChanged |= TryMoveProperty(root, "Proxy", "Common.Proxy");
                    }
                }
            }
            else
            {
                hasChanged |= TryMoveProperty(root, "Proxy", "Common.Proxy");
            }
        }

        if (GetPathNode(root, "Common.Proxy") is JsonObject proxyObj &&
            proxyObj.TryGetPropertyValue("IsEnabled", out var isEnabledNode))
        {
            proxyObj.Remove("IsEnabled");
            if (!proxyObj.ContainsKey(nameof(ProxySettings.Mode)))
            {
                if (isEnabledNode is JsonValue val && val.TryGetValue<bool>(out var isEnabled))
                {
                    proxyObj[nameof(ProxySettings.Mode)] = isEnabled ? nameof(ProxyMode.Custom) : nameof(ProxyMode.System);
                }
                else if (isEnabledNode is not null)
                {
                    proxyObj[nameof(ProxySettings.Mode)] = isEnabledNode.DeepClone();
                }
            }

            hasChanged = true;
        }

        return hasChanged;
    }
}
