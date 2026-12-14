using System.Threading.Channels;

namespace Everywhere.ProcessIsolation.Activation;

/// <summary>
/// Bounded, thread-safe activation queue that buffers incoming external activation requests
/// until Main completes startup initialization and begins dispatching them.
/// </summary>
public sealed class ApplicationActivationQueue
{
    private const int DefaultCapacity = 32;

    private readonly Channel<ApplicationActivationRequest> _pending = Channel.CreateBounded<ApplicationActivationRequest>(
        new BoundedChannelOptions(DefaultCapacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private readonly Lock _gate = new();
    private bool _isCompleted;

    /// <summary>
    /// Validates and enqueues <paramref name="request"/> for delivery once Main is ready.
    /// </summary>
    public ApplicationActivationStatus Enqueue(ApplicationActivationRequest request)
    {
        if (!request.IsValid) return ApplicationActivationStatus.InvalidRequest;

        lock (_gate)
        {
            if (_isCompleted) return ApplicationActivationStatus.ShuttingDown;
            return _pending.Writer.TryWrite(request) ? ApplicationActivationStatus.Accepted : ApplicationActivationStatus.Busy;
        }
    }

    /// <summary>
    /// Consumes queued activations until the queue is completed or <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    public IAsyncEnumerable<ApplicationActivationRequest> ReadPendingAsync(CancellationToken cancellationToken) =>
        _pending.Reader.ReadAllAsync(cancellationToken);

    /// <summary>
    /// Closes the queue to subsequent <see cref="Enqueue"/> calls and completes the underlying channel writer.
    /// </summary>
    public void Complete(Exception? error = null)
    {
        lock (_gate)
        {
            if (_isCompleted) return;
            _isCompleted = true;
            _pending.Writer.TryComplete(error);
        }
    }
}
