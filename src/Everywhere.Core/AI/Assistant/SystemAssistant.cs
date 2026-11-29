namespace Everywhere.AI;

/// <summary>
/// Associates a system assistant's required <see cref="ModelSpecializations"/>
/// with its current polymorphic <see cref="AI.HybridAssistant"/> selection strategy.
/// </summary>
public sealed class SystemAssistant(ModelSpecializations requiredSpecializations)
{
    /// <summary>
    /// Gets the model specializations required by this system assistant slot.
    /// </summary>
    public ModelSpecializations RequiredSpecializations { get; } = requiredSpecializations;

    /// <summary>
    /// Gets or sets the current assistant selection strategy for this slot.
    /// </summary>
    public HybridAssistant HybridAssistant { get; set; } = new AutoHybridAssistant();
}
