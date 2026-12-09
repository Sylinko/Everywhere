using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Authentication;
using Everywhere.Configuration;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Allows selecting, signing in to, and managing accounts owned by a registered
/// <see cref="IAuthenticationProvider"/> while preserving persisted references when a provider mod is unloaded.
/// </summary>
public sealed partial class AuthenticationAccountComboBox : TemplatedControl
{
    /// <summary>
    /// Presentation item rendered in the account selector dropdown.
    /// </summary>
    public sealed record AccountChoiceItem(
        string Id,
        string DisplayName,
        IDynamicLocaleKey? SecondaryLabelKey,
        bool HasSecondaryLabel,
        bool IsConnected,
        bool IsSignInRequired,
        bool IsError,
        bool IsUnavailableFallback
    );

    public static readonly StyledProperty<string?> ProviderIdProperty =
        AvaloniaProperty.Register<AuthenticationAccountComboBox, string?>(nameof(ProviderId));

    public static readonly StyledProperty<string?> SelectedAccountIdProperty =
        AvaloniaProperty.Register<AuthenticationAccountComboBox, string?>(
            nameof(SelectedAccountId),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> SelectedAccountDisplayNameProperty =
        AvaloniaProperty.Register<AuthenticationAccountComboBox, string?>(
            nameof(SelectedAccountDisplayName),
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly DirectProperty<AuthenticationAccountComboBox, AccountChoiceItem?> SelectedItemProperty =
        AvaloniaProperty.RegisterDirect<AuthenticationAccountComboBox, AccountChoiceItem?>(
            nameof(SelectedItem),
            o => o.SelectedItem,
            (o, v) => o.SelectedItem = v,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly DirectProperty<AuthenticationAccountComboBox, bool> IsProviderAvailableProperty =
        AvaloniaProperty.RegisterDirect<AuthenticationAccountComboBox, bool>(
            nameof(IsProviderAvailable),
            o => o.IsProviderAvailable);

    private readonly IAuthenticationProviderRegistry _registry;
    private readonly Settings _settings;
    private IAuthenticationProvider? _subscribedProvider;
    private AccountChoiceItem? _selectedItem;
    private bool _isAttached;
    private bool _isSynchronizing;
    private bool _isProviderAvailable;

    public AuthenticationAccountComboBox(IAuthenticationProviderRegistry registry, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(settings);

        _registry = registry;
        _settings = settings;
        RebuildItems();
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

    public string? SelectedAccountDisplayName
    {
        get => GetValue(SelectedAccountDisplayNameProperty);
        set => SetValue(SelectedAccountDisplayNameProperty, value);
    }

    public ObservableCollection<AccountChoiceItem> Items { get; } = [];

    public AccountChoiceItem? SelectedItem
    {
        get => _selectedItem;
        set => SetSelectedItem(value, updateModel: true);
    }

    public bool IsProviderAvailable
    {
        get => _isProviderAvailable;
        private set => SetAndRaise(IsProviderAvailableProperty, ref _isProviderAvailable, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;

        _registry.Changed += HandleRegistryOrProviderChanged;
        RebuildItems();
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

        if (change.Property == ProviderIdProperty ||
            (change.Property == SelectedAccountIdProperty && !_isSynchronizing) ||
            (change.Property == SelectedAccountDisplayNameProperty && !_isSynchronizing))
        {
            RebuildItems();
        }
    }

    [RelayCommand]
    private async Task SignInAsync(CancellationToken cancellationToken)
    {
        if (ResolveProvider() is not { } provider)
        {
            return;
        }

        var signedIn = await AuthenticationDialogHelper.SignInAsync(provider, cancellationToken).ConfigureAwait(true);
        if (signedIn is not null)
        {
            SelectedAccountId = signedIn.Id;
            SelectedAccountDisplayName = signedIn.DisplayName;
        }

        RebuildItems();
    }

    [RelayCommand]
    private async Task ManageAccountsAsync(CancellationToken cancellationToken)
    {
        var form = new ManageAuthenticationAccountsForm(_registry, _settings)
        {
            ProviderId = ProviderId,
            SelectedAccountId = SelectedAccountId
        };

        await DialogManager
            .CreateDialog(form, LocaleKey.ManageAccountsForm_Dialog_Title.I18N(), TopLevel.GetTopLevel(this))
            .WithPrimaryButton(LocaleKey.Common_OK.I18N())
            .ShowAsync(cancellationToken)
            .ConfigureAwait(true);

        if (!string.IsNullOrWhiteSpace(form.SelectedAccountId) &&
            ResolveProvider() is { } provider &&
            provider.ListAccounts().Any(a => string.Equals(a.Id, form.SelectedAccountId, StringComparison.Ordinal)))
        {
            SelectedAccountId = form.SelectedAccountId;
        }

        RebuildItems();
    }

    private void HandleRegistryOrProviderChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.PostOnDemand(RebuildItems);
    }

    private void RebuildItems()
    {
        var provider = ResolveProvider();
        if (_isAttached)
        {
            AttachProvider(provider);
        }

        _isSynchronizing = true;
        try
        {
            IsProviderAvailable = provider is not null;

            var desired = new List<AccountChoiceItem>();
            var selectedAccountId = SelectedAccountId;
            AccountChoiceItem? matchingItem = null;

            if (provider is not null)
            {
                foreach (var account in provider.ListAccounts())
                {
                    var item = CreateChoiceItem(account);
                    desired.Add(item);

                    if (!string.IsNullOrWhiteSpace(selectedAccountId) &&
                        string.Equals(account.Id, selectedAccountId, StringComparison.Ordinal))
                    {
                        matchingItem = item;
                    }
                }
            }

            if (matchingItem is not null)
            {
                if (!string.Equals(SelectedAccountDisplayName, matchingItem.DisplayName, StringComparison.Ordinal))
                {
                    SelectedAccountDisplayName = matchingItem.DisplayName;
                }
            }
            else if (!string.IsNullOrWhiteSpace(selectedAccountId))
            {
                var fallbackLabel = string.IsNullOrWhiteSpace(SelectedAccountDisplayName)
                    ? selectedAccountId
                    : SelectedAccountDisplayName;
                var unavailableKey = new DynamicLocaleKey(
                    provider is null
                        ? LocaleKey.Authentication_ProviderUnavailable
                        : LocaleKey.Authentication_Account_Status_Unavailable);
                var fallbackItem = new AccountChoiceItem(
                    selectedAccountId,
                    fallbackLabel,
                    unavailableKey,
                    HasSecondaryLabel: true,
                    IsConnected: false,
                    IsSignInRequired: false,
                    IsError: true,
                    IsUnavailableFallback: true);
                desired.Add(fallbackItem);
                matchingItem = fallbackItem;
            }

            if (!Items.SequenceEqual(desired))
            {
                Items.Clear();
                foreach (var item in desired)
                {
                    Items.Add(item);
                }
            }

            SetSelectedItem(matchingItem, updateModel: false);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void SetSelectedItem(AccountChoiceItem? value, bool updateModel)
    {
        if (ReferenceEquals(_selectedItem, value))
        {
            return;
        }

        var oldValue = _selectedItem;
        _selectedItem = value;
        RaisePropertyChanged(SelectedItemProperty, oldValue, value);

        if (!updateModel || _isSynchronizing || value is null || value.IsUnavailableFallback)
        {
            return;
        }

        _isSynchronizing = true;
        try
        {
            SelectedAccountId = value.Id;
            SelectedAccountDisplayName = value.DisplayName;
        }
        finally
        {
            _isSynchronizing = false;
        }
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

    private static AccountChoiceItem CreateChoiceItem(AuthenticationAccountInfo account)
    {
        var secondaryKey = string.IsNullOrWhiteSpace(account.SecondaryLabel)
            ? null
            : new DirectLocaleKey(account.SecondaryLabel);

        return new AccountChoiceItem(
            account.Id,
            string.IsNullOrWhiteSpace(account.DisplayName) ? account.Id : account.DisplayName,
            secondaryKey,
            secondaryKey is not null,
            IsConnected: account.Status == AuthenticationAccountStatus.Connected,
            IsSignInRequired: account.Status == AuthenticationAccountStatus.SignInRequired,
            IsError: account.Status is not (AuthenticationAccountStatus.Connected or AuthenticationAccountStatus.SignInRequired),
            IsUnavailableFallback: false);
    }
}
