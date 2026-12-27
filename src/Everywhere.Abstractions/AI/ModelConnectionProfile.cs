namespace Everywhere.AI;

/// <summary>
/// Immutable effective connection parameters used to send requests to a model endpoint.
/// </summary>
public readonly record struct ModelConnectionProfile(
    ModelProviderSchema Schema,
    string Endpoint,
    OpenAIReasoningToggleFormat OpenAIReasoningToggleFormat = OpenAIReasoningToggleFormat.Auto
);

/// <summary>
/// Optional per-provider or per-model connection overrides layered over a base <see cref="ModelConnectionProfile"/>.
/// </summary>
public readonly record struct ModelConnectionOverrides(
    ModelProviderSchema? Schema = null,
    string? Endpoint = null,
    OpenAIReasoningToggleFormat? OpenAIReasoningToggleFormat = null
)
{
    public static ModelConnectionOverrides None => default;

    /// <summary>
    /// Materializes a concrete connection profile by overlaying non-empty overrides onto <paramref name="defaults"/>.
    /// </summary>
    public ModelConnectionProfile ApplyTo(ModelConnectionProfile defaults) => new(
        Schema ?? defaults.Schema,
        !string.IsNullOrWhiteSpace(Endpoint) ? Endpoint : defaults.Endpoint,
        OpenAIReasoningToggleFormat ?? defaults.OpenAIReasoningToggleFormat);

    /// <summary>
    /// Combines two override layers so non-empty fields from <paramref name="upper"/> take precedence.
    /// </summary>
    public ModelConnectionOverrides Overlay(ModelConnectionOverrides upper) => new(
        upper.Schema ?? Schema,
        !string.IsNullOrWhiteSpace(upper.Endpoint) ? upper.Endpoint : Endpoint,
        upper.OpenAIReasoningToggleFormat ?? OpenAIReasoningToggleFormat);
}
