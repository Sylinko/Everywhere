using Everywhere.Web;

namespace Everywhere.Configuration;

/// <summary>
/// Coordinates built-in and dynamic mod web search engine providers, tracking in-flight search leases so collectible mod assemblies can unload cleanly.
/// </summary>
public sealed class WebSearchEngineRegistry : IWebSearchEngineRegistry
{
    /// <inheritdoc />
    public IReadOnlyList<IWebSearchEngineProvider> Providers
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? ProvidersChanged;

    private readonly Lock _gate = new();
    private readonly IWebSearchEngineProvider[] _builtInProviders;
    private readonly Dictionary<string, IWebSearchEngineProvider> _builtInById;
    private readonly List<ProviderRegistration> _dynamicRegistrations = [];
    private readonly Dictionary<string, ProviderRegistration> _dynamicById = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<IWebSearchEngineProvider> _snapshot;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebSearchEngineRegistry"/> class with the host's built-in providers.
    /// </summary>
    /// <param name="settings">Application settings owning built-in provider configurations.</param>
    public WebSearchEngineRegistry(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var builtIn = settings.Plugin.WebSearchEngine.Providers.Values.ToArray();
        var builtInById = new Dictionary<string, IWebSearchEngineProvider>(builtIn.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var provider in builtIn)
        {
            ArgumentNullException.ThrowIfNull(provider);
            ValidateProviderId(provider.Id);

            if (!builtInById.TryAdd(provider.Id, provider))
            {
                throw new InvalidOperationException($"Duplicate built-in web search provider id '{provider.Id}'.");
            }
        }

        _builtInProviders = builtIn;
        _builtInById = builtInById;
        _snapshot = _builtInProviders;
    }

    /// <inheritdoc />
    public IWebSearchEngineProvider? TryGetProvider(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;

        lock (_gate)
        {
            if (_builtInById.TryGetValue(id, out var builtIn))
            {
                return builtIn;
            }

            return _dynamicById.TryGetValue(id, out var registration) ? registration.TryGetProviderLocked() : null;
        }
    }

    /// <inheritdoc />
    public IAsyncDisposable RegisterProvider(IWebSearchEngineProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ValidateProviderId(provider.Id);

        if (string.Equals(provider.Id, WebSearchEngineProviderIds.Official, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Web search provider id '{WebSearchEngineProviderIds.Official}' is reserved.");
        }

        ProviderRegistration registration;
        lock (_gate)
        {
            if (_builtInById.ContainsKey(provider.Id) || _dynamicById.ContainsKey(provider.Id))
            {
                throw new InvalidOperationException($"Web search provider '{provider.Id}' is already registered.");
            }

            registration = new ProviderRegistration(this, provider);
            _dynamicRegistrations.Add(registration);
            _dynamicById.Add(provider.Id, registration);
            RebuildSnapshotLocked();
        }

        NotifyProvidersChanged();
        return registration;
    }

    /// <inheritdoc />
    public IWebSearchEngineConnector? TryCreateConnector(string? id, IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        if (string.IsNullOrWhiteSpace(id)) return null;

        IWebSearchEngineProvider? builtIn;
        ProviderRegistration? registration;
        lock (_gate)
        {
            if (_builtInById.TryGetValue(id, out builtIn))
            {
                registration = null;
            }
            else if (!_dynamicById.TryGetValue(id, out registration))
            {
                return null;
            }
        }

        return builtIn is not null
            ? builtIn.CreateConnector(httpClientFactory)
            : registration?.TryAcquireConnector(httpClientFactory);
    }

    private static void ValidateProviderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("Web search provider id cannot be null or whitespace.", nameof(id));
        }

        if (id.Trim() != id)
        {
            throw new ArgumentException("Web search provider id cannot have leading or trailing whitespace.", nameof(id));
        }
    }

    private void RebuildSnapshotLocked()
    {
        List<IWebSearchEngineProvider> list = [.. _builtInProviders];
        foreach (var registration in _dynamicRegistrations)
        {
            if (registration.TryGetProviderLocked() is { } provider)
            {
                list.Add(provider);
            }
        }

        _snapshot = [.. list];
    }

    private void NotifyProvidersChanged()
    {
        ProvidersChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class ProviderRegistration(WebSearchEngineRegistry owner, IWebSearchEngineProvider provider) : IAsyncDisposable
    {
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string _id = provider.Id;

        private IWebSearchEngineProvider? _provider = provider;
        private bool _isClosed;
        private int _activeCalls;

        internal IWebSearchEngineProvider? TryGetProviderLocked() => _isClosed ? null : _provider;

        internal IWebSearchEngineConnector? TryAcquireConnector(IHttpClientFactory httpClientFactory)
        {
            IWebSearchEngineProvider? activeProvider;
            lock (owner._gate)
            {
                if (_isClosed || _provider is null) return null;

                _activeCalls++;
                activeProvider = _provider;
            }

            try
            {
                var connector = activeProvider.CreateConnector(httpClientFactory);
                return new LeasedWebSearchEngineConnector(connector, this);
            }
            catch
            {
                ReleaseCall();
                throw;
            }
        }

        internal void ReleaseCall()
        {
            lock (owner._gate)
            {
                if (_activeCalls > 0)
                {
                    _activeCalls--;
                }

                if (_isClosed && _activeCalls == 0)
                {
                    _drained.TrySetResult();
                }
            }
        }

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            var shouldNotify = false;
            lock (owner._gate)
            {
                if (!_isClosed)
                {
                    _isClosed = true;
                    _provider = null;
                    owner._dynamicRegistrations.Remove(this);
                    owner._dynamicById.Remove(_id);
                    owner.RebuildSnapshotLocked();
                    shouldNotify = true;

                    if (_activeCalls == 0)
                    {
                        _drained.TrySetResult();
                    }
                }
            }

            if (shouldNotify)
            {
                owner.NotifyProvidersChanged();
            }

            return new ValueTask(_drained.Task);
        }
    }

    private sealed class LeasedWebSearchEngineConnector(
        IWebSearchEngineConnector inner,
        ProviderRegistration registration
    ) : IWebSearchEngineConnector
    {
        private IWebSearchEngineConnector? _inner = inner;
        private ProviderRegistration? _registration = registration;

        public Task<IEnumerable<WebSearchResult>> SearchAsync(
            string query,
            int count,
            CancellationToken cancellationToken = default)
        {
            var connector = Volatile.Read(ref _inner);
            ObjectDisposedException.ThrowIf(connector is null, this);
            return connector.SearchAsync(query, count, cancellationToken);
        }

        public void Dispose()
        {
            var connector = Interlocked.Exchange(ref _inner, null);
            var ownerRegistration = Interlocked.Exchange(ref _registration, null);

            try
            {
                connector?.Dispose();
            }
            finally
            {
                ownerRegistration?.ReleaseCall();
            }
        }
    }
}
