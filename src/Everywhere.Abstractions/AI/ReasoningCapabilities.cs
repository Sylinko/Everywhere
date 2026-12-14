using System.ComponentModel;
using Everywhere.Collections;
using Everywhere.Configuration;

namespace Everywhere.AI;

/// <summary>
/// Describes the reasoning controls advertised by a model definition.
/// </summary>
/// <param name="SupportsToggle">Whether the model supports toggling reasoning on or off independently.</param>
/// <param name="EffortValues">Ordered reasoning effort levels supported when reasoning is active.</param>
public readonly record struct ReasoningCapabilities(
    bool SupportsToggle,
    ValueArray<string> EffortValues
)
{
    /// <summary>
    /// Gets an empty capability set indicating no catalog-declared reasoning controls.
    /// </summary>
    public static ReasoningCapabilities None { get; } = new(false, default);

    /// <summary>
    /// Gets whether the model advertises any reasoning control (toggle or effort levels).
    /// </summary>
    public bool HasReasoning => SupportsToggle || EffortValues.Count > 0;

    /// <summary>
    /// Gets whether the model advertises multiple selectable effort levels.
    /// </summary>
    public bool HasEffortChoices => EffortValues.Count > 1;
}

/// <summary>
/// Specifies the wire format used to toggle reasoning on OpenAI-compatible Chat Completions endpoints.
/// </summary>
[TypeConverter(typeof(FallbackEnumConverter))]
public enum OpenAIReasoningToggleFormat
{
    /// <summary>
    /// Uses the preset provider template's default format when available; otherwise avoids injecting non-standard toggle fields.
    /// </summary>
    Auto = 0,

    /// <summary>
    /// Emits <c>thinking: { "type": "enabled" | "disabled" }</c> (used by DeepSeek, Z.AI, Zhipu, Moonshot).
    /// </summary>
    ThinkingType = 1,

    /// <summary>
    /// Emits <c>enable_thinking: true | false</c> (used by SiliconFlow, Qwen, vLLM).
    /// </summary>
    EnableThinking = 2,

    /// <summary>
    /// Emits <c>reasoning: { "enabled": true | false }</c> (used by OpenRouter).
    /// </summary>
    OpenRouterReasoning = 3,

    /// <summary>
    /// Emits <c>reasoning_effort: "none"</c> when disabled and omits it otherwise.
    /// </summary>
    ReasoningEffortNone = 4,

    /// <summary>
    /// Uses the user-supplied <c>ThinkingType</c> string directly.
    /// </summary>
    Custom = 5,
}

/// <summary>
/// Parses catalog-declared reasoning options into <see cref="ReasoningCapabilities"/>.
/// </summary>
public static class ReasoningCapabilitiesParser
{
    /// <summary>
    /// Parses raw reasoning option descriptors (such as <c>models.dev</c> or official cloud catalog entries)
    /// into normalized <see cref="ReasoningCapabilities"/>.
    /// </summary>
    public static ReasoningCapabilities Parse(IEnumerable<(string? Type, IEnumerable<string?>? Values)>? options)
    {
        if (options is null) return ReasoningCapabilities.None;

        var hasToggle = false;
        string[]? effortValues = null;
        var hasConflictingEffortValues = false;

        foreach (var (type, rawValues) in options)
        {
            if (string.Equals(type, "toggle", StringComparison.Ordinal))
            {
                hasToggle = true;
                continue;
            }

            if (!string.Equals(type, "effort", StringComparison.Ordinal) || rawValues is null || hasConflictingEffortValues)
            {
                continue;
            }

            var values = rawValues
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value!.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (values.Length == 0) continue;

            if (effortValues is null)
            {
                effortValues = values;
            }
            else if (!effortValues.SequenceEqual(values, StringComparer.Ordinal))
            {
                effortValues = null;
                hasConflictingEffortValues = true;
            }
        }

        // If "none" is already an explicit effort level, avoid duplicating an off switch in UI.
        var supportsToggle = hasToggle &&
            (effortValues is null || !effortValues.Contains("none", StringComparer.OrdinalIgnoreCase));

        return new ReasoningCapabilities(
            supportsToggle,
            effortValues is { Length: > 0 } ? new ValueArray<string>(effortValues) : default);
    }
}