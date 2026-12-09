using System.Diagnostics.CodeAnalysis;
using Everywhere.Modding.Abstractions;

namespace Everywhere.Authentication;

/// <summary>
/// Manages mod-contributed <see cref="IAuthenticationProvider"/> registrations with clean unload reversal.
/// </summary>
public sealed class AuthenticationProviderRegistry : IAuthenticationProviderRegistry
{
    /// <inheritdoc />
    public IReadOnlyList<IAuthenticationProvider> Providers
    {
        get
        {
            lock (_gate)
            {
                return _registrations.Values.AsValueEnumerable().Select(static r => r.TryGetActive()).OfType<IAuthenticationProvider>().ToArray();
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public bool TryGetProvider(string? providerId, [NotNullWhen(true)] out IAuthenticationProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            provider = null;
            return false;
        }

        lock (_gate)
        {
            if (_registrations.TryGetValue(providerId, out var registration) && registration.TryGetActive() is { } active)
            {
                provider = active;
                return true;
            }
        }

        provider = null;
        return false;
    }

    /// <inheritdoc />
    public IAsyncDisposable Register(IModContext context, IAuthenticationProvider provider)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id);

        Registration registration;
        lock (_gate)
        {
            context.Stopping.ThrowIfCancellationRequested();
            registration = new Registration(this, context, provider.Id, provider);
            if (!_registrations.TryAdd(provider.Id, registration))
            {
                throw new InvalidOperationException($"Authentication provider '{provider.Id}' is already registered.");
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return registration;
    }

    private sealed class Registration(
        AuthenticationProviderRegistry owner,
        IModContext context,
        string id,
        IAuthenticationProvider provider
    ) : IAsyncDisposable
    {
        private IModContext? _context = context;
        private IAuthenticationProvider? _provider = provider;

        public IAuthenticationProvider? TryGetActive() =>
            _context?.Stopping.IsCancellationRequested is false ? _provider : null;

        public ValueTask DisposeAsync()
        {
            var removed = false;
            lock (owner._gate)
            {
                if (_context is null && _provider is null)
                {
                    return ValueTask.CompletedTask;
                }

                _context = null;
                _provider = null;
                if (owner._registrations.TryGetValue(id, out var current) && ReferenceEquals(current, this))
                {
                    owner._registrations.Remove(id);
                    removed = true;
                }
            }

            if (removed)
            {
                owner.Changed?.Invoke(owner, EventArgs.Empty);
            }

            return ValueTask.CompletedTask;
        }
    }
}
