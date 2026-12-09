using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Configuration;
using Riok.Mapperly.Abstractions;

namespace Everywhere.AI;

/// <summary>
/// Identifies the high-level authentication category selected for an assistant configuration.
/// </summary>
public enum AssistantAuthenticationKind
{
    /// <summary>
    /// No user-supplied credential; official configurations authenticate via the Cloud gateway.
    /// </summary>
    None,

    /// <summary>
    /// A reference to an entry in the application's shared API-key store.
    /// </summary>
    ApiKey,

    /// <summary>
    /// A reference to an account managed by a registered <see cref="Authentication.IAuthenticationProvider"/> extension.
    /// </summary>
    External
}

/// <summary>
/// Stores the selected authentication method and its non-secret credential reference.
/// All concrete subtypes are host-owned data models so <c>settings.json</c> never embeds mod CLR types.
/// </summary>
[SettingsSerializedSubtree]
[JsonPolymorphic]
[JsonDerivedType(typeof(NoAuthentication), "none")]
[JsonDerivedType(typeof(ApiKeyAuthentication), "apiKey")]
[JsonDerivedType(typeof(ExternalAuthentication), "external")]
public abstract class AssistantAuthentication : ObservableObject
{
    /// <summary>
    /// Gets the authentication kind represented by this configuration node.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public abstract AssistantAuthenticationKind Kind { get; }
}

/// <summary>
/// Connects without a user-supplied credential.
/// </summary>
public sealed class NoAuthentication : AssistantAuthentication
{
    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override AssistantAuthenticationKind Kind => AssistantAuthenticationKind.None;
}

/// <summary>
/// References a key in the shared API-key store.
/// </summary>
public sealed partial class ApiKeyAuthentication : AssistantAuthentication
{
    /// <summary>
    /// Gets or sets the selected API-key identifier.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Guid ApiKeyId { get; set; }

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override AssistantAuthenticationKind Kind => AssistantAuthenticationKind.ApiKey;
}

/// <summary>
/// References an external account owned by a registered <see cref="Authentication.IAuthenticationProvider"/>.
/// Persists only stable identifiers and a non-secret display-name fallback so disabling or unloading
/// a mod preserves the user's configuration intact.
/// </summary>
public sealed partial class ExternalAuthentication : AssistantAuthentication
{
    /// <summary>
    /// Gets or sets the <see cref="Authentication.IAuthenticationProvider.Id"/> owning this account reference.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial string ProviderId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider-scoped account identifier.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial string AccountId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the last known human-readable account label shown if the provider mod is unloaded.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial string? AccountDisplayName { get; set; }

    /// <summary>
    /// Gets or sets optional non-secret provider parameters.
    /// </summary>
    [ObservableProperty]
    [SettingsItemIgnore]
    public partial JsonObject? Parameters { get; set; }

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override AssistantAuthenticationKind Kind => AssistantAuthenticationKind.External;
}
