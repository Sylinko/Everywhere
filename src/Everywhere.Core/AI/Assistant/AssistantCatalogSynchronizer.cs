using System.Collections.Specialized;
using System.ComponentModel;
using Everywhere.Authentication;
using Everywhere.Cloud;
using Everywhere.Common;
using Everywhere.Configuration;

namespace Everywhere.AI;

/// <summary>
/// Keeps persisted official and preset assistants aligned with the latest matching catalog entry
/// and propagates active <see cref="IAuthenticationProvider"/> capabilities onto user configurations.
/// Missing entries retain their complete historical configuration so the server remains the final
/// authority when a user continues to use an unlisted model.
/// </summary>
public sealed class AssistantCatalogSynchronizer(
    Settings settings,
    AssistantCatalog catalog,
    IPresetModelProvider presetModels,
    IOfficialModelProvider officialModels,
    IAuthenticationProviderRegistry authProviders
) : IAsyncInitializer, IDisposable
{
    private readonly Dictionary<CustomAssistant, AssistantConfiguration> _assistantConfigurations = [];
    private readonly HashSet<IAuthenticationProvider> _subscribedAuthProviders = [];
    private readonly Lock _assistantsLock = new();
    private INotifyCollectionChanged? _collection;
    private int _disposeState;

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Network + 2;

    /// <inheritdoc />
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        settings.Model.PropertyChanged += HandleModelSettingsChanged;
        presetModels.CatalogChanged += HandleCatalogChanged;
        officialModels.CatalogChanged += HandleCatalogChanged;
        authProviders.Changed += HandleAuthProviderRegistryChanged;
        SyncAuthProviderSubscriptions();
        BindCollection();
        SynchronizeAll();
        return Task.CompletedTask;
    }

    #endregion

    private void BindCollection()
    {
        if (_collection is not null) _collection.CollectionChanged -= HandleAssistantsChanged;
        _collection = settings.Model.CustomAssistants;
        _collection.CollectionChanged += HandleAssistantsChanged;

        CustomAssistant[] previous;
        lock (_assistantsLock)
        {
            previous = [.. _assistantConfigurations.Keys];
        }

        foreach (var assistant in previous) UnbindAssistant(assistant);
        foreach (var assistant in settings.Model.CustomAssistants) BindAssistant(assistant);
    }

    private void BindAssistant(CustomAssistant assistant)
    {
        lock (_assistantsLock)
        {
            if (_disposeState != 0 || _assistantConfigurations.ContainsKey(assistant)) return;
            assistant.PropertyChanged += HandleAssistantChanged;
            assistant.Configuration.PropertyChanged += HandleConfigurationChanged;
            _assistantConfigurations[assistant] = assistant.Configuration;
        }
    }

    private void UnbindAssistant(CustomAssistant assistant)
    {
        lock (_assistantsLock)
        {
            if (!_assistantConfigurations.Remove(assistant, out var observedConfig)) return;
            assistant.PropertyChanged -= HandleAssistantChanged;
            observedConfig.PropertyChanged -= HandleConfigurationChanged;
        }
    }

    private void HandleModelSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModelSettings.CustomAssistants)) return;
        BindCollection();
        SynchronizeAll();
    }

    private void HandleAssistantsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposeState) != 0) return;

        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            BindCollection();
            SynchronizeAll();
            return;
        }

        if (e.OldItems is not null)
        {
            foreach (var assistant in e.OldItems.AsValueEnumerable().OfType<CustomAssistant>())
            {
                UnbindAssistant(assistant);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (var assistant in e.NewItems.AsValueEnumerable().OfType<CustomAssistant>())
            {
                BindAssistant(assistant);
                Synchronize(assistant);
            }
        }
    }

    private void HandleAssistantChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(Assistant.Configuration) || sender is not CustomAssistant assistant) return;

        lock (_assistantsLock)
        {
            if (_disposeState == 0 && _assistantConfigurations.TryGetValue(assistant, out var previous))
            {
                previous.PropertyChanged -= HandleConfigurationChanged;
                assistant.Configuration.PropertyChanged += HandleConfigurationChanged;
                _assistantConfigurations[assistant] = assistant.Configuration;
            }
        }

        Synchronize(assistant);
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UserAssistantConfiguration.Authentication) && sender is AssistantConfiguration config)
        {
            catalog.Synchronize(config);
        }
    }

    private void HandleCatalogChanged(object? sender, EventArgs e) => SynchronizeAll(sender);

    private void HandleAuthProviderRegistryChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposeState) != 0) return;
        SyncAuthProviderSubscriptions();
        SynchronizeAll();
    }

    private void SyncAuthProviderSubscriptions()
    {
        var current = authProviders.Providers;
        lock (_assistantsLock)
        {
            if (_disposeState != 0) return;

            foreach (var retired in _subscribedAuthProviders.Where(existing => !current.Contains(existing)).ToArray())
            {
                retired.Changed -= HandleCatalogChanged;
                if (retired is IAccountModelCatalogProvider accountCatalog)
                {
                    accountCatalog.CatalogChanged -= HandleCatalogChanged;
                }

                _subscribedAuthProviders.Remove(retired);
            }

            foreach (var added in current)
            {
                if (_subscribedAuthProviders.Add(added))
                {
                    added.Changed += HandleCatalogChanged;
                    if (added is IAccountModelCatalogProvider accountCatalog)
                    {
                        accountCatalog.CatalogChanged += HandleCatalogChanged;
                    }
                }
            }
        }
    }

    private void SynchronizeAll(object? source = null)
    {
        CustomAssistant[] assistants;
        lock (_assistantsLock)
        {
            if (_disposeState != 0) return;
            assistants = [.. _assistantConfigurations.Keys];
        }

        foreach (var assistant in assistants)
        {
            if (source == presetModels && assistant.Configuration is not PresetAssistantConfiguration) continue;
            if (source == officialModels && assistant.Configuration is not OfficialAssistantConfiguration) continue;
            Synchronize(assistant);
        }
    }

    private void Synchronize(CustomAssistant assistant)
    {
        if (Volatile.Read(ref _disposeState) != 0) return;
        catalog.Synchronize(assistant.Configuration);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        settings.Model.PropertyChanged -= HandleModelSettingsChanged;
        presetModels.CatalogChanged -= HandleCatalogChanged;
        officialModels.CatalogChanged -= HandleCatalogChanged;
        authProviders.Changed -= HandleAuthProviderRegistryChanged;
        _collection?.CollectionChanged -= HandleAssistantsChanged;

        lock (_assistantsLock)
        {
            foreach (var provider in _subscribedAuthProviders)
            {
                provider.Changed -= HandleCatalogChanged;
                if (provider is IAccountModelCatalogProvider accountCatalog)
                {
                    accountCatalog.CatalogChanged -= HandleCatalogChanged;
                }
            }
            _subscribedAuthProviders.Clear();

            foreach (var (assistant, config) in _assistantConfigurations)
            {
                assistant.PropertyChanged -= HandleAssistantChanged;
                config.PropertyChanged -= HandleConfigurationChanged;
            }
            _assistantConfigurations.Clear();
        }
    }
}
