using System.Text.Json.Serialization;
using Everywhere.Modding.DevHost;

namespace Everywhere.Mods.Creator;

/// <summary>
/// Source-generated JSON serialization context keeping schema binding and result serialization
/// free of global reflection caches inside the collectible mod assembly.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(CreatorChatPlugin.DevHostAction))]
[JsonSerializable(typeof(CreatorChatPlugin.ModTarget))]
[JsonSerializable(typeof(CreatorChatPlugin.ModAction))]
[JsonSerializable(typeof(CreatorChatPlugin.PrepareModDevEnvResult))]
[JsonSerializable(typeof(CreatorChatPlugin.SdkInfoResult))]
[JsonSerializable(typeof(CreatorChatPlugin.DevHostLaunchResult))]
[JsonSerializable(typeof(CreatorChatPlugin.DevHostStopResult))]
[JsonSerializable(typeof(CreatorChatPlugin.DevHostStatusResult))]
[JsonSerializable(typeof(CreatorChatPlugin.DevHostSessionSummaryResult))]
[JsonSerializable(typeof(CreatorChatPlugin.ManageModListResult))]
[JsonSerializable(typeof(CreatorChatPlugin.ManageModItemResult))]
[JsonSerializable(typeof(CreatorChatPlugin.ManageModOperationResult))]
[JsonSerializable(typeof(ModDevHostStatus))]
[JsonSerializable(typeof(ModDevHostOperationOutcome))]
internal sealed partial class CreatorJsonSerializerContext : JsonSerializerContext;
