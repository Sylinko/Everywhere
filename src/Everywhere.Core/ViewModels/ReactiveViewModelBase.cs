using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Common;
using Everywhere.Interop;
using Everywhere.Navigation;
using Everywhere.Utilities;
using ShadUI;

namespace Everywhere.ViewModels;

public abstract class ReactiveViewModelBase : ObservableValidator, IDisposable
{
    /// <summary>
    /// Gets the dialog host associated with this ViewModel's TopLevel. Global host selection is
    /// used only when the bound TopLevel does not currently own a registered host.
    /// </summary>
    protected DialogHost DialogHost =>
        _dialogHost ??= DialogManager.ResolveHost(_topLevel) ?? throw new InvalidOperationException("No dialog host is available.");

    /// <summary>
    /// Gets the toast host associated with this ViewModel's TopLevel. The reference is retained
    /// only for the current loaded lifetime so a later attachment can target another window.
    /// </summary>
    protected ToastHost ToastHost =>
        _toastHost ??= ToastManager.ResolveHost(_topLevel) ?? throw new InvalidOperationException("No toast host is available.");

    /// <summary>
    /// Returns the dialog host associated with this view model's <see cref="TopLevel"/> when available.
    /// </summary>
    protected DialogHost? TryGetDialogHost() => _dialogHost ??= DialogManager.ResolveHost(_topLevel);

    /// <summary>
    /// Returns the toast host associated with this view model's <see cref="TopLevel"/> when available.
    /// </summary>
    protected ToastHost? TryGetToastHost() => _toastHost ??= ToastManager.ResolveHost(_topLevel);

    protected IClipboard Clipboard =>
        _topLevel?.Clipboard ?? throw new InvalidOperationException("Clipboard is not available.");

    protected IStorageProvider StorageProvider =>
        _topLevel?.StorageProvider ?? throw new InvalidOperationException("StorageProvider is not available.");

    protected static ILauncher Launcher => BetterBclLauncher.Shared;

    protected AnonymousExceptionHandler DialogExceptionHandler => new((exception, message, _, _) =>
        DialogHost
            .CreateDialog(
                exception.GetFriendlyMessage().ToString() ?? LocaleKey.Common_Unknown.I18N(),
                message ?? LocaleKey.Common_Error.I18N())
            .ShowAsync()
            .Detach(IExceptionHandler.DangerouslyIgnoreAllException));

    protected AnonymousExceptionHandler ToastExceptionHandler => new((exception, message, _, _) =>
        ToastHost
            .CreateToast(message ?? LocaleKey.Common_Error.I18N())
            .WithContent(exception.GetFriendlyMessage())
            .DismissOnClick()
            .ShowError());

    protected CompositeDisposable LifetimeDisposables { get; } = new();

    protected virtual IExceptionHandler? LifetimeExceptionHandler => null;

    private bool _isLoaded;
    private bool _hasCompletedViewLoad;
    private bool _isDisposed;
    private TopLevel? _topLevel;
    private DialogHost? _dialogHost;
    private ToastHost? _toastHost;
    private NavigationContext? _pendingNavigation;
    private CancellationTokenSource? _navigationCts;
    private CancellationToken _loadedToken = CancellationToken.None;

    /// <summary>
    /// Invoked when the view's <see cref="Control.Loaded"/> event is raised.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected internal virtual Task ViewLoaded(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Invoked when the view's <see cref="Control.Unloaded"/> event is raised.
    /// </summary>
    /// <returns></returns>
    protected internal virtual Task ViewUnloaded() => Task.CompletedTask;

    /// <summary>
    /// Invoked when main navigation targets this view model after its view has loaded
    /// and <see cref="ViewLoaded"/> has completed. Superseded navigations or view unloads
    /// cancel <paramref name="cancellationToken"/> automatically.
    /// </summary>
    protected internal virtual Task OnNavigatedToAsync(
        NavigationContext context,
        CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Delivers <paramref name="context"/> immediately when loaded, or queues it until
    /// <see cref="ViewLoaded"/> completes so <see cref="DialogHost"/>, <see cref="ToastHost"/>,
    /// and initial view data are guaranteed ready.
    /// </summary>
    internal void NotifyNavigatedTo(NavigationContext context)
    {
        if (_isDisposed) return;

        if (!_isLoaded || !_hasCompletedViewLoad)
        {
            _pendingNavigation = context;
            return;
        }

        DeliverNavigationAsync(context).Detach(IExceptionHandler.DangerouslyIgnoreAllException);
    }

    private void HandleLifetimeException(string stage, Exception e)
    {
        var handler = LifetimeExceptionHandler ?? DialogHost.ToExceptionHandler();
        handler.HandleException(e, $"Lifetime Exception: [{stage}]");
    }

    public void Bind(Control target, bool disposeOnUnloaded = false)
    {
        target.DataContext = this;
        CancellationTokenSource? cancellationTokenSource = null;

        // ReSharper disable once AsyncVoidEventHandlerMethod
        async void LoadedHandler(object? sender, RoutedEventArgs args)
        {
            var cancellationToken = CancellationToken.None;
            try
            {
                if (_isDisposed || _isLoaded) return;

                cancellationTokenSource?.Dispose();
                cancellationTokenSource = new CancellationTokenSource();
                cancellationToken = cancellationTokenSource.Token;

                _isLoaded = true;
                _hasCompletedViewLoad = false;
                _loadedToken = cancellationToken;
                _topLevel = TopLevel.GetTopLevel(target);
                _dialogHost = DialogManager.ResolveHost(_topLevel);
                _toastHost = ToastManager.ResolveHost(_topLevel);
                await ViewLoaded(cancellationToken);

                if (cancellationToken.IsCancellationRequested || !_isLoaded || _isDisposed) return;

                _hasCompletedViewLoad = true;
                while (_pendingNavigation is { } pending &&
                       _isLoaded &&
                       !_isDisposed &&
                       !cancellationToken.IsCancellationRequested)
                {
                    _pendingNavigation = null;
                    await DeliverNavigationCoreAsync(pending, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception e)
            {
                HandleLifetimeException(nameof(ViewLoaded), e);
            }
        }

        async void UnloadedHandler(object? sender, RoutedEventArgs args)
        {
            try
            {
                if (!_isLoaded) return;

                _isLoaded = false;
                _hasCompletedViewLoad = false;
                _loadedToken = CancellationToken.None;
                if (_navigationCts is { } activeNavigationCts)
                {
                    await activeNavigationCts.CancelAsync();
                }

                if (cancellationTokenSource is not null)
                {
                    await cancellationTokenSource.CancelAsync();
                }

                try
                {
                    await ViewUnloaded();
                }
                finally
                {
                    DisposeHelper.CancelAndDisposeToDefault(ref _navigationCts);
                    DisposeHelper.DisposeToDefault(ref cancellationTokenSource);
                }

                if (disposeOnUnloaded)
                {
                    Dispose();
                }
            }
            catch (Exception e)
            {
                HandleLifetimeException(nameof(ViewUnloaded), e);
            }
            finally
            {
                // HandleLifetimeException may use Dialog or Toast for error reporting, so we must clear the references after the call.
                _dialogHost = null;
                _toastHost = null;
                _topLevel = null;
            }
        }

        target.Loaded += LoadedHandler;
        target.Unloaded += UnloadedHandler;
    }

    private async Task DeliverNavigationAsync(NavigationContext context)
    {
        var loadedToken = _loadedToken;
        if (loadedToken.IsCancellationRequested || !_isLoaded || !_hasCompletedViewLoad || _isDisposed)
        {
            return;
        }

        try
        {
            await DeliverNavigationCoreAsync(context, loadedToken);
        }
        catch (OperationCanceledException) when (loadedToken.IsCancellationRequested || !_isLoaded)
        {
        }
        catch (Exception e)
        {
            HandleLifetimeException(nameof(OnNavigatedToAsync), e);
        }
    }

    private async Task DeliverNavigationCoreAsync(NavigationContext context, CancellationToken loadedToken)
    {
        DisposeHelper.CancelAndDisposeToDefault(ref _navigationCts);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(loadedToken);
        _navigationCts = linkedCts;
        try
        {
            await OnNavigatedToAsync(context, linkedCts.Token);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested || loadedToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_navigationCts, linkedCts))
            {
                _navigationCts = null;
            }
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || _isDisposed)
            return;

        _isDisposed = true;
        _hasCompletedViewLoad = false;
        _pendingNavigation = null;
        DisposeHelper.CancelAndDisposeToDefault(ref _navigationCts);
        LifetimeDisposables.Dispose();
    }
}
