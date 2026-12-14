using System.ComponentModel;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Everywhere.AI;
using Everywhere.Authentication;
using Everywhere.Common;
using Serilog;
using ShadUI;

namespace Everywhere.Views;

public sealed partial class PresetModelDefinitionSelector(
    IPresetModelProvider provider,
    AssistantCatalog catalog,
    PresetAssistantConfiguration configuration,
    IAuthenticationProviderRegistry authProviderRegistry
) : TemplatedControl, IExceptionHandler
{
    public IPresetModelProvider Provider { get; } = provider;

    public static readonly DirectProperty<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>> ItemsProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, IReadOnlyList<AssistantCatalogItem>>(
            nameof(Items),
            control => control.Items);

    public IReadOnlyList<AssistantCatalogItem> Items
    {
        get;
        private set => SetAndRaise(ItemsProperty, ref field, value);
    } = [];

    public static readonly DirectProperty<PresetModelDefinitionSelector, AssistantCatalogItem?> SelectedItemProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, AssistantCatalogItem?>(
            nameof(SelectedItem),
            control => control.SelectedItem,
            (control, value) => control.SelectedItem = value);

    public AssistantCatalogItem? SelectedItem
    {
        get => _selectedItem;
        set => SetSelectedItem(value, apply: true);
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsUnlistedProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsUnlisted), control => control.IsUnlisted);

    public bool IsUnlisted
    {
        get;
        private set => SetAndRaise(IsUnlistedProperty, ref field, value);
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsRefreshingProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsRefreshing), control => control.IsRefreshing);

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetAndRaise(IsRefreshingProperty, ref _isRefreshing, value))
            {
                UpdateIsBusy();
            }
        }
    }

    public static readonly DirectProperty<PresetModelDefinitionSelector, bool> IsBusyProperty =
        AvaloniaProperty.RegisterDirect<PresetModelDefinitionSelector, bool>(nameof(IsBusy), control => control.IsBusy);

    public bool IsBusy
    {
        get;
        private set => SetAndRaise(IsBusyProperty, ref field, value);
    }

    private readonly HashSet<(string ProviderId, string? AccountId)> _autoRefreshedKeys = [];

    private AssistantCatalogItem? _selectedItem;
    private IAccountModelCatalogProvider? _subscribedAccountCatalog;
    private ExternalAuthentication? _subscribedExternalAuth;
    private bool _isAttached;
    private bool _isApplyingSelection;
    private bool _isSynchronizing;
    private bool _isRefreshing;
    private bool _isCommandRefreshing;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        Provider.CatalogChanged += HandleCatalogChanged;
        if (Provider is INotifyPropertyChanged notifyProvider)
        {
            notifyProvider.PropertyChanged += HandleProviderPropertyChanged;
        }

        configuration.PropertyChanged += HandleConfigurationChanged;
        authProviderRegistry.Changed += HandleCatalogChanged;

        Reconcile();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;

        Provider.CatalogChanged -= HandleCatalogChanged;
        if (Provider is INotifyPropertyChanged notifyProvider)
        {
            notifyProvider.PropertyChanged -= HandleProviderPropertyChanged;
        }

        configuration.PropertyChanged -= HandleConfigurationChanged;
        authProviderRegistry.Changed -= HandleCatalogChanged;

        DetachAccountCatalog();
        DetachExternalAuth();
        base.OnDetachedFromVisualTree(e);
    }

    private void Reconcile()
    {
        if (!_isAttached || _isSynchronizing || _isApplyingSelection) return;

        var externalAuth = configuration.Authentication as ExternalAuthentication;
        var accountCatalog = ResolveActiveAccountCatalog(externalAuth);
        AttachAccountCatalog(accountCatalog);
        AttachExternalAuth(externalAuth);

        var accountId = externalAuth?.AccountId;
        if (accountCatalog is not null && externalAuth is not null)
        {
            var accountState = accountCatalog.GetCatalog(accountId);
            if (accountState is { IsSignInRequired: false, IsAuthoritative: false, IsRefreshing: false, Models.Count: 0 } &&
                _autoRefreshedKeys.Add((externalAuth.ProviderId, accountId)))
            {
                accountCatalog
                    .RefreshCatalogAsync(accountId, CancellationToken.None)
                    .Detach(Log.ForContext<PresetModelDefinitionSelector>().ToExceptionHandler());
            }

            IsRefreshing = accountState.IsRefreshing;
        }
        else
        {
            IsRefreshing = Provider.IsRefreshing;
        }

        var selection = catalog.Resolve(configuration).PreserveItems(Items);
        _isSynchronizing = true;
        try
        {
            Items = selection.Items;
            IsUnlisted = selection.SelectedItem?.IsFallback == true;
            SetSelectedItem(selection.SelectedItem, apply: false);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void SetSelectedItem(AssistantCatalogItem? value, bool apply)
    {
        if (_isSynchronizing && apply || value is null && apply) return;
        if (ReferenceEquals(_selectedItem, value)) return;

        var oldValue = _selectedItem;
        _selectedItem = value;
        RaisePropertyChanged(SelectedItemProperty, oldValue, value);
        if (!apply || value is null) return;

        _isApplyingSelection = true;
        try
        {
            lock (configuration)
            {
                configuration.Apply(value);
            }
        }
        finally
        {
            _isApplyingSelection = false;
        }

        Reconcile();
    }

    private void HandleCatalogChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(Reconcile);

    private void HandleProviderPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IPresetModelProvider.IsRefreshing))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void HandleConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_isApplyingSelection &&
            e.PropertyName is
                nameof(PresetAssistantConfiguration.ProviderId) or
                nameof(PresetAssistantConfiguration.ModelId) or
                nameof(UserAssistantConfiguration.Authentication))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    private void HandleExternalAuthPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ExternalAuthentication.AccountId) or nameof(ExternalAuthentication.ProviderId))
        {
            Dispatcher.UIThread.PostOnDemand(Reconcile);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        _isCommandRefreshing = true;
        UpdateIsBusy();
        try
        {
            var externalAuth = configuration.Authentication as ExternalAuthentication;
            if (ResolveActiveAccountCatalog(externalAuth) is { } accountCatalog)
            {
                try
                {
                    await accountCatalog.RefreshCatalogAsync(externalAuth?.AccountId, cancellationToken).ConfigureAwait(true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ((IExceptionHandler)this).HandleException(ex);
                }

                return;
            }

            await Provider.RefreshAsync(this, cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            _isCommandRefreshing = false;
            UpdateIsBusy();
        }
    }

    private void UpdateIsBusy() => IsBusy = _isRefreshing || _isCommandRefreshing;

    private IAccountModelCatalogProvider? ResolveActiveAccountCatalog(ExternalAuthentication? externalAuth)
    {
        if (externalAuth is null || string.IsNullOrWhiteSpace(externalAuth.ProviderId))
        {
            return null;
        }

        return authProviderRegistry.TryGetProvider(externalAuth.ProviderId, out var authProvider)
            ? authProvider as IAccountModelCatalogProvider
            : null;
    }

    private void AttachAccountCatalog(IAccountModelCatalogProvider? accountCatalog)
    {
        if (ReferenceEquals(_subscribedAccountCatalog, accountCatalog)) return;
        DetachAccountCatalog();
        if (accountCatalog is null) return;

        _subscribedAccountCatalog = accountCatalog;
        _subscribedAccountCatalog.CatalogChanged += HandleCatalogChanged;
    }

    private void DetachAccountCatalog()
    {
        if (_subscribedAccountCatalog is null) return;
        _subscribedAccountCatalog.CatalogChanged -= HandleCatalogChanged;
        _subscribedAccountCatalog = null;
    }

    private void AttachExternalAuth(ExternalAuthentication? externalAuth)
    {
        if (ReferenceEquals(_subscribedExternalAuth, externalAuth)) return;
        DetachExternalAuth();
        if (externalAuth is null) return;

        _subscribedExternalAuth = externalAuth;
        _subscribedExternalAuth.PropertyChanged += HandleExternalAuthPropertyChanged;
    }

    private void DetachExternalAuth()
    {
        if (_subscribedExternalAuth is null) return;
        _subscribedExternalAuth.PropertyChanged -= HandleExternalAuthPropertyChanged;
        _subscribedExternalAuth = null;
    }

    void IExceptionHandler.HandleException(Exception exception, string? message, object? source, int lineNumber)
    {
        if (_isAttached) ToastManager.Error(message ?? LocaleKey.Common_Error.I18N(), exception.GetFriendlyMessage());
    }
}
