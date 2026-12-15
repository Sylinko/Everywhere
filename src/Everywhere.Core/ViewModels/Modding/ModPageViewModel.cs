using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Messages;
using Everywhere.Modding;
using Everywhere.Navigation;
using Everywhere.Views.Modding;

namespace Everywhere.ViewModels;

/// <summary>
/// Coordinates installed mod lifecycle actions, repository discovery, metadata/README viewing,
/// mod-owned settings attachment, and repository source management for <see cref="Views.Pages.ModPage"/>.
/// </summary>
public sealed partial class ModPageViewModel : BusyViewModelBase
{
    /// <summary>
    /// Gets the backing mod lifecycle manager.
    /// </summary>
    public IModManager ModManager { get; }

    /// <summary>
    /// Gets the registry providing per-mod settings UI views.
    /// </summary>
    public IModSettingsRegistry SettingsRegistry { get; }

    /// <summary>
    /// Gets the search, filter, sort, and sectioned marketplace list state.
    /// </summary>
    public ModDiscoverState Discover { get; } = new();

    /// <summary>
    /// Gets the immutable merged repository catalog view for the latest fetched snapshots.
    /// </summary>
    public ModCatalogView CatalogView { get; private set; } = ModCatalogView.Empty;

    /// <summary>
    /// Gets the tracked installed and catalog mod presentation items keyed by canonical mod ID.
    /// </summary>
    public IReadOnlyDictionary<string, ModItemPresentation> ItemsById => _mods;

    /// <summary>
    /// Gets or sets the active polymorphic detail route state (loading skeleton, error state, or loaded details),
    /// or <see langword="null"/> when showing the mod list.
    /// </summary>
    public ModDetailState? ActiveDetail
    {
        get => _activeDetail;
        set
        {
            if (ReferenceEquals(_activeDetail, value)) return;

            var previous = _activeDetail;
            var previousMod = (previous as LoadedModDetailState)?.Mod;
            _activeDetail = value;
            previous?.Dispose();

            OnPropertyChanged();
            var currentMod = (_activeDetail as LoadedModDetailState)?.Mod;
            if (!ReferenceEquals(previousMod, currentMod))
            {
                OnPropertyChanged(nameof(ActiveDetailMod));
            }
        }
    }

    /// <summary>
    /// Gets or sets the mod displayed in the in-page detail view, or <see langword="null"/> for the mod list.
    /// </summary>
    public ModItemPresentation? ActiveDetailMod
    {
        get => (_activeDetail as LoadedModDetailState)?.Mod;
        set
        {
            if (ReferenceEquals(ActiveDetailMod, value)) return;

            ActiveDetail = value is not null ? new LoadedModDetailState(ModManager, CatalogView, value, CanMutateMods) : null;
        }
    }

    /// <summary>
    /// Gets whether the initial catalog fetch is in flight before any catalog entries have arrived.
    /// </summary>
    [ObservableProperty]
    public partial bool IsInitialCatalogLoading { get; private set; }

    /// <summary>
    /// Gets the localized banner title when installed mods have available updates and host mutations are not blocked on restart.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? UpdatesAvailableTitleKey { get; private set; }

    /// <summary>
    /// Gets an optional summary of repository fetch failures from the latest refresh.
    /// </summary>
    [ObservableProperty]
    public partial string? CatalogErrorSummary { get; private set; }

    /// <summary>
    /// Gets whether the host requires a restart to finish unloading or upgrading active mods.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRestartRequired { get; private set; }

    /// <summary>
    /// Gets whether disk state persistence failed after runtime changes, blocking all further mutations until restart.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMutateMods))]
    public partial bool IsPersistenceReconciliationRequired { get; private set; }

    /// <summary>
    /// Gets the localized title displayed in the restart-required banner.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey RestartRequiredTitleKey { get; private set; } =
        new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_Title);

    /// <summary>
    /// Gets the localized description displayed in the restart-required banner.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey RestartRequiredDescriptionKey { get; private set; } =
        new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_Description);

    /// <summary>
    /// Gets the localized explanation shown when the host started in safe or no-mods restricted mode.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? SafeModeDescriptionKey { get; private set; }

    /// <summary>
    /// Gets the localized summary listing mods automatically quarantined on startup due to a previous crash.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? QuarantinedModsDescriptionKey { get; private set; }

    /// <summary>
    /// Gets the localized summary listing mods disabled due to active official security revocations.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? RevokedModsDescriptionKey { get; private set; }

    /// <summary>
    /// Gets whether mod mutations (install, update, enable/disable, import, uninstall, rollback) are currently permitted.
    /// </summary>
    public bool CanMutateMods => IsNotBusy && !IsPersistenceReconciliationRequired;

    private readonly PersistentState _persistentState;
    private readonly INavigationService _navigationService;
    private readonly Dictionary<string, ModItemPresentation> _mods = new(StringComparer.Ordinal);

    private ModDetailState? _activeDetail;
    private IReadOnlyList<ModSourceCatalogSnapshot> _catalogs = [];
    // Initial catalogs load in the background so ViewLoaded never blocks opening any mod detail route;
    // routes targeting an unknown mod ID await this shared in-flight task while displaying LoadingModDetailState.
    private Task? _initialCatalogFetchTask;
    private int _updateAvailableCount;
    private bool _hasAnyCatalogMods;
    private bool _hasFetchedCatalogs;
    private bool _isShowingIntroduction;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a new <see cref="ModPageViewModel"/> bound to <paramref name="modManager"/> and <paramref name="settingsRegistry"/>.
    /// </summary>
    public ModPageViewModel(
        IModManager modManager,
        IModSettingsRegistry settingsRegistry,
        PersistentState persistentState,
        INavigationService navigationService)
    {
        ModManager = modManager;
        SettingsRegistry = settingsRegistry;
        _persistentState = persistentState;
        _navigationService = navigationService;

        modManager.StateChanged += HandleManagerStateChangedFromWorker;
        LifetimeDisposables.Add(
            Disposable.Create(() => modManager.StateChanged -= HandleManagerStateChangedFromWorker));

        WeakReferenceMessenger.Default.Register<ModPageViewModel, LocaleChangedMessage>(
            this,
            static (recipient, _) => Dispatcher.UIThread.PostOnDemand(recipient.HandleLocaleChanged));
        LifetimeDisposables.Add(
            Disposable.Create(() => WeakReferenceMessenger.Default.UnregisterAll(this)));

        RebuildModels();
    }

    /// <summary>
    /// Finds a currently tracked installed or subscribed catalog presentation by canonical mod ID.
    /// </summary>
    public ModItemPresentation? FindItem(string id) => _mods.GetValueOrDefault(id);

    /// <summary>
    /// Returns all currently installed mods that have an available compatible update.
    /// </summary>
    public IReadOnlyList<ModItemPresentation> GetUpdatableMods() =>
        _mods.Values
            .AsValueEnumerable()
            .Where(static item => item is { IsInstalled: true, HasUpdate: true })
            .OrderBy(static item => item, ModDiscoverState.InstalledItemComparer)
            .ToArray();

    /// <inheritdoc />
    protected internal override async Task ViewLoaded(CancellationToken cancellationToken)
    {
        if (ActiveDetail is LoadedModDetailState loaded && string.IsNullOrWhiteSpace(loaded.ReadmeMarkdown))
        {
            loaded.SyncFromMod(CatalogView, CanMutateMods, forceReloadReadme: true);
        }

        EnsureInitialCatalogsAsync().Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        await ShowIntroductionIfNeededAsync(cancellationToken);
    }

    /// <inheritdoc />
    protected internal override Task ViewUnloaded()
    {
        if (ActiveDetail is LoadedModDetailState loaded)
        {
            loaded.CancelReadmeLoad();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Forces a catalog refresh for repository discovery and available-update detection.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private Task RefreshCatalogsAsync(CancellationToken cancellationToken) =>
        FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: true, cancellationToken);

    [RelayCommand]
    private void ShowModDetail(ModItemPresentation? item)
    {
        if (item is null) return;

        if (item is { IsInstalled: false, IsEphemeral: false } &&
            Discover.SelectedSourceFilterKey is { } filterKey &&
            item.HasCatalogFromSource(filterKey))
        {
            item.SelectPreviewCatalog(filterKey, CatalogView);
        }

        _navigationService.Navigate(MainViewNavigateMessage.ToMod(item.Id), ensureMainWindow: false);
    }

    [RelayCommand]
    private void BackToModList()
    {
        _navigationService.Navigate(MainViewNavigateMessage.ModPageRoute, ensureMainWindow: false, preferGoBack: true);
    }

    /// <inheritdoc />
    protected override void OnIsBusyChanged()
    {
        base.OnIsBusyChanged();
        OnPropertyChanged(nameof(CanMutateMods));
        RefreshCatalogsCommand.NotifyCanExecuteChanged();
        ManageSourcesCommand.NotifyCanExecuteChanged();
        NotifyMutationCommandsCanExecuteChanged();
    }

    partial void OnIsPersistenceReconciliationRequiredChanged(bool value)
    {
        UpdateUpdatesAvailableTitleKey();
        NotifyMutationCommandsCanExecuteChanged();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !_isDisposed)
        {
            _isDisposed = true;
            if (Dispatcher.UIThread.CheckAccess())
            {
                ActiveDetail = null;
            }
            else
            {
                var previous = Interlocked.Exchange(ref _activeDetail, null);
                previous?.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    private Task EnsureInitialCatalogsAsync()
    {
        if (_hasFetchedCatalogs) return Task.CompletedTask;

        if (_initialCatalogFetchTask is not { IsCompleted: false })
        {
            _initialCatalogFetchTask = FetchCatalogsCoreAsync(
                shouldForceRefresh: false,
                shouldShowErrorToast: false,
                CancellationToken.None);
        }

        return _initialCatalogFetchTask;
    }

    private async Task ShowIntroductionIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_persistentState.HasShownModdingIntroduction || _isShowingIntroduction)
        {
            return;
        }

        if (TryGetDialogHost() is not { } dialogHost)
        {
            return;
        }

        _isShowingIntroduction = true;
        try
        {
            await dialogHost
                .CreateDialog(new ModdingIntroduction(), LocaleKey.ModPage_IntroductionDialog_Title.I18N())
                .WithPrimaryButton(LocaleKey.ModPage_IntroductionDialog_Confirm.I18N())
                .WithMaxWidth(520)
                .ShowAsync(cancellationToken);
            _persistentState.HasShownModdingIntroduction = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _isShowingIntroduction = false;
        }
    }

    private async Task FetchCatalogsCoreAsync(
        bool shouldForceRefresh,
        bool shouldShowErrorToast,
        CancellationToken cancellationToken)
    {
        if (!_hasAnyCatalogMods)
        {
            IsInitialCatalogLoading = true;
        }

        try
        {
            var catalogs = await ModManager.FetchCatalogsAsync(shouldForceRefresh, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            _hasFetchedCatalogs = true;
            _catalogs = catalogs;
            var errors = catalogs
                .AsValueEnumerable()
                .Where(static c => !string.IsNullOrWhiteSpace(c.Error))
                .Select(static c => $"{c.Source.Id}: {c.Error}")
                .ToArray();
            CatalogErrorSummary = errors.Length > 0 ? string.Join(Environment.NewLine, errors) : null;

            RebuildModels();

            if (shouldShowErrorToast && CatalogErrorSummary is not null)
            {
                ToastHost
                    .CreateToast(LocaleKey.ModPage_Toast_CatalogRefreshFailed.I18N(), CatalogErrorSummary)
                    .OnBottomRight()
                    .DismissOnClick()
                    .ShowWarning();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _hasFetchedCatalogs = true;
            CatalogErrorSummary = exception.Message;
            if (shouldShowErrorToast)
            {
                ToastExceptionHandler.HandleException(exception, LocaleKey.ModPage_Toast_CatalogRefreshFailed.I18N());
            }
        }
        finally
        {
            IsInitialCatalogLoading = false;
        }
    }

    private void HandleManagerStateChangedFromWorker(object? sender, EventArgs e) =>
        Dispatcher.UIThread.PostOnDemand(HandleManagerStateChanged);

    private void HandleManagerStateChanged()
    {
        if (_isDisposed) return;

        RebuildModels();
    }

    private void HandleLocaleChanged()
    {
        if (_isDisposed) return;

        foreach (var item in _mods.Values)
        {
            item.RefreshLocale();
        }

        Discover.Refresh(CatalogView, _mods.Values);
        _activeDetail?.RefreshLocale();
    }

    private void RebuildModels()
    {
        IsRestartRequired = ModManager.IsRestartRequired;
        IsPersistenceReconciliationRequired = ModManager.IsPersistenceReconciliationRequired;
        var hasPendingRestartEntries = ModManager.InstalledMods
            .AsValueEnumerable()
            .Any(static summary => summary.IsPendingRestart);

        if (IsPersistenceReconciliationRequired)
        {
            RestartRequiredTitleKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_Title);
            RestartRequiredDescriptionKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_PersistenceDescription);
        }
        else if (hasPendingRestartEntries)
        {
            RestartRequiredTitleKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_Title);
            RestartRequiredDescriptionKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_Description);
        }
        else
        {
            RestartRequiredTitleKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_StartupFault_Title);
            RestartRequiredDescriptionKey = new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_StartupFault_Description);
        }

        SafeModeDescriptionKey = ModManager.LaunchMode switch
        {
            ModLaunchMode.NoMods => new DynamicLocaleKey(LocaleKey.ModPage_SafeMode_Description_NoMods),
            ModLaunchMode.SafeMode => ModManager.SafeModeReason == ModSafeModeReason.CrashRecovery
                ? new DynamicLocaleKey(LocaleKey.ModPage_SafeMode_Description_CrashRecovery)
                : new DynamicLocaleKey(LocaleKey.ModPage_SafeMode_Description_CommandLine),
            _ => null
        };

        var quarantined = ModManager.QuarantinedModIds;
        QuarantinedModsDescriptionKey = quarantined.Count > 0
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_Quarantined_Description,
                new DirectLocaleKey(string.Join(", ", quarantined)))
            : null;

        var revoked = ModManager.RevokedModIds;
        RevokedModsDescriptionKey = revoked.Count > 0
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_Revoked_Description,
                new DirectLocaleKey(string.Join(", ", revoked)))
            : null;

        var officialRevocations = (ModManager as ModManager)?.OfficialRevocations;
        CatalogView = new ModCatalogView(_catalogs, ModManager.Sources, ModManager.HostEnvironment, officialRevocations);

        var installedById = ModManager.InstalledMods.ToDictionary(static item => item.Id, StringComparer.Ordinal);
        var allIds = new HashSet<string>(installedById.Keys, StringComparer.Ordinal);
        allIds.UnionWith(CatalogView.CatalogModIds);

        // Remove stale entries before reusing surviving presentation objects by stable ModId.
        foreach (var staleId in _mods.Keys.AsValueEnumerable().Where(id => !allIds.Contains(id)).ToArray())
        {
            _mods.Remove(staleId);
        }

        var hasAnyCatalogMods = false;
        var updateCount = 0;

        foreach (var id in allIds)
        {
            installedById.TryGetValue(id, out var installed);
            var availableCatalogs = CatalogView.GetAvailableCatalogs(id);

            if (!_mods.TryGetValue(id, out var presentation))
            {
                presentation = new ModItemPresentation(id);
                _mods[id] = presentation;
            }

            var catalog = ModCatalogView.SelectPrimaryCatalog(
                installed,
                availableCatalogs,
                presentation.SelectedPreviewSourceId);
            var owningSourceId = installed?.SourceId ?? catalog?.Source.Id;
            var configuredSource = owningSourceId is not null
                ? CatalogView.FindConfiguredSource(owningSourceId)
                : null;
            var updateVersion = CatalogView.ResolveAvailableUpdateVersion(installed, catalog);
            var hasSettings = installed is { IsEnabled: true } && SettingsRegistry.HasSettings(id);

            presentation.Update(
                installed,
                catalog,
                availableCatalogs,
                configuredSource,
                updateVersion,
                CatalogView,
                hasSettings,
                IsPersistenceReconciliationRequired);

            if (presentation is { UnresolvedRelativeIconReference: { Length: > 0 } iconReference, CatalogSource.Id: { } sourceId })
            {
                RequestEmbeddedIconAsync(presentation, sourceId, iconReference);
            }

            if (presentation.HasCatalogEntry)
            {
                hasAnyCatalogMods = true;
            }

            if (presentation is { IsInstalled: true, HasUpdate: true })
            {
                updateCount++;
            }
        }

        _hasAnyCatalogMods = hasAnyCatalogMods;
        _updateAvailableCount = updateCount;
        UpdateUpdatesAvailableTitleKey();

        Discover.Refresh(CatalogView, _mods.Values);
        SyncActiveDetailAfterRebuild();
    }

    private void SyncActiveDetailAfterRebuild()
    {
        if (_activeDetail is LoadedModDetailState loaded)
        {
            if (_mods.TryGetValue(loaded.TargetModId, out var trackedMod))
            {
                if (!ReferenceEquals(loaded.Mod, trackedMod))
                {
                    loaded.ReplaceMod(trackedMod, CatalogView, CanMutateMods);
                    OnPropertyChanged(nameof(ActiveDetailMod));
                }
                else
                {
                    loaded.SyncFromMod(
                        CatalogView,
                        CanMutateMods,
                        forceReloadReadme: string.IsNullOrWhiteSpace(loaded.ReadmeMarkdown));
                }
            }
            else if (!loaded.Mod.IsEphemeral)
            {
                ActiveDetail = null;
            }
        }
        else if (_activeDetail is FailedModDetailState failed && _mods.TryGetValue(failed.TargetModId, out var nowAvailable))
        {
            ActiveDetail = new LoadedModDetailState(ModManager, CatalogView, nowAvailable, CanMutateMods);
        }
    }

    private void UpdateUpdatesAvailableTitleKey()
    {
        UpdatesAvailableTitleKey = _updateAvailableCount > 0 && !IsPersistenceReconciliationRequired
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_UpdatesAvailable_Title,
                new DirectLocaleKey(_updateAvailableCount.ToString(CultureInfo.CurrentCulture)))
            : null;
    }

    private void RequestEmbeddedIconAsync(ModItemPresentation presentation, string sourceId, string iconReference) =>
        ResolveAndAssignIconAsync(presentation, sourceId, iconReference).Detach(IExceptionHandler.DangerouslyIgnoreAllException);

    private async Task ResolveAndAssignIconAsync(ModItemPresentation presentation, string sourceId, string iconReference)
    {
        var dataUri = await ModManager.ResolveIconDataUriAsync(sourceId, iconReference).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(dataUri)) return;

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            if (_isDisposed) return;
            if (string.Equals(presentation.CatalogEntry?.Icon, iconReference, StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(presentation.IconSource))
            {
                presentation.SetResolvedIconSource(dataUri);
            }
        });
    }
}
