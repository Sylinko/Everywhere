using Avalonia.Threading;
using Everywhere.Chat;

namespace Everywhere.Views;

/// <summary>
/// Observes one text source for a UI-owned consumer. Writer-thread arrivals coalesce into one
/// finite callback that reads the latest value; disposal discards any already-posted callback.
/// </summary>
public sealed class ChatTextSubscription : IDisposable
{
    private readonly ChatTextBuffer _source;
    private readonly Action _refresh;
    private int _isPosted;
    private bool _isDisposed;

    /// <summary>
    /// Subscribes before the consumer captures its initial state. Construction and disposal belong
    /// to the UI thread; only the source event and pending ingress flag cross threads.
    /// </summary>
    public ChatTextSubscription(ChatTextBuffer source, Action refresh)
    {
        _source = source;
        _refresh = refresh;
        source.Changed += HandleChanged;
    }

    private void HandleChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _isPosted, 1) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                // Clear before capture so arrivals during this callback schedule a later pass.
                Interlocked.Exchange(ref _isPosted, 0);
                if (!_isDisposed)
                {
                    _refresh();
                }
            },
            DispatcherPriority.Background);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _isDisposed = true;
        _source.Changed -= HandleChanged;
    }
}
