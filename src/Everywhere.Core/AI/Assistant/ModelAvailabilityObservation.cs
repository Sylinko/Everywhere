using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Authentication;
using Everywhere.Cloud;

namespace Everywhere.AI;

/// <summary>
/// Tracks model availability for one fixed configuration instance.
/// </summary>
/// <remarks>
/// The observation only evaluates existing catalog state. It does not refresh a catalog, schedule
/// time-based updates, or marshal notifications to a particular synchronization context.
/// </remarks>
public sealed partial class ModelAvailabilityObservation : ObservableObject, IDisposable
{
    [ObservableProperty]
    public partial ModelAvailability Value { get; private set; } = new(ModelAvailabilityKind.None, null, null);

    private readonly Lock _subscriptionGate = new();
    private readonly AssistantCatalog _catalog;
    private readonly AssistantConfiguration _configuration;
    private readonly IPresetModelProvider _presetModels;
    private readonly IOfficialModelProvider _officialModels;
    private readonly IAuthenticationProviderRegistry _authProviders;
    private IAuthenticationProvider? _observedAuthProvider;
    private IAccountModelCatalogProvider? _observedAccountCatalog;
    private AssistantAuthentication? _observedAuthentication;
    private bool _isDisposed;

    internal ModelAvailabilityObservation(
        AssistantCatalog catalog,
        AssistantConfiguration configuration,
        IPresetModelProvider presetModels,
        IOfficialModelProvider officialModels,
        IAuthenticationProviderRegistry authProviders)
    {
        _catalog = catalog;
        _configuration = configuration;
        _presetModels = presetModels;
        _officialModels = officialModels;
        _authProviders = authProviders;

        configuration.PropertyChanged += HandleConfigurationChanged;
        if (configuration is UserAssistantConfiguration userConfig)
        {
            SubscribeAuthentication(userConfig.Authentication);
        }

        switch (configuration)
        {
            case OfficialAssistantConfiguration:
                officialModels.CatalogChanged += HandleCatalogChanged;
                officialModels.PropertyChanged += HandleOfficialModelsChanged;
                break;
            case PresetAssistantConfiguration:
                presetModels.CatalogChanged += HandleCatalogChanged;
                _authProviders.Changed += HandleAuthRegistryChanged;
                AttachAuthProviderSubscription();
                break;
        }

        Update();
    }

    /// <summary>
    /// Re-evaluates availability, including time-dependent deprecation state.
    /// </summary>
    public void Update()
    {
        if (_isDisposed) return;
        Value = _catalog.EvaluateAvailability(_configuration, DateOnly.FromDateTime(DateTime.Now));
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed) return;

        if (e.PropertyName == nameof(UserAssistantConfiguration.Authentication) &&
            _configuration is UserAssistantConfiguration userConfig)
        {
            SubscribeAuthentication(userConfig.Authentication);
            AttachAuthProviderSubscription();
            Update();
            return;
        }

        if (e.PropertyName == nameof(PresetAssistantConfiguration.ProviderId))
        {
            Update();
            return;
        }

        if (e.PropertyName is nameof(AssistantConfiguration.ModelId) or nameof(AssistantConfiguration.DeprecationDate))
        {
            Update();
        }
    }

    private void SubscribeAuthentication(AssistantAuthentication authentication)
    {
        lock (_subscriptionGate)
        {
            if (_isDisposed) return;

            if (_observedAuthentication is not null)
            {
                _observedAuthentication.PropertyChanged -= HandleAuthenticationPropertyChanged;
            }

            _observedAuthentication = authentication;
            _observedAuthentication.PropertyChanged += HandleAuthenticationPropertyChanged;
        }
    }

    private void HandleAuthenticationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isDisposed) return;

        if (e.PropertyName is nameof(ExternalAuthentication.ProviderId) or nameof(ExternalAuthentication.AccountId))
        {
            AttachAuthProviderSubscription();
            Update();
        }
    }

    private void HandleAuthRegistryChanged(object? sender, EventArgs e)
    {
        if (_isDisposed) return;

        AttachAuthProviderSubscription();
        Update();
    }

    private void AttachAuthProviderSubscription()
    {
        lock (_subscriptionGate)
        {
            if (_isDisposed) return;

            if (_observedAccountCatalog is not null)
            {
                _observedAccountCatalog.CatalogChanged -= HandleCatalogChanged;
                _observedAccountCatalog = null;
            }

            if (_observedAuthProvider is not null)
            {
                _observedAuthProvider.Changed -= HandleCatalogChanged;
                _observedAuthProvider = null;
            }

            if (_configuration is PresetAssistantConfiguration { Authentication: ExternalAuthentication ext } &&
                _authProviders.TryGetProvider(ext.ProviderId, out var provider))
            {
                _observedAuthProvider = provider;
                _observedAuthProvider.Changed += HandleCatalogChanged;

                if (provider is IAccountModelCatalogProvider accountCatalog)
                {
                    _observedAccountCatalog = accountCatalog;
                    _observedAccountCatalog.CatalogChanged += HandleCatalogChanged;
                }
            }
        }
    }

    private void HandleCatalogChanged(object? sender, EventArgs e) => Update();

    private void HandleOfficialModelsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(IOfficialModelProvider.AccessStatus)) Update();
    }

    public void Dispose()
    {
        lock (_subscriptionGate)
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _configuration.PropertyChanged -= HandleConfigurationChanged;
            if (_observedAuthentication is not null)
            {
                _observedAuthentication.PropertyChanged -= HandleAuthenticationPropertyChanged;
                _observedAuthentication = null;
            }

            if (_observedAccountCatalog is not null)
            {
                _observedAccountCatalog.CatalogChanged -= HandleCatalogChanged;
                _observedAccountCatalog = null;
            }

            if (_observedAuthProvider is not null)
            {
                _observedAuthProvider.Changed -= HandleCatalogChanged;
                _observedAuthProvider = null;
            }
        }

        switch (_configuration)
        {
            case OfficialAssistantConfiguration:
                _officialModels.CatalogChanged -= HandleCatalogChanged;
                _officialModels.PropertyChanged -= HandleOfficialModelsChanged;
                break;
            case PresetAssistantConfiguration:
                _presetModels.CatalogChanged -= HandleCatalogChanged;
                _authProviders.Changed -= HandleAuthRegistryChanged;
                break;
        }
    }
}
