using Avalonia;
using Avalonia.Threading;

namespace Everywhere.Mods.Api.Internal;

/// <summary>
/// Lightweight opaque handle holding only an integer token and coordinator reference so unloading a
/// consumer mod removes every registered delegate and UI node cleanly without retaining mod types.
/// </summary>
internal sealed class ApiRegistrationHandle(ChatUICoordinator coordinator, int token) : IDisposable, IAsyncDisposable
{
    private int _isDisposed;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            coordinator.UnregisterOnUIThread(token);
        }
        else if (Application.Current is not null)
        {
            Dispatcher.UIThread.InvokeAsync(() => coordinator.UnregisterOnUIThread(token)).GetTask().GetAwaiter().GetResult();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            coordinator.UnregisterOnUIThread(token);
        }
        else if (Application.Current is not null)
        {
            await Dispatcher.UIThread.InvokeAsync(() => coordinator.UnregisterOnUIThread(token));
        }
    }
}
