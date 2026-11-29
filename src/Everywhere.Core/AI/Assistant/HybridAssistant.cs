using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;

namespace Everywhere.AI;

/// <summary>
/// Represents an assistant selection strategy slot that either inherits/resolves an assistant
/// automatically (<see cref="AutoHybridAssistant"/>), delegates to a user-defined assistant
/// (<see cref="CustomHybridAssistant"/>), or owns a dedicated configuration (<see cref="ManualHybridAssistant"/>).
/// </summary>
[SettingsSerializedSubtree]
[JsonPolymorphic]
[JsonDerivedType(typeof(AutoHybridAssistant), "auto")]
[JsonDerivedType(typeof(CustomHybridAssistant), "custom")]
[JsonDerivedType(typeof(ManualHybridAssistant), "manual")]
public abstract class HybridAssistant : ObservableObject;

/// <summary>
/// Automatically selects or specializes an assistant from the active chat assistant.
/// </summary>
public sealed class AutoHybridAssistant : HybridAssistant;

/// <summary>
/// Delegates to a user-defined <see cref="CustomAssistant"/> identified by <see cref="AssistantId"/>.
/// </summary>
public sealed partial class CustomHybridAssistant : HybridAssistant
{
    [ObservableProperty]
    public partial Guid AssistantId { get; set; }
}

/// <summary>
/// Uses a dedicated standalone <see cref="AI.Assistant"/> configuration owned by this slot.
/// </summary>
public sealed class ManualHybridAssistant : HybridAssistant
{
    /// <summary>
    /// Gets or sets the dedicated assistant configuration used by this slot.
    /// </summary>
    public Assistant Assistant
    {
        get;
        // Guard against deserializing null from malformed settings JSON.
        // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        set => SetProperty(ref field, value ?? new Assistant());
    } = new();
}
