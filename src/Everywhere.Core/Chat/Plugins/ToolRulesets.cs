using Everywhere.Collections;

namespace Everywhere.Chat.Plugins;

/// <summary>
/// Evaluates rule sources in order, allowing each later source to override decisions made earlier.
/// </summary>
public sealed class ToolRulesetsPipeline : IToolRulesets
{
    private readonly IReadOnlyList<IToolRulesets> _sources;

    public ToolRulesetsPipeline(IEnumerable<IToolRulesets?> sources)
    {
        _sources = [.. sources.Where(static source => source is not null).Cast<IToolRulesets>()];
    }

    public bool? GetPluginRule(IChatPluginKey plugin) =>
        _sources.AsValueEnumerable().Aggregate(null, (bool? current, IToolRulesets source) => source.GetPluginRule(plugin) ?? current);

    public bool? GetFunctionRule(IChatPluginKey plugin, ChatFunction function) =>
        _sources.AsValueEnumerable().Aggregate(null, (bool? current, IToolRulesets source) => source.GetFunctionRule(plugin, function) ?? current);
}

/// <summary>
/// Stores exact plugin and function rules in a JSON-friendly observable dictionary.
/// </summary>
public class ObservableToolRulesets : ObservableDictionary<string, bool>, IToolRulesets
{
    public ObservableToolRulesets() : base(StringComparer.OrdinalIgnoreCase) { }

    public ObservableToolRulesets(IEnumerable<KeyValuePair<string, bool>> records) : base(records, StringComparer.OrdinalIgnoreCase)
    {
    }

    public bool? GetPluginRule(IChatPluginKey plugin) =>
        TryGetValue(ToolSettingsKey.ForPlugin(plugin), out var value) ? value : null;

    public bool? GetFunctionRule(IChatPluginKey plugin, ChatFunction function)
    {
        if (TryGetValue(ToolSettingsKey.ForFunction(plugin, function), out var value)) return value;

        var legacyName = ToolSettingsKey.GetLegacyFunctionName(plugin, function);
        if (legacyName is null) return null;

        return TryGetValue(ToolSettingsKey.ForFunction(plugin.Key, legacyName), out value) ? value : null;
    }

    internal void SetFunctionOverride(IChatPluginKey plugin, ChatFunction function, bool value, bool baseline)
    {
        var key = ToolSettingsKey.ForFunction(plugin, function);
        if (value != baseline)
        {
            this[key] = value;
        }

        // Returning to the default must remove both keys, or an old override would take effect again.
        if (ToolSettingsKey.GetLegacyFunctionName(plugin, function) is { } legacyName)
        {
            Remove(ToolSettingsKey.ForFunction(plugin.Key, legacyName));
        }

        if (value == baseline)
        {
            Remove(key);
        }
    }
}

/// <summary>
/// Applies the inheritance and editing semantics of persistent approval-bypass rules.
/// </summary>
public static class ToolBypassApprovalPolicy
{
    public static bool BypassesApproval(IToolRulesets rulesets, IChatPluginKey plugin, ChatFunction function)
    {
        if (!function.CanBypassApproval) return false;
        return rulesets.GetFunctionRule(plugin, function) ?? rulesets.GetPluginRule(plugin) ?? function.IsDefaultBypassApproval;
    }

    public static void SetPluginRule(ObservableToolRulesets rulesets, IChatPluginKey plugin, bool value)
    {
        var pluginKey = ToolSettingsKey.ForPlugin(plugin);
        if (!value)
        {
            rulesets[pluginKey] = false;
            return;
        }

        var functionPrefix = ToolSettingsKey.ForFunctionPrefix(plugin.Key);
        var keysToRemove = new List<string>();
        foreach (var (key, enabled) in rulesets)
        {
            // Granting the whole plugin must make "all tools" literal. New function-level
            // exceptions may still be recorded after the plugin rule has been granted.
            if (!enabled && key.StartsWith(functionPrefix, StringComparison.OrdinalIgnoreCase))
                keysToRemove.Add(key);
        }

        foreach (var key in keysToRemove)
        {
            rulesets.Remove(key);
        }

        rulesets[pluginKey] = true;
    }

    public static void SetFunctionRule(ObservableToolRulesets rulesets, IChatPluginKey plugin, ChatFunction function, bool value)
    {
        if (!function.CanBypassApproval) return;

        var baseline = rulesets.GetPluginRule(plugin) ?? function.IsDefaultBypassApproval;
        rulesets.SetFunctionOverride(plugin, function, value, baseline);
    }

    public static void RemovePluginRules(ObservableToolRulesets rulesets, string pluginKey)
    {
        var functionPrefix = ToolSettingsKey.ForFunctionPrefix(pluginKey);
        rulesets.Remove(ToolSettingsKey.ForPlugin(pluginKey));
        var keysToRemove = rulesets.Keys.AsValueEnumerable().Where(k => k.StartsWith(functionPrefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var key in keysToRemove)
        {
            rulesets.Remove(key);
        }
    }
}

/// <summary>
/// Identifies the specificity level encoded in a persisted tool settings key.
/// </summary>
public enum ToolSettingsKeyKind
{
    Plugin,
    Function,
    Permission
}

/// <summary>
/// Represents the parsed components of a <see cref="ToolSettingsKey"/>.
/// </summary>
public readonly record struct ParsedToolSettingsKey(
    ToolSettingsKeyKind Kind,
    string PluginKey,
    string? FunctionName = null,
    string? PermissionId = null);

/// <summary>
/// Creates stable exact keys for persisted plugin and function settings.
/// Each typed segment is JSON Pointer escaped, so plugin and function names can never collide.
/// </summary>
public static class ToolSettingsKey
{
    public static string ForPlugin(IChatPluginKey plugin) => ForPlugin(plugin.Key);

    public static string ForPlugin(string pluginKey) => $"p:{Escape(pluginKey)}";

    public static string ForFunction(IChatPluginKey plugin, ChatFunction function) =>
        ForFunction(plugin.Key, function.Name);

    public static string ForFunction(string pluginKey, string functionName) =>
        $"f:{Escape(pluginKey)}/{Escape(functionName)}";

    // Only settings recognize the old name. The model gets one tool declaration.
    internal static string? GetLegacyFunctionName(IChatPluginKey plugin, ChatFunction function)
    {
        return function.Name == "manage_subagent" && plugin.Key == "builtin.essential" ? "run_subagent" : null;
    }

    public static string ForFunctionPrefix(string pluginKey) => $"f:{Escape(pluginKey)}/";

    public static string ForPermission(IChatPluginKey plugin, ChatFunction function, string? id = null)
    {
        var functionKey = ForFunction(plugin, function);
        return string.IsNullOrEmpty(id) ? functionKey : $"{functionKey}/permission/{Escape(id)}";
    }

    public static string Escape(string value) =>
        value
            .Replace("~", "~0", StringComparison.Ordinal)
            .Replace("/", "~1", StringComparison.Ordinal)
            .Replace(":", "~2", StringComparison.Ordinal);

    /// <summary>
    /// Reverses <see cref="Escape"/> in a single pass so escaped sequences like <c>~01</c> decode cleanly to <c>~1</c>.
    /// </summary>
    public static string Unescape(string value)
    {
        if (!value.Contains('~')) return value;

        var builder = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '~' && i + 1 < value.Length)
            {
                var replacement = value[i + 1] switch
                {
                    '0' => '~',
                    '1' => '/',
                    '2' => ':',
                    _ => '\0'
                };
                if (replacement != '\0')
                {
                    builder.Append(replacement);
                    i++;
                    continue;
                }
            }

            builder.Append(value[i]);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Attempts to parse a persisted <see cref="ToolSettingsKey"/> back into its plugin, function, and permission identifiers.
    /// </summary>
    public static bool TryParse(string key, out ParsedToolSettingsKey parsed)
    {
        parsed = default;
        if (string.IsNullOrEmpty(key)) return false;

        if (key.StartsWith("p:", StringComparison.Ordinal))
        {
            var segment = key[2..];
            if (segment.Length == 0 || segment.Contains('/')) return false;

            parsed = new ParsedToolSettingsKey(ToolSettingsKeyKind.Plugin, Unescape(segment));
            return true;
        }

        if (!key.StartsWith("f:", StringComparison.Ordinal)) return false;

        var body = key[2..];
        var parts = body.Split('/');
        switch (parts.Length)
        {
            case 2 when parts[0].Length > 0 && parts[1].Length > 0:
                parsed = new ParsedToolSettingsKey(ToolSettingsKeyKind.Function, Unescape(parts[0]), Unescape(parts[1]));
                return true;
            case 4 when parts[0].Length > 0 && parts[1].Length > 0 && parts[2] == "permission" && parts[3].Length > 0:
                parsed = new ParsedToolSettingsKey(
                    ToolSettingsKeyKind.Permission,
                    Unescape(parts[0]),
                    Unescape(parts[1]),
                    Unescape(parts[3]));
                return true;
            default:
                return false;
        }
    }
}