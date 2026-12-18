namespace Everywhere.Mods.Api.Internal;

/// <summary>
/// Thread-confined disposable collection tailored for UI-thread surface leases without introducing
/// extra synchronization locks or namespace collisions with <see cref="Everywhere.Utilities.Disposable"/>.
/// </summary>
internal sealed class ApiCompositeDisposable : IDisposable
{
    private readonly List<IDisposable> _items = [];
    private bool _isDisposed;

    /// <summary>
    /// Adds a child disposable to be disposed when this collection is disposed,
    /// or disposes <paramref name="disposable"/> immediately if already disposed.
    /// </summary>
    public void Add(IDisposable disposable)
    {
        ArgumentNullException.ThrowIfNull(disposable);

        if (_isDisposed)
        {
            disposable.Dispose();
            return;
        }

        _items.Add(disposable);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        for (var i = _items.Count - 1; i >= 0; i--)
        {
            _items[i].Dispose();
        }

        _items.Clear();
    }
}
