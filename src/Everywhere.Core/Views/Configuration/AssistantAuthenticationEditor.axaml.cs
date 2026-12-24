using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Common;
using Everywhere.Configuration;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Edits <see cref="UserAssistantConfiguration.Authentication"/> for both
/// <see cref="PresetAssistantConfiguration"/> and <see cref="AdvancedAssistantConfiguration"/>.
/// Automatically collapses to a bare credential control when only one authentication method applies,
/// and expands into a segmented method selector + contextual credential card when multiple choices exist.
/// </summary>
public sealed class AssistantAuthenticationEditor : TemplatedControl, ISettingsItemAware
{
    /// <summary>
    /// Represents one selectable authentication option in the method selector.
    /// </summary>
    public sealed record AuthenticationChoice(
        AssistantAuthenticationKind Kind,
        string? ExternalProviderId,
        IDynamicLocaleKey DisplayNameKey,
        bool IsUnavailableFallback = false,
        ColoredIcon? ProviderIcon = null,
        TablerIconKind FallbackIconKind = TablerIconKind.Key)
    {
        public bool HasProviderIcon => ProviderIcon is not null;
    }

    public static readonly DirectProperty<AssistantAuthenticationEditor, bool> ShowMethodSelectorProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, bool>(
            nameof(ShowMethodSelector),
            o => o.ShowMethodSelector);

    public static readonly DirectProperty<AssistantAuthenticationEditor, AuthenticationChoice?> SelectedChoiceProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, AuthenticationChoice?>(
            nameof(SelectedChoice),
            o => o.SelectedChoice,
            (o, v) => o.SelectedChoice = v,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly DirectProperty<AssistantAuthenticationEditor, Control?> ActiveCredentialControlProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, Control?>(
            nameof(ActiveCredentialControl),
            o => o.ActiveCredentialControl);

    public static readonly DirectProperty<AssistantAuthenticationEditor, Control?> SingleMethodControlProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, Control?>(
            nameof(SingleMethodControl),
            o => o.SingleMethodControl);

    public static readonly DirectProperty<AssistantAuthenticationEditor, IDynamicLocaleKey?> CredentialHeaderKeyProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, IDynamicLocaleKey?>(
            nameof(CredentialHeaderKey),
            o => o.CredentialHeaderKey);

    public static readonly DirectProperty<AssistantAuthenticationEditor, IDynamicLocaleKey?> CredentialDescriptionKeyProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, IDynamicLocaleKey?>(
            nameof(CredentialDescriptionKey),
            o => o.CredentialDescriptionKey);

    public static readonly DirectProperty<AssistantAuthenticationEditor, bool> HasCredentialDescriptionProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, bool>(
            nameof(HasCredentialDescription),
            o => o.HasCredentialDescription);

    public static readonly DirectProperty<AssistantAuthenticationEditor, string?> ApiKeyDocumentUrlProperty =
        AvaloniaProperty.RegisterDirect<AssistantAuthenticationEditor, string?>(
            nameof(ApiKeyDocumentUrl),
            o => o.ApiKeyDocumentUrl);

    private static readonly IDynamicLocaleKey ApiKeyChoiceNameKey = new DynamicLocaleKey(LocaleKey.Assistant_Authentication_ApiKey);
    private static readonly IDynamicLocaleKey NoneChoiceNameKey = new DynamicLocaleKey(LocaleKey.Assistant_Authentication_None);
    private static readonly IDynamicLocaleKey ExternalFallbackNameKey = new DynamicLocaleKey(LocaleKey.Assistant_Authentication_ExternalAccountFallback);
    private static readonly IDynamicLocaleKey AuthenticationHeaderKey = new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Header);
    private static readonly IDynamicLocaleKey AuthenticationDescriptionKey = new DynamicLocaleKey(LocaleKey.Assistant_Authentication_Description);
    private static readonly IDynamicLocaleKey ApiKeyHeaderKey = new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Header);
    private static readonly IDynamicLocaleKey ApiKeyDescriptionKey = new DynamicLocaleKey(LocaleKey.Assistant_ApiKey_Description);
    private static readonly IDynamicLocaleKey GetApiKeyTextKey = new DynamicLocaleKey(LocaleKey.Common_ClickToGet);
    private static readonly IDynamicLocaleKey ProviderUnavailableKey = new DynamicLocaleKey(LocaleKey.Authentication_ProviderUnavailable);

    private readonly UserAssistantConfiguration _configuration;
    private readonly Settings _settings;
    private readonly IAuthenticationProviderRegistry _authProviderRegistry;

    private SettingsItem? _ownerSettingsItem;
    private AuthenticationChoice? _selectedChoice;
    private Control? _activeCredentialControl;
    private Control? _singleMethodControl;
    private IDynamicLocaleKey? _credentialHeaderKey;
    private IDynamicLocaleKey? _credentialDescriptionKey;
    private string? _apiKeyDocumentUrl;
    private CredentialBindingKey? _boundKey;
    private bool _showMethodSelector;
    private bool _hasCredentialDescription;
    private bool _isSynchronizing;

    public AssistantAuthenticationEditor(
        UserAssistantConfiguration configuration,
        Settings settings,
        IAuthenticationProviderRegistry authProviderRegistry)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(authProviderRegistry);

        _configuration = configuration;
        _settings = settings;
        _authProviderRegistry = authProviderRegistry;

        Reconcile();
    }

    public UserAssistantConfiguration Configuration => _configuration;

    public ObservableCollection<AuthenticationChoice> Choices { get; } = [];

    public bool ShowMethodSelector
    {
        get => _showMethodSelector;
        private set => SetAndRaise(ShowMethodSelectorProperty, ref _showMethodSelector, value);
    }

    public AuthenticationChoice? SelectedChoice
    {
        get => _selectedChoice;
        set => SetSelectedChoice(value, applyToConfiguration: true);
    }

    public Control? ActiveCredentialControl
    {
        get => _activeCredentialControl;
        private set => SetAndRaise(ActiveCredentialControlProperty, ref _activeCredentialControl, value);
    }

    public Control? SingleMethodControl
    {
        get => _singleMethodControl;
        private set => SetAndRaise(SingleMethodControlProperty, ref _singleMethodControl, value);
    }

    public IDynamicLocaleKey? CredentialHeaderKey
    {
        get => _credentialHeaderKey;
        private set => SetAndRaise(CredentialHeaderKeyProperty, ref _credentialHeaderKey, value);
    }

    public IDynamicLocaleKey? CredentialDescriptionKey
    {
        get => _credentialDescriptionKey;
        private set => SetAndRaise(CredentialDescriptionKeyProperty, ref _credentialDescriptionKey, value);
    }

    public bool HasCredentialDescription
    {
        get => _hasCredentialDescription;
        private set => SetAndRaise(HasCredentialDescriptionProperty, ref _hasCredentialDescription, value);
    }

    public string? ApiKeyDocumentUrl
    {
        get => _apiKeyDocumentUrl;
        private set => SetAndRaise(ApiKeyDocumentUrlProperty, ref _apiKeyDocumentUrl, value);
    }

    /// <inheritdoc />
    public void AttachSettingsItem(SettingsItem? item)
    {
        _ownerSettingsItem = item;
        if (item is not null)
        {
            SyncOwnerSettingsItem(ResolveEffectiveAuthentication());
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _configuration.PropertyChanged += HandleConfigurationChanged;
        _authProviderRegistry.Changed += HandleRegistryChanged;

        Reconcile();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _configuration.PropertyChanged -= HandleConfigurationChanged;
        _authProviderRegistry.Changed -= HandleRegistryChanged;

        base.OnDetachedFromVisualTree(e);
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(UserAssistantConfiguration.Authentication) or
            nameof(AssistantConfiguration.Schema) or
            nameof(AssistantConfiguration.Endpoint) or
            nameof(PresetAssistantConfiguration.ProviderId) or
            nameof(PresetAssistantConfiguration.ModelProviderTemplate) or
            nameof(PresetAssistantConfiguration.ProviderApiKeyUrl))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void HandleRegistryChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.PostOnDemand(Reconcile);
    }

    private void Reconcile()
    {
        _isSynchronizing = true;
        try
        {
            RebuildChoicesIfNeeded();
            ShowMethodSelector = Choices.Count > 1;

            var effectiveAuth = ResolveEffectiveAuthentication();
            var matched = FindMatchingChoice(effectiveAuth);
            SetSelectedChoice(matched, applyToConfiguration: false);

            var control = EnsureCredentialControl(effectiveAuth);
            if (ShowMethodSelector)
            {
                SingleMethodControl = null;
                ActiveCredentialControl = control;
                UpdateCredentialMetadata(effectiveAuth);
            }
            else
            {
                ActiveCredentialControl = null;
                SingleMethodControl = control;
                CredentialHeaderKey = null;
                CredentialDescriptionKey = null;
                HasCredentialDescription = false;
                ApiKeyDocumentUrl = null;
            }

            SyncOwnerSettingsItem(effectiveAuth);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void RebuildChoicesIfNeeded()
    {
        var desired = BuildDesiredChoices();
        if (HaveSameChoices(Choices, desired))
        {
            return;
        }

        Choices.Clear();
        foreach (var choice in desired)
        {
            Choices.Add(choice);
        }
    }

    private static bool HaveSameChoices(IReadOnlyList<AuthenticationChoice> current, IReadOnlyList<AuthenticationChoice> desired)
    {
        if (current.Count != desired.Count)
        {
            return false;
        }

        for (var i = 0; i < current.Count; i++)
        {
            var left = current[i];
            var right = desired[i];
            if (left.Kind != right.Kind ||
                !string.Equals(left.ExternalProviderId, right.ExternalProviderId, StringComparison.Ordinal) ||
                left.IsUnavailableFallback != right.IsUnavailableFallback ||
                left.FallbackIconKind != right.FallbackIconKind ||
                !Equals(left.ProviderIcon, right.ProviderIcon))
            {
                return false;
            }
        }

        return true;
    }

    private (ModelProviderSchema Schema, string? Endpoint, bool AllowNone, bool BuiltInRequiresApiKey, IDynamicLocaleKey? DefaultKeyNameKey)
        ResolveModeContext()
    {
        if (_configuration is PresetAssistantConfiguration preset)
        {
            var template = preset.ModelProviderTemplate;
            var schema = string.IsNullOrWhiteSpace(preset.ModelId) && template is not null ? template.Schema : preset.Schema;
            var endpoint = !string.IsNullOrWhiteSpace(preset.Endpoint) ? preset.Endpoint : template?.Endpoint;
            var requiresApiKey = (template?.Schema ?? schema) != ModelProviderSchema.Ollama;
            return (
                schema,
                endpoint,
                AllowNone: false,
                BuiltInRequiresApiKey: requiresApiKey,
                template?.DisplayNameKey);
        }

        return (_configuration.Schema, _configuration.Endpoint, AllowNone: true, BuiltInRequiresApiKey: true, DefaultKeyNameKey: null);
    }

    private List<AuthenticationChoice> BuildDesiredChoices()
    {
        var (schema, endpoint, allowNone, builtInRequiresApiKey, _) = ResolveModeContext();
        var desired = new List<AuthenticationChoice>();

        if (builtInRequiresApiKey)
        {
            desired.Add(new AuthenticationChoice(
                AssistantAuthenticationKind.ApiKey,
                ExternalProviderId: null,
                ApiKeyChoiceNameKey,
                FallbackIconKind: TablerIconKind.Key));
        }

        var hasAddedCurrentExternal = false;
        if (builtInRequiresApiKey)
        {
            foreach (var provider in _authProviderRegistry.Providers)
            {
                if (!provider.SupportsEndpoint(schema, endpoint))
                {
                    continue;
                }

                desired.Add(new AuthenticationChoice(
                    AssistantAuthenticationKind.External,
                    provider.Id,
                    new FormattedDynamicLocaleKey(LocaleKey.Assistant_Authentication_ExternalAccount, provider.DisplayNameKey),
                    IsUnavailableFallback: false,
                    provider.Icon,
                    TablerIconKind.PlugConnected));

                if (_configuration.Authentication is ExternalAuthentication currentExt &&
                    string.Equals(currentExt.ProviderId, provider.Id, StringComparison.Ordinal))
                {
                    hasAddedCurrentExternal = true;
                }
            }
        }

        if (_configuration.Authentication is ExternalAuthentication ext &&
            !string.IsNullOrWhiteSpace(ext.ProviderId) &&
            !hasAddedCurrentExternal)
        {
            var providerNameKey = ExternalFallbackNameKey;
            ColoredIcon? customIcon = null;
            if (_authProviderRegistry.TryGetProvider(ext.ProviderId, out var provider))
            {
                providerNameKey = provider.DisplayNameKey;
                customIcon = provider.Icon;
            }

            desired.Add(new AuthenticationChoice(
                AssistantAuthenticationKind.External,
                ext.ProviderId,
                new FormattedDynamicLocaleKey(LocaleKey.Assistant_Authentication_ExternalAccount, providerNameKey),
                IsUnavailableFallback: true,
                customIcon,
                TablerIconKind.PlugConnected));
        }

        if (allowNone)
        {
            desired.Add(new AuthenticationChoice(
                AssistantAuthenticationKind.None,
                ExternalProviderId: null,
                NoneChoiceNameKey,
                FallbackIconKind: TablerIconKind.LockOff));
        }

        return desired;
    }

    private AssistantAuthentication ResolveEffectiveAuthentication()
    {
        var (_, _, _, builtInRequiresApiKey, _) = ResolveModeContext();
        if (!builtInRequiresApiKey)
        {
            return new NoAuthentication();
        }

        return _configuration.Authentication;
    }

    private AuthenticationChoice? FindMatchingChoice(AssistantAuthentication authentication) => authentication switch
    {
        ApiKeyAuthentication => Choices.FirstOrDefault(c => c.Kind == AssistantAuthenticationKind.ApiKey),
        ExternalAuthentication ext => Choices.FirstOrDefault(c =>
            c.Kind == AssistantAuthenticationKind.External &&
            string.Equals(c.ExternalProviderId, ext.ProviderId, StringComparison.Ordinal)),
        NoAuthentication when _configuration is AdvancedAssistantConfiguration =>
            Choices.FirstOrDefault(c => c.Kind == AssistantAuthenticationKind.None),
        NoAuthentication => Choices.FirstOrDefault(c => c.Kind == AssistantAuthenticationKind.ApiKey),
        _ => null
    };

    private void SetSelectedChoice(AuthenticationChoice? value, bool applyToConfiguration)
    {
        if (ReferenceEquals(_selectedChoice, value))
        {
            return;
        }

        var oldValue = _selectedChoice;
        _selectedChoice = value;
        RaisePropertyChanged(SelectedChoiceProperty, oldValue, value);

        if (!applyToConfiguration || _isSynchronizing || value is null || value.IsUnavailableFallback)
        {
            return;
        }

        switch (value.Kind)
        {
            case AssistantAuthenticationKind.None:
                _configuration.SelectNoAuthentication();
                break;
            case AssistantAuthenticationKind.ApiKey:
                _configuration.SelectApiKeyAuthentication();
                break;
            case AssistantAuthenticationKind.External when !string.IsNullOrWhiteSpace(value.ExternalProviderId):
                _configuration.SelectExternalAuthentication(value.ExternalProviderId);
                TryAutoSelectSingleAccount(value.ExternalProviderId);
                break;
        }

        Reconcile();
    }

    private void TryAutoSelectSingleAccount(string providerId)
    {
        if (_configuration.Authentication is not ExternalAuthentication ext ||
            !string.Equals(ext.ProviderId, providerId, StringComparison.Ordinal) ||
            !string.IsNullOrWhiteSpace(ext.AccountId) ||
            !_authProviderRegistry.TryGetProvider(providerId, out var authProvider))
        {
            return;
        }

        var accounts = authProvider.ListAccounts();
        var connected = accounts.Where(static a => a.Status == AuthenticationAccountStatus.Connected).ToArray();
        var candidate = connected.Length == 1
            ? connected[0]
            : accounts.Count == 1 ? accounts[0] : null;
        if (candidate is not null)
        {
            ext.AccountId = candidate.Id;
            ext.AccountDisplayName = candidate.DisplayName;
        }
    }

    private Control? EnsureCredentialControl(AssistantAuthentication authentication)
    {
        var (_, _, allowNone, builtInRequiresApiKey, defaultKeyNameKey) = ResolveModeContext();
        if (!builtInRequiresApiKey)
        {
            _boundKey = null;
            return null;
        }

        // Preset built-in templates always render ApiKeyComboBox even if stored JSON had NoAuthentication.
        var useDetachedApiKey = !allowNone && authentication is NoAuthentication;
        var nextKey = new CredentialBindingKey(
            useDetachedApiKey ? null : authentication,
            useDetachedApiKey,
            defaultKeyNameKey);
        if (_boundKey is not null &&
            _boundKey == nextKey &&
            (ActiveCredentialControl ?? SingleMethodControl) is { } existingControl)
        {
            return existingControl;
        }

        _boundKey = nextKey;

        if (useDetachedApiKey)
        {
            var detachedComboBox = new ApiKeyComboBox(_settings.Model.ApiKeys)
            {
                SelectedId = Guid.Empty
            };
            detachedComboBox.PropertyChanged += (_, change) =>
            {
                if (change.Property == ApiKeyComboBox.SelectedIdProperty && change.NewValue is Guid selectedId)
                {
                    _configuration.SelectApiKeyAuthentication(selectedId);
                }
            };
            if (defaultKeyNameKey is not null)
            {
                detachedComboBox[!ApiKeyComboBox.DefaultNameProperty] = defaultKeyNameKey.ToBinding();
            }

            return detachedComboBox;
        }

        return authentication switch
        {
            ApiKeyAuthentication apiKeyAuth => CreateApiKeyComboBox(apiKeyAuth, _settings, defaultKeyNameKey),
            ExternalAuthentication externalAuth => CreateExternalAccountComboBox(externalAuth, _authProviderRegistry, _settings),
            _ => null
        };
    }

    private static ApiKeyComboBox CreateApiKeyComboBox(
        ApiKeyAuthentication apiKeyAuth,
        Settings settings,
        IDynamicLocaleKey? defaultNameKey)
    {
        var comboBox = new ApiKeyComboBox(settings.Model.ApiKeys)
        {
            [!ApiKeyComboBox.SelectedIdProperty] = CompiledBinding.Create(
                static (ApiKeyAuthentication auth) => auth.ApiKeyId,
                source: apiKeyAuth,
                mode: BindingMode.TwoWay)
        };

        if (defaultNameKey is not null)
        {
            comboBox[!ApiKeyComboBox.DefaultNameProperty] = defaultNameKey.ToBinding();
        }

        return comboBox;
    }

    private static AuthenticationAccountComboBox CreateExternalAccountComboBox(
        ExternalAuthentication externalAuth,
        IAuthenticationProviderRegistry authRegistry,
        Settings settings)
    {
        return new AuthenticationAccountComboBox(authRegistry, settings)
        {
            [!AuthenticationAccountComboBox.ProviderIdProperty] = CompiledBinding.Create(
                static (ExternalAuthentication auth) => auth.ProviderId,
                source: externalAuth,
                mode: BindingMode.OneWay),
            [!AuthenticationAccountComboBox.SelectedAccountIdProperty] = CompiledBinding.Create(
                static (ExternalAuthentication auth) => auth.AccountId,
                source: externalAuth,
                mode: BindingMode.TwoWay),
            [!AuthenticationAccountComboBox.SelectedAccountDisplayNameProperty] = CompiledBinding.Create(
                static (ExternalAuthentication auth) => auth.AccountDisplayName,
                source: externalAuth,
                mode: BindingMode.TwoWay)
        };
    }

    private void UpdateCredentialMetadata(AssistantAuthentication authentication)
    {
        var effectiveAuth = _configuration is not PresetAssistantConfiguration
            ? authentication
            : authentication is NoAuthentication ? new ApiKeyAuthentication() : authentication;
        var apiKeyUrl = (_configuration as PresetAssistantConfiguration)?.ProviderApiKeyUrl;

        switch (effectiveAuth)
        {
            case ApiKeyAuthentication:
                CredentialHeaderKey = ApiKeyHeaderKey;
                CredentialDescriptionKey = ApiKeyDescriptionKey;
                HasCredentialDescription = CredentialDescriptionKey is not null;
                ApiKeyDocumentUrl = apiKeyUrl;
                break;
            case ExternalAuthentication ext:
                if (_authProviderRegistry.TryGetProvider(ext.ProviderId, out var provider))
                {
                    CredentialHeaderKey = new FormattedDynamicLocaleKey(
                        LocaleKey.Assistant_Authentication_ExternalAccount,
                        provider.DisplayNameKey);
                    CredentialDescriptionKey = provider.DescriptionKey;
                }
                else
                {
                    CredentialHeaderKey = new FormattedDynamicLocaleKey(
                        LocaleKey.Assistant_Authentication_ExternalAccount,
                        ExternalFallbackNameKey);
                    CredentialDescriptionKey = ProviderUnavailableKey;
                }

                HasCredentialDescription = CredentialDescriptionKey is not null;
                ApiKeyDocumentUrl = null;
                break;
            default:
                CredentialHeaderKey = null;
                CredentialDescriptionKey = null;
                HasCredentialDescription = false;
                ApiKeyDocumentUrl = null;
                break;
        }
    }

    private void SyncOwnerSettingsItem(AssistantAuthentication effectiveAuth)
    {
        if (_ownerSettingsItem is null)
        {
            return;
        }

        if (!ShowMethodSelector && effectiveAuth is ApiKeyAuthentication or NoAuthentication)
        {
            var apiKeyUrl = (_configuration as PresetAssistantConfiguration)?.ProviderApiKeyUrl;
            _ownerSettingsItem.HeaderKey = ApiKeyHeaderKey;
            _ownerSettingsItem.DescriptionKey = ApiKeyDescriptionKey;
            _ownerSettingsItem.DocumentUrl = apiKeyUrl;
            _ownerSettingsItem.DocumentTextKey = apiKeyUrl is not null ? GetApiKeyTextKey : null;
            return;
        }

        _ownerSettingsItem.HeaderKey = AuthenticationHeaderKey;
        _ownerSettingsItem.DescriptionKey = AuthenticationDescriptionKey;
        _ownerSettingsItem.DocumentUrl = null;
        _ownerSettingsItem.DocumentTextKey = null;
    }

    private sealed record CredentialBindingKey(
        AssistantAuthentication? Authentication,
        bool IsDetachedApiKey,
        IDynamicLocaleKey? DefaultKeyNameKey);
}
