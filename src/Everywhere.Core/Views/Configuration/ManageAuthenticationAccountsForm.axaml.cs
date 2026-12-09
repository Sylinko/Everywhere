using System.Collections.ObjectModel;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Authentication;
using Everywhere.Common;
using Everywhere.Configuration;

namespace Everywhere.Views;

/// <summary>
/// Displays and manages signed-in accounts belonging to a registered <see cref="IAuthenticationProvider"/>.
/// Supports both modal dialog presentation and direct embedding inside mod settings pages.
/// </summary>
public partial class ManageAuthenticationAccountsForm : TemplatedControl
{
    /// <summary>
    /// Presentation model for the sign-out-in-use confirmation dialog body.
    /// </summary>
    public sealed record SignOutAccountDialogContent(
        string HeaderText,
        IReadOnlyList<ApiKeyReference> References,
        string FooterText
    );

    /// <summary>
    /// Row presentation model bound to the accounts list.
    /// </summary>
    public sealed record AccountRowItem(
        AuthenticationAccountInfo Account,
        string DisplayName,
        string? SecondaryLabel,
        bool HasSecondaryLabel,
        IDynamicLocaleKey StatusKey,
        bool IsConnected,
        bool IsSignInRequired,
        bool IsError
    );

    public static readonly StyledProperty<string?> ProviderIdProperty =
        AvaloniaProperty.Register<ManageAuthenticationAccountsForm, string?>(nameof(ProviderId));

    public static readonly StyledProperty<string?> SelectedAccountIdProperty =
        AvaloniaProperty.Register<ManageAuthenticationAccountsForm, string?>(nameof(SelectedAccountId));

    public static readonly StyledProperty<bool> ShowProviderHeaderProperty =
        AvaloniaProperty.Register<ManageAuthenticationAccountsForm, bool>(nameof(ShowProviderHeader), defaultValue: true);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, IDynamicLocaleKey> ProviderDisplayNameKeyProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, IDynamicLocaleKey>(
            nameof(ProviderDisplayNameKey),
            o => o.ProviderDisplayNameKey);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, ColoredIcon?> ProviderIconProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, ColoredIcon?>(
            nameof(ProviderIcon),
            o => o.ProviderIcon);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, bool> HasProviderIconProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, bool>(
            nameof(HasProviderIcon),
            o => o.HasProviderIcon);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, bool> IsProviderAvailableProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, bool>(
            nameof(IsProviderAvailable),
            o => o.IsProviderAvailable);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, bool> HasAccountsProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, bool>(
            nameof(HasAccounts),
            o => o.HasAccounts);

    public static readonly DirectProperty<ManageAuthenticationAccountsForm, bool> IsEmptyProperty =
        AvaloniaProperty.RegisterDirect<ManageAuthenticationAccountsForm, bool>(
            nameof(IsEmpty),
            o => o.IsEmpty);

    private readonly IAuthenticationProviderRegistry _registry;
    private readonly Settings _settings;
    private IAuthenticationProvider? _subscribedProvider;
    private bool _isAttached;
    private IDynamicLocaleKey _providerDisplayNameKey = new DynamicLocaleKey(LocaleKey.Authentication_ProviderUnavailable);
    private ColoredIcon? _providerIcon;
    private bool _hasProviderIcon;
    private bool _isProviderAvailable;
    private bool _hasAccounts;
    private bool _isEmpty = true;

    public ManageAuthenticationAccountsForm(IAuthenticationProviderRegistry registry, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(settings);

        _registry = registry;
        _settings = settings;
    }

    public string? ProviderId
    {
        get => GetValue(ProviderIdProperty);
        set => SetValue(ProviderIdProperty, value);
    }

    public string? SelectedAccountId
    {
        get => GetValue(SelectedAccountIdProperty);
        set => SetValue(SelectedAccountIdProperty, value);
    }

    public bool ShowProviderHeader
    {
        get => GetValue(ShowProviderHeaderProperty);
        set => SetValue(ShowProviderHeaderProperty, value);
    }

    public IDynamicLocaleKey ProviderDisplayNameKey
    {
        get => _providerDisplayNameKey;
        private set => SetAndRaise(ProviderDisplayNameKeyProperty, ref _providerDisplayNameKey, value);
    }

    public ColoredIcon? ProviderIcon
    {
        get => _providerIcon;
        private set => SetAndRaise(ProviderIconProperty, ref _providerIcon, value);
    }

    public bool HasProviderIcon
    {
        get => _hasProviderIcon;
        private set => SetAndRaise(HasProviderIconProperty, ref _hasProviderIcon, value);
    }

    public bool IsProviderAvailable
    {
        get => _isProviderAvailable;
        private set => SetAndRaise(IsProviderAvailableProperty, ref _isProviderAvailable, value);
    }

    public bool HasAccounts
    {
        get => _hasAccounts;
        private set => SetAndRaise(HasAccountsProperty, ref _hasAccounts, value);
    }

    public bool IsEmpty
    {
        get => _isEmpty;
        private set => SetAndRaise(IsEmptyProperty, ref _isEmpty, value);
    }

    public ObservableCollection<AccountRowItem> Accounts { get; } = [];

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        _registry.Changed += HandleRegistryOrProviderChanged;
        RefreshNow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;

        _registry.Changed -= HandleRegistryOrProviderChanged;
        DetachProvider();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ProviderIdProperty)
        {
            RefreshNow();
        }
    }

    [RelayCommand]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        if (ResolveProvider() is not { } provider)
        {
            return;
        }

        IsEnabled = false;
        try
        {
            var signedIn = await AuthenticationDialogHelper.SignInAsync(provider, cancellationToken).ConfigureAwait(true);
            if (signedIn is not null)
            {
                SelectedAccountId = signedIn.Id;
            }
        }
        finally
        {
            IsEnabled = true;
            RefreshNow();
        }
    }

    [RelayCommand]
    private async Task ReauthorizeAsync(AccountRowItem? row, CancellationToken cancellationToken)
    {
        if (row is null || ResolveProvider() is not { } provider)
        {
            return;
        }

        IsEnabled = false;
        try
        {
            var updated = await AuthenticationDialogHelper.ReauthorizeAsync(provider, row.Account.Id, cancellationToken).ConfigureAwait(true);
            if (updated is not null)
            {
                SelectedAccountId = updated.Id;
            }
        }
        finally
        {
            IsEnabled = true;
            RefreshNow();
        }
    }

    [RelayCommand]
    private async Task SignOutAsync(AccountRowItem? row, CancellationToken cancellationToken)
    {
        if (row is null || ResolveProvider() is not { } provider)
        {
            return;
        }

        IsEnabled = false;
        try
        {
            await AuthenticationDialogHelper
                .ConfirmAndSignOutAsync(this, provider, row.Account, _settings, cancellationToken)
                .ConfigureAwait(true);
        }
        finally
        {
            IsEnabled = true;
            RefreshNow();
        }
    }

    private void HandleRegistryOrProviderChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.PostOnDemand(RefreshNow);
    }

    private void RefreshNow()
    {
        var provider = ResolveProvider();
        if (_isAttached)
        {
            AttachProvider(provider);
        }

        if (provider is null)
        {
            Accounts.Clear();
            IsProviderAvailable = false;
            ProviderDisplayNameKey = new DynamicLocaleKey(LocaleKey.Authentication_ProviderUnavailable);
            ProviderIcon = null;
            HasProviderIcon = false;
            HasAccounts = false;
            IsEmpty = true;
            return;
        }

        IsProviderAvailable = true;
        ProviderDisplayNameKey = provider.DisplayNameKey;
        ProviderIcon = provider.Icon;
        HasProviderIcon = provider.Icon is not null;

        var desired = provider.ListAccounts().Select(CreateRowItem).ToList();
        if (!Accounts.SequenceEqual(desired))
        {
            Accounts.Clear();
            foreach (var row in desired)
            {
                Accounts.Add(row);
            }
        }

        HasAccounts = Accounts.Count > 0;
        IsEmpty = Accounts.Count == 0;
    }

    private void AttachProvider(IAuthenticationProvider? provider)
    {
        if (ReferenceEquals(_subscribedProvider, provider))
        {
            return;
        }

        DetachProvider();
        if (provider is null)
        {
            return;
        }

        _subscribedProvider = provider;
        _subscribedProvider.Changed += HandleRegistryOrProviderChanged;
    }

    private void DetachProvider()
    {
        if (_subscribedProvider is null)
        {
            return;
        }

        _subscribedProvider.Changed -= HandleRegistryOrProviderChanged;
        _subscribedProvider = null;
    }

    private IAuthenticationProvider? ResolveProvider()
    {
        var providerId = ProviderId;
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        return _registry.TryGetProvider(providerId, out var provider)
            ? provider
            : null;
    }

    private static AccountRowItem CreateRowItem(AuthenticationAccountInfo account)
    {
        var statusKey = account.Status switch
        {
            AuthenticationAccountStatus.Connected => account.StatusMessageKey ?? new DynamicLocaleKey(LocaleKey.Authentication_Account_Status_Connected),
            AuthenticationAccountStatus.SignInRequired => account.StatusMessageKey ?? new DynamicLocaleKey(LocaleKey.Authentication_Account_Status_NeedsReauth),
            _ => account.StatusMessageKey ?? new DynamicLocaleKey(LocaleKey.Authentication_Account_Status_Unavailable)
        };

        return new AccountRowItem(
            account,
            string.IsNullOrWhiteSpace(account.DisplayName) ? account.Id : account.DisplayName,
            account.SecondaryLabel,
            !string.IsNullOrWhiteSpace(account.SecondaryLabel),
            statusKey,
            IsConnected: account.Status == AuthenticationAccountStatus.Connected,
            IsSignInRequired: account.Status == AuthenticationAccountStatus.SignInRequired,
            IsError: account.Status is not (AuthenticationAccountStatus.Connected or AuthenticationAccountStatus.SignInRequired));
    }
}
