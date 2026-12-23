using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;
using Everywhere.Modding.Abstractions;

namespace Everywhere.Chat;

/// <summary>
/// Manages mod-contributed <see cref="IModAttachmentHandler"/> registrations with clean hot-unload reversal.
/// </summary>
public sealed class ModAttachmentRegistry : IModAttachmentRegistry
{
    /// <inheritdoc />
    public event EventHandler<ModAttachmentRegistryChangedEventArgs>? Changed;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string GetTypeId(IModContext context, string localTypeId)
    {
        ArgumentNullException.ThrowIfNull(context);
        return FormatTypeId(context.ModId, localTypeId);
    }

    /// <inheritdoc />
    public bool TryGetHandler(string? typeId, [NotNullWhen(true)] out IModAttachmentHandler? handler)
    {
        if (string.IsNullOrWhiteSpace(typeId))
        {
            handler = null;
            return false;
        }

        lock (_gate)
        {
            if (_registrations.TryGetValue(typeId, out var registration) && registration.TryGetActive() is { } active)
            {
                handler = active;
                return true;
            }
        }

        handler = null;
        return false;
    }

    /// <inheritdoc />
    public IAsyncDisposable Register(IModContext context, IModAttachmentHandler handler)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(handler);

        var typeId = FormatTypeId(context.ModId, handler.LocalTypeId);
        Registration registration;
        lock (_gate)
        {
            context.Stopping.ThrowIfCancellationRequested();
            registration = new Registration(this, context, typeId, handler);
            if (!_registrations.TryAdd(typeId, registration))
            {
                throw new InvalidOperationException($"Mod attachment handler '{typeId}' is already registered.");
            }
        }

        var args = new ModAttachmentRegistryChangedEventArgs(typeId, isRegistered: true);
        if (Application.Current is not null)
        {
            Dispatcher.UIThread.PostOnDemand(() => RaiseChanged(args));
        }
        else
        {
            RaiseChanged(args);
        }

        return registration;
    }

    internal static string FormatTypeId(string modId, string localTypeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(localTypeId);

        if (localTypeId.Contains(':') || HasWhiteSpace(localTypeId))
        {
            throw new ArgumentException(
                "LocalTypeId must not contain whitespace or ':'.",
                nameof(localTypeId));
        }

        return $"{modId}:{localTypeId}";
    }

    private static bool HasWhiteSpace(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                return true;
            }
        }

        return false;
    }

    private void RaiseChanged(ModAttachmentRegistryChangedEventArgs args) => Changed?.Invoke(this, args);

    private sealed class Registration(
        ModAttachmentRegistry owner,
        IModContext context,
        string typeId,
        IModAttachmentHandler handler
    ) : IAsyncDisposable
    {
        private IModContext? _context = context;
        private IModAttachmentHandler? _handler = handler;
        private Task? _closure;

        public IModAttachmentHandler? TryGetActive() =>
            _context?.Stopping.IsCancellationRequested is false ? _handler : null;

        public ValueTask DisposeAsync()
        {
            lock (owner._gate)
            {
                if (_closure is not null) return new ValueTask(_closure);

                var isExiting = _context?.StopReason == ModStopReason.Exit;
                _context = null;
                _handler = null;
                owner._registrations.Remove(typeId);

                if (isExiting || owner.Changed is null)
                {
                    _closure = Task.CompletedTask;
                }
                else
                {
                    var args = new ModAttachmentRegistryChangedEventArgs(typeId, isRegistered: false);
                    _closure = Application.Current is not null && !Dispatcher.UIThread.CheckAccess()
                        ? Dispatcher.UIThread.InvokeAsync(() => owner.RaiseChanged(args)).GetTask()
                        : NotifySynchronously(owner, args);
                }

                return new ValueTask(_closure);
            }
        }

        private static Task NotifySynchronously(ModAttachmentRegistry owner, ModAttachmentRegistryChangedEventArgs args)
        {
            owner.RaiseChanged(args);
            return Task.CompletedTask;
        }
    }
}
