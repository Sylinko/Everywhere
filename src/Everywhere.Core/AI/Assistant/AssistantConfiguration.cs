using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Common;
using Everywhere.Configuration;
using Riok.Mapperly.Abstractions;

namespace Everywhere.AI;

/// <summary>
/// Self-contained model and connection configuration. Loading it never requires a model catalog or loaded mods.
/// </summary>
[SettingsSerializedSubtree]
[JsonPolymorphic]
[JsonDerivedType(typeof(OfficialAssistantConfiguration), "official")]
[JsonDerivedType(typeof(PresetAssistantConfiguration), "preset")]
[JsonDerivedType(typeof(AdvancedAssistantConfiguration), "advanced")]
public abstract partial class AssistantConfiguration : ObservableValidator, IModelDefinition, IHaveSettingsItems, ISyncRoot
{
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [CustomValidation(typeof(AssistantConfiguration), nameof(ValidateEndpoint))]
    [SettingsItemIgnore]
    public partial string? Endpoint { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_Schema_Header, LocaleKey.Assistant_Schema_Description)]
    [SettingsItem(Group = "_", Index = 1)]
    public partial ModelProviderSchema Schema { get; set; }

    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Required, MinLength(1)]
    [DynamicLocaleKey(LocaleKey.Assistant_ModelId_Header, LocaleKey.Assistant_ModelId_Description)]
    [SettingsItem(Group = "_", Index = 3)]
    public partial string? ModelId { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial string? Name { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_SupportsToolCall_Header, LocaleKey.Assistant_SupportsToolCall_Description)]
    [SettingsItem(Group = "_", Index = 5)]
    public partial bool SupportsToolCall { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Modalities InputModalities { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial Modalities OutputModalities { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_ContextLimit_Header, LocaleKey.Assistant_ContextLimit_Description)]
    [SettingsIntegerItem(IsSliderVisible = false, Group = "_", Index = 6)]
    public partial int ContextLimit { get; set; }

    [ObservableProperty]
    [DynamicLocaleKey(LocaleKey.Assistant_OutputLimit_Header, LocaleKey.Assistant_OutputLimit_Description)]
    [SettingsIntegerItem(IsSliderVisible = false, Group = "_", Index = 7)]
    public partial int OutputLimit { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial ModelSpecializations Specializations { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial DateOnly? DeprecationDate { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial DateOnly? ReleaseDate { get; set; }

    [ObservableProperty]
    [SettingsItemIgnore]
    public partial DateOnly? KnowledgeCutoff { get; set; }

    /// <summary>
    /// Gets catalog-provided reasoning capabilities for the selected model. This runtime metadata is
    /// copied into request snapshots and is not persisted with assistant configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    public ReasoningCapabilities DefaultReasoningCapabilities
    {
        get;
        set
        {
            if (field == value) return;

            field = value;
            _defaultReasoningEffortValues = value.EffortValues.Count > 0 ? [.. value.EffortValues] : null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DefaultReasoningEffortValues));
        }
    }

    /// <summary>
    /// Gets catalog-provided reasoning effort choices for the selected model.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public IReadOnlyList<string>? DefaultReasoningEffortValues => _defaultReasoningEffortValues;

    /// <summary>
    /// Gets catalog-provided default OpenAI reasoning toggle format for the selected model.
    /// <see langword="null"/> indicates no catalog default has been applied yet; an explicit
    /// <see cref="OpenAIReasoningToggleFormat.Auto"/> prevents falling back to static seeds.
    /// This runtime metadata is copied into request snapshots and is not persisted.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    public OpenAIReasoningToggleFormat? DefaultOpenAIReasoningToggleFormat { get; set; }

    /// <summary>
    /// Gets whether the endpoint field is editable by the user for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual bool HasEditableEndpoint => false;

    /// <summary>
    /// Gets whether custom HTTP request headers are supported for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual bool SupportsCustomRequestHeaders => true;

    /// <summary>
    /// Gets whether sampling parameters (such as temperature and top-p) are supported for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual bool SupportsSamplingParameters => true;

    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public abstract SettingsItems SettingsItems { get; }

    private string[]? _defaultReasoningEffortValues;
    private int _suppressSchemaSideEffectsCount;

    /// <summary>Applies the selected model, or clears model metadata when the new provider has no models.</summary>
    /// <remarks>The caller must hold this configuration's synchronization lock.</remarks>
    public void Apply(ModelDefinitionTemplate? model)
    {
        ModelId = model?.ModelId;
        Name = model?.Name;
        SupportsToolCall = model?.SupportsToolCall ?? false;
        InputModalities = model?.InputModalities ?? Modalities.None;
        OutputModalities = model?.OutputModalities ?? Modalities.None;
        ContextLimit = model?.ContextLimit ?? 0;
        OutputLimit = model?.OutputLimit ?? 0;
        Specializations = model?.Specializations ?? ModelSpecializations.Default;
        DeprecationDate = model?.DeprecationDate;
        ReleaseDate = model?.ReleaseDate;
        KnowledgeCutoff = model?.KnowledgeCutoff;
        DefaultReasoningCapabilities = model?.ReasoningCapabilities ?? ReasoningCapabilities.None;
    }

    /// <summary>
    /// Applies model metadata and connection fields together, deferring schema-change side effects
    /// until all properties reflect the target model so reentrant synchronization cannot roll state back.
    /// </summary>
    /// <remarks>The caller must hold this configuration's synchronization lock.</remarks>
    public void Apply(ModelDefinitionTemplate? model, ModelConnectionProfile connection)
    {
        var previousSchema = Schema;
        _suppressSchemaSideEffectsCount++;
        try
        {
            Apply(model);
            ApplyConnectionCore(connection);
        }
        finally
        {
            _suppressSchemaSideEffectsCount--;
        }

        if (_suppressSchemaSideEffectsCount == 0 && previousSchema != Schema)
        {
            OnSchemaModified(previousSchema, Schema);
        }
    }

    public ModelDefinitionTemplate ToTemplate() => new()
    {
        ModelId = ModelId ?? string.Empty,
        Name = Name ?? ModelId,
        SupportsToolCall = SupportsToolCall,
        InputModalities = InputModalities,
        OutputModalities = OutputModalities,
        ContextLimit = ContextLimit,
        OutputLimit = OutputLimit,
        Specializations = Specializations,
        DeprecationDate = DeprecationDate,
        ReleaseDate = ReleaseDate,
        KnowledgeCutoff = KnowledgeCutoff,
        SupportsReasoningToggle = DefaultReasoningCapabilities.SupportsToggle,
        ReasoningEffortValues = DefaultReasoningCapabilities.EffortValues
    };

    public bool Validate()
    {
        ValidateAllProperties();
        return !HasErrors;
    }

    public void Apply(AssistantCatalogItem catalogItem) =>
        Apply(catalogItem.Model, catalogItem.Connection);

    /// <summary>
    /// Writes connection fields during <see cref="Apply(ModelDefinitionTemplate?, ModelConnectionProfile)"/>.
    /// </summary>
    protected virtual void ApplyConnectionCore(ModelConnectionProfile connection)
    {
        Schema = connection.Schema;
        DefaultOpenAIReasoningToggleFormat = connection.OpenAIReasoningToggleFormat;
    }

    public static ValidationResult? ValidateEndpoint(string? endpoint, ValidationContext context)
    {
        if (context.ObjectInstance is not AssistantConfiguration { HasEditableEndpoint: true })
        {
            return ValidationResult.Success;
        }

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return new ValidationResult(LocaleKey.ValidationErrorMessage_Required.I18N());
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new ValidationResult(LocaleKey.AdvancedAssistantConfigurator_InvalidEndpoint.I18N());
        }

        return ValidationResult.Success;
    }

    /// <summary>
    /// Called by schema updates so subclasses managing credentials can adapt to schema changes.
    /// </summary>
    protected virtual void OnSchemaModified(ModelProviderSchema oldValue, ModelProviderSchema newValue) { }

    /// <summary>
    /// Called when <see cref="ModelId"/> changes so subclasses can refresh model-dependent metadata.
    /// </summary>
    protected virtual void OnModelIdModified(string? oldValue, string? newValue) { }

    partial void OnSchemaChanged(ModelProviderSchema oldValue, ModelProviderSchema newValue)
    {
        if (_suppressSchemaSideEffectsCount == 0)
        {
            OnSchemaModified(oldValue, newValue);
        }
    }

    partial void OnModelIdChanged(string? oldValue, string? newValue) =>
        OnModelIdModified(oldValue, newValue);
}

/// <summary>
/// Intermediate base class for user-configured assistants (preset and advanced) that carry
/// credential references. Official gateway configurations do not carry user credentials.
/// </summary>
public abstract class UserAssistantConfiguration
    : AssistantConfiguration, IJsonOnDeserializing, IJsonOnDeserialized
{
    private AssistantAuthentication _authentication = new ApiKeyAuthentication();
    private ApiKeyAuthentication? _apiKeyDraft;
    private readonly Dictionary<string, ExternalAuthentication> _externalDrafts = new(StringComparer.Ordinal);
    private bool _isDeserializing;

    /// <summary>
    /// Gets or sets the polymorphic authentication reference for this assistant configuration.
    /// Secrets remain in OS credential storage or mod-isolated encrypted stores, never in <c>settings.json</c>.
    /// </summary>
    [AllowNull]
    [SettingsItemIgnore]
    public AssistantAuthentication Authentication
    {
        get => _authentication;
        set
        {
            value ??= new ApiKeyAuthentication();
            if (ReferenceEquals(_authentication, value)) return;

            if (!_isDeserializing)
            {
                SaveAuthenticationDraft(_authentication);
            }

            _authentication = value;
            OnPropertyChanged();
        }
    }

    /// <inheritdoc />
    public void OnDeserializing() => _isDeserializing = true;

    /// <inheritdoc />
    public void OnDeserialized() => _isDeserializing = false;

    /// <summary>
    /// Returns the selected API key identifier if <see cref="Authentication"/> is <see cref="ApiKeyAuthentication"/>;
    /// otherwise <see cref="Guid.Empty"/>.
    /// </summary>
    public Guid GetApiKeyId() => Authentication is ApiKeyAuthentication apiKey ? apiKey.ApiKeyId : Guid.Empty;

    /// <summary>
    /// Selects <see cref="NoAuthentication"/> while retaining drafts for other authentication methods.
    /// </summary>
    public void SelectNoAuthentication()
    {
        if (Authentication is NoAuthentication) return;
        Authentication = new NoAuthentication();
    }

    /// <summary>
    /// Selects <see cref="ApiKeyAuthentication"/>, restoring any in-memory draft or applying <paramref name="apiKeyId"/>.
    /// </summary>
    public void SelectApiKeyAuthentication(Guid? apiKeyId = null)
    {
        if (Authentication is ApiKeyAuthentication existing)
        {
            if (apiKeyId is { } id) existing.ApiKeyId = id;
            return;
        }

        var next = _apiKeyDraft ?? new ApiKeyAuthentication();
        if (apiKeyId is { } explicitId)
        {
            next.ApiKeyId = explicitId;
        }

        Authentication = next;
    }

    /// <summary>
    /// Selects <see cref="ExternalAuthentication"/> for <paramref name="providerId"/>,
    /// restoring any saved draft or initializing it.
    /// </summary>
    public void SelectExternalAuthentication(string providerId, string? accountId = null, string? accountDisplayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        if (Authentication is ExternalAuthentication existing &&
            string.Equals(existing.ProviderId, providerId, StringComparison.Ordinal))
        {
            if (accountId is not null) existing.AccountId = accountId;
            if (accountDisplayName is not null) existing.AccountDisplayName = accountDisplayName;
            return;
        }

        var next = _externalDrafts.TryGetValue(providerId, out var draft)
            ? draft
            : new ExternalAuthentication { ProviderId = providerId };
        if (accountId is not null) next.AccountId = accountId;
        if (accountDisplayName is not null) next.AccountDisplayName = accountDisplayName;

        Authentication = next;
    }

    /// <inheritdoc />
    protected override void OnSchemaModified(ModelProviderSchema oldValue, ModelProviderSchema newValue)
    {
        if (_isDeserializing) return;

        if (newValue == ModelProviderSchema.Ollama)
        {
            SelectNoAuthentication();
            return;
        }

        if (oldValue == ModelProviderSchema.Ollama && Authentication is NoAuthentication)
        {
            Authentication = _apiKeyDraft ?? new ApiKeyAuthentication();
        }
    }

    /// <summary>
    /// Cached custom-header permission propagated from the active <see cref="Authentication.IAuthenticationProvider"/>.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    internal bool AuthSupportsCustomRequestHeaders
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnPropertyChanged(nameof(SupportsCustomRequestHeaders));
        }
    } = true;

    /// <summary>
    /// Cached sampling-parameter permission propagated from the active <see cref="Authentication.IAuthenticationProvider"/>.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    internal bool AuthSupportsSamplingParameters
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            OnPropertyChanged(nameof(SupportsSamplingParameters));
        }
    } = true;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool SupportsCustomRequestHeaders => AuthSupportsCustomRequestHeaders;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool SupportsSamplingParameters => AuthSupportsSamplingParameters;

    /// <summary>
    /// Gets the effective protocol schema used to match external authentication providers.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual ModelProviderSchema AuthenticationSchema => Schema;

    /// <summary>
    /// Gets the effective API endpoint used to match external authentication providers.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual string? AuthenticationEndpoint => Endpoint;

    /// <summary>
    /// Gets whether <see cref="NoAuthentication"/> is offered as an explicit choice in the authentication editor.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual bool CanUseNoAuthentication => true;

    /// <summary>
    /// Gets whether built-in API key authentication is supported and shown for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual bool HasBuiltInApiKey => true;

    /// <summary>
    /// Gets the optional localized default name suggested when creating a new API key for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual IDynamicLocaleKey? DefaultApiKeyNameKey => null;

    /// <summary>
    /// Gets the optional URL where users can obtain or manage an API key for this configuration.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public virtual string? AuthenticationApiKeyUrl => null;

    private void SaveAuthenticationDraft(AssistantAuthentication current)
    {
        switch (current)
        {
            case ApiKeyAuthentication apiKey:
                _apiKeyDraft = apiKey;
                break;
            case ExternalAuthentication external when !string.IsNullOrWhiteSpace(external.ProviderId):
                _externalDrafts[external.ProviderId] = external;
                break;
        }
    }
}

[GeneratedSettingsItems(IncludeInheritedMembers = false)]
public sealed partial class OfficialAssistantConfiguration : AssistantConfiguration
{
    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool SupportsCustomRequestHeaders => false;
}

[GeneratedSettingsItems(IncludeInheritedMembers = false)]
public sealed partial class PresetAssistantConfiguration : UserAssistantConfiguration
{
    [ObservableProperty]
    [SettingsItemIgnore]
    [NotifyPropertyChangedFor(nameof(PresetProvider))]
    [NotifyPropertyChangedFor(nameof(ProviderWebsiteUrl))]
    [NotifyPropertyChangedFor(nameof(ProviderApiKeyUrl))]
    [NotifyPropertyChangedFor(nameof(ProviderDocumentationUrl))]
    [NotifyPropertyChangedFor(nameof(AuthenticationSchema))]
    [NotifyPropertyChangedFor(nameof(HasAuthentication))]
    public partial string? ProviderId { get; set; }

    /// <summary>
    /// Gets or sets the latest catalog-resolved provider metadata for <see cref="ProviderId"/>.
    /// Runtime-only so dynamic cloud metadata updates URLs and icons without persisting stale copies.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    internal PresetProvider? CatalogProvider
    {
        get => _catalogProvider;
        set
        {
            if (Equals(_catalogProvider, value)) return;

            _catalogProvider = value;
            OnPropertyChanged(nameof(PresetProvider));
            OnPropertyChanged(nameof(ProviderWebsiteUrl));
            OnPropertyChanged(nameof(ProviderApiKeyUrl));
            OnPropertyChanged(nameof(ProviderDocumentationUrl));
            OnPropertyChanged(nameof(AuthenticationSchema));
            OnPropertyChanged(nameof(HasAuthentication));
        }
    }

    private PresetProvider? _catalogProvider;

    /// <summary>
    /// Gets whether the active model schema requires user authentication UI.
    /// </summary>
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public bool HasAuthentication => AuthenticationSchema != ModelProviderSchema.Ollama;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override ModelProviderSchema AuthenticationSchema =>
        string.IsNullOrWhiteSpace(ModelId) && PresetProvider is { } provider ? provider.Schema : Schema;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override string? AuthenticationEndpoint =>
        !string.IsNullOrWhiteSpace(Endpoint) ? Endpoint : PresetProvider?.Endpoint;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool CanUseNoAuthentication => false;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool HasBuiltInApiKey => HasAuthentication;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override IDynamicLocaleKey? DefaultApiKeyNameKey => PresetProvider?.DisplayNameKey;

    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override string? AuthenticationApiKeyUrl => ProviderApiKeyUrl;

    partial void OnProviderIdChanged(string? oldValue, string? newValue)
    {
        if (!string.Equals(oldValue, newValue, StringComparison.Ordinal) &&
            !string.Equals(_catalogProvider?.Id, newValue, StringComparison.Ordinal))
        {
            _catalogProvider = null;
        }
    }

    /// <inheritdoc />
    protected override void OnModelIdModified(string? oldValue, string? newValue)
    {
        base.OnModelIdModified(oldValue, newValue);
        if (string.IsNullOrWhiteSpace(oldValue) != string.IsNullOrWhiteSpace(newValue))
        {
            OnPropertyChanged(nameof(AuthenticationSchema));
            OnPropertyChanged(nameof(HasAuthentication));
        }
    }

    /// <inheritdoc />
    protected override void OnSchemaModified(ModelProviderSchema oldValue, ModelProviderSchema newValue)
    {
        base.OnSchemaModified(oldValue, newValue);
        OnPropertyChanged(nameof(AuthenticationSchema));
        OnPropertyChanged(nameof(HasAuthentication));
    }

    /// <inheritdoc />
    protected override void ApplyConnectionCore(ModelConnectionProfile connection)
    {
        base.ApplyConnectionCore(connection);
        Endpoint = connection.Endpoint;
    }
}

[GeneratedSettingsItems]
public sealed partial class AdvancedAssistantConfiguration : UserAssistantConfiguration
{
    /// <inheritdoc />
    [JsonIgnore]
    [SettingsItemIgnore]
    [MapperIgnore]
    public override bool HasEditableEndpoint => true;
}
