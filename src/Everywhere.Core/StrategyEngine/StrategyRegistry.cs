namespace Everywhere.StrategyEngine;

/// <summary>
/// Default thread-safe implementation of <see cref="IStrategyRegistry"/> that collects
/// strategies and hooks from DI-injected sources as well as dynamically registered handles.
/// </summary>
public sealed class StrategyRegistry : IStrategyRegistry
{
    /// <inheritdoc />
    public event EventHandler? Changed;

    private readonly Lock _syncRoot = new();
    private readonly List<IStrategyProvider> _providers;
    private readonly List<IStrategyHook> _hooks;

    public StrategyRegistry(IEnumerable<IStrategyProvider> providers, IEnumerable<IStrategyHook>? hooks = null)
    {
        _providers = [.. providers];
        _hooks = hooks is null ? [] : [.. hooks];
    }

    /// <inheritdoc />
    public IDisposable RegisterProvider(IStrategyProvider provider)
    {
        lock (_syncRoot)
        {
            _providers.Add(provider);
        }

        OnChanged();
        return new RegistrationHandle(this, provider);
    }

    /// <inheritdoc />
    public IDisposable RegisterHook(IStrategyHook hook)
    {
        lock (_syncRoot)
        {
            _hooks.Add(hook);
        }

        OnChanged();
        return new RegistrationHandle(this, hook);
    }

    /// <inheritdoc />
    public IEnumerable<Strategy> GetRegisteredStrategies()
    {
        IStrategyProvider[] providers;
        lock (_syncRoot)
        {
            providers = [.. _providers];
        }

        return providers.SelectMany(static p => p.GetStrategies().Select(s => s with
        {
            Id = $"{p.Namespace}.{s.Id}",
            ConfigurationId = $"{p.Namespace}.{p.Id}.{s.Id}"
        }));
    }

    /// <inheritdoc />
    public IEnumerable<IStrategyHook> GetRegisteredHooks()
    {
        IStrategyHook[] hooks;
        IStrategyProvider[] providers;
        lock (_syncRoot)
        {
            hooks = [.. _hooks];
            providers = [.. _providers];
        }

        var uniqueHooks = new List<IStrategyHook>(hooks.Length);
        var seen = new HashSet<IStrategyHook>(ReferenceEqualityComparer.Instance);

        foreach (var hook in hooks)
        {
            if (seen.Add(hook))
            {
                uniqueHooks.Add(hook);
            }
        }

        foreach (var provider in providers)
        {
            if (provider is IStrategyHook providerHook && seen.Add(providerHook))
            {
                uniqueHooks.Add(providerHook);
            }
        }

        return uniqueHooks.AsValueEnumerable().OrderByDescending(static hook => hook.Priority).ToArray();
    }

    private void UnregisterProvider(IStrategyProvider provider)
    {
        bool isRemoved;
        lock (_syncRoot)
        {
            isRemoved = _providers.Remove(provider);
        }

        if (isRemoved)
        {
            OnChanged();
        }
    }

    private void UnregisterHook(IStrategyHook hook)
    {
        bool isRemoved;
        lock (_syncRoot)
        {
            isRemoved = _hooks.Remove(hook);
        }

        if (isRemoved)
        {
            OnChanged();
        }
    }

    private void OnChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class RegistrationHandle : IDisposable
    {
        private readonly bool _isProvider;
        private StrategyRegistry? _owner;
        private object? _target;

        public RegistrationHandle(StrategyRegistry owner, IStrategyProvider provider)
        {
            _owner = owner;
            _target = provider;
            _isProvider = true;
        }

        public RegistrationHandle(StrategyRegistry owner, IStrategyHook hook)
        {
            _owner = owner;
            _target = hook;
            _isProvider = false;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            var target = Interlocked.Exchange(ref _target, null);
            if (owner is null || target is null)
            {
                return;
            }

            if (_isProvider)
            {
                owner.UnregisterProvider((IStrategyProvider)target);
            }
            else
            {
                owner.UnregisterHook((IStrategyHook)target);
            }
        }
    }
}
