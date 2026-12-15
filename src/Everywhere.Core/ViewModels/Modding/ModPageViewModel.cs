using System.Globalization;
using System.Windows.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Messages;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;
using Everywhere.Navigation;
using Everywhere.Utilities;
using Everywhere.Views.Modding;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

/// <summary>
/// Coordinates installed mod lifecycle actions, repository discovery, metadata/README viewing,
/// mod-owned settings attachment, and repository source management for <see cref="Views.Pages.ModPage"/>.
/// </summary>
public sealed partial class ModPageViewModel : BusyViewModelBase
{
    private const string AllFilterKey = "__all__";
    private const string InstalledSectionKey = "__installed__";
    private const string UncategorizedSectionKey = "__uncategorized__";
    private const string BuiltInSourceId = "builtin";

    /// <summary>
    /// Gets the backing mod lifecycle manager.
    /// </summary>
    public IModManager ModManager { get; }

    /// <summary>
    /// Gets the registry providing per-mod settings UI views.
    /// </summary>
    public IModSettingsRegistry SettingsRegistry { get; }

    /// <summary>
    /// Gets the always-present Installed section shown at the top of the Mods page.
    /// </summary>
    public ModSectionPresentation InstalledSection { get; }

    /// <summary>
    /// Gets the catalog category sections displayed below <see cref="InstalledSection"/>.
    /// </summary>
    public IReadOnlyBindableList<ModSectionPresentation> CategorySections => _categorySections;

    /// <summary>
    /// Gets source filter choices derived from enabled repository catalogs.
    /// </summary>
    public IReadOnlyBindableList<ModFilterOption> SourceFilterItems => _sourceFilterItems;

    /// <summary>
    /// Gets category filter choices derived from enabled repository catalog metadata.
    /// </summary>
    public IReadOnlyBindableList<ModFilterOption> CategoryFilterItems => _categoryFilterItems;

    /// <summary>
    /// Gets sort options declared by enabled repository catalogs.
    /// </summary>
    public IReadOnlyBindableList<ModSortOption> SortOptionItems => _sortOptionItems;

    /// <summary>
    /// Gets removable badge chips representing currently active filter and sort selections.
    /// </summary>
    public IReadOnlyBindableList<ModActiveFilterChip> ActiveFilterChips => _activeFilterChips;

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

            ActiveDetail = value is not null ? new LoadedModDetailState(this, value) : null;
        }
    }

    /// <summary>
    /// Gets or sets the search query filtering both Installed and catalog category sections.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSearchOrFilter))]
    public partial string? SearchText { get; set; }

    /// <summary>
    /// Gets or sets the active source filter.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasMultipleSources),
        nameof(HasFilterMenu),
        nameof(HasActiveSearchOrFilter))]
    public partial ModFilterOption? SelectedSourceFilter { get; set; }

    /// <summary>
    /// Gets or sets the active sort mode for catalog sections.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasSortOptions),
        nameof(HasFilterMenu),
        nameof(HasActiveSearchOrFilter))]
    public partial ModSortOption? SelectedSortOption { get; set; }

    partial void OnSearchTextChanged(string? value)
    {
        if (_isUpdatingFilters) return;

        RebuildSections();
    }

    partial void OnSelectedSourceFilterChanged(ModFilterOption? value)
    {
        UpdateOptionSelection(_sourceFilterItems, value);
        if (_isUpdatingFilters) return;

        _isUpdatingFilters = true;
        try
        {
            RebuildCategoryAndSortOptions();
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        RebuildSections();
        if (ActiveDetail is LoadedModDetailState loaded)
        {
            loaded.SyncFromMod(forceReloadReadme: loaded.Mod is { IsInstalled: false });
        }
    }

    partial void OnSelectedSortOptionChanged(ModSortOption? value)
    {
        UpdateOptionSelection(_sortOptionItems, value);
        if (_isUpdatingFilters) return;

        RebuildActiveFilterChips();
        RebuildSections();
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

    /// <summary>
    /// Gets whether at least one visible catalog category section is currently displayed.
    /// </summary>
    public bool HasCategorySections => _categorySections.Count > 0;

    /// <summary>
    /// Gets whether an active search query or filter produced zero matches across all sections.
    /// </summary>
    public bool IsNoSearchResults =>
        HasActiveSearchOrFilter &&
        InstalledSection.Items.Count == 0 &&
        _categorySections.All(static section => section.Items.Count == 0);

    /// <summary>
    /// Gets whether more than one source contributes catalog entries.
    /// </summary>
    public bool HasMultipleSources =>
        _sourceFilterItems.Count > 2 ||
        (SelectedSourceFilter is not null && SelectedSourceFilter.Key != AllFilterKey);

    /// <summary>
    /// Gets whether at least one repository category filter is available.
    /// </summary>
    public bool HasCategoryFilters =>
        _categoryFilterItems.Count > 0 ||
        _selectedCategoryIds.Count > 0;

    /// <summary>
    /// Gets whether at least one custom repository sort option is available.
    /// </summary>
    public bool HasSortOptions =>
        _sortOptionItems.Count > 1 ||
        (SelectedSortOption is not null && SelectedSortOption.Key is not null);

    /// <summary>
    /// Gets whether the Filter and Sort menu button should be visible.
    /// </summary>
    public bool HasFilterMenu =>
        HasMultipleSources || HasCategoryFilters || HasSortOptions;

    /// <summary>
    /// Gets whether a search query or any filter option is currently active.
    /// </summary>
    public bool HasActiveSearchOrFilter =>
        !string.IsNullOrWhiteSpace(SearchText) || _activeFilterChips.Count > 0;

    private static readonly IComparer<ModItemPresentation> InstalledItemComparer =
        Comparer<ModItemPresentation>.Create(static (left, right) =>
        {
            var nameComparison = StringComparer.CurrentCultureIgnoreCase.Compare(left.DisplayName, right.DisplayName);
            return nameComparison != 0 ? nameComparison : StringComparer.Ordinal.Compare(left.Id, right.Id);
        });

    private readonly BindableList<ModSectionPresentation> _categorySections = [];
    private readonly Dictionary<string, ModSectionPresentation> _categorySectionCache = new(StringComparer.Ordinal);
    private readonly BindableList<ModFilterOption> _sourceFilterItems = [];
    private readonly BindableList<ModFilterOption> _categoryFilterItems = [];
    private readonly BindableList<ModSortOption> _sortOptionItems = [];
    private readonly BindableList<ModActiveFilterChip> _activeFilterChips = [];
    private readonly HashSet<string> _selectedCategoryIds = new(StringComparer.Ordinal);

    private readonly PersistentState _persistentState;
    private readonly INavigationService _navigationService;
    private readonly Dictionary<string, ModItemPresentation> _mods = new(StringComparer.Ordinal);
    private readonly ModFilterOption _allSourcesOption;
    private readonly ModSortOption _defaultSortOption;

    private ModDetailState? _activeDetail;
    private IReadOnlyList<ModSourceCatalogSnapshot> _catalogs = [];
    // Initial catalogs load in the background so ViewLoaded never blocks navigation to already-installed mods;
    // only catalog-dependent routes (deep links or unknown mod IDs) await this in-flight task.
    private Task? _initialCatalogFetchTask;
    private int _updateAvailableCount;
    private bool _hasAnyCatalogMods;
    private bool _hasFetchedCatalogs;
    private bool _isShowingIntroduction;
    private bool _isUpdatingFilters;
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

        InstalledSection = new ModSectionPresentation(
            InstalledSectionKey,
            new DynamicLocaleKey(LocaleKey.ModPage_Tab_Installed_Header))
        {
            IsAlwaysShown = true
        };

        _allSourcesOption = new ModFilterOption(
            AllFilterKey,
            new DynamicLocaleKey(LocaleKey.ModPage_Filter_AllSources),
            option => SelectedSourceFilter = option);
        _defaultSortOption = new ModSortOption(
            null,
            "desc",
            new DynamicLocaleKey(LocaleKey.ModPage_Sort_Default),
            option => SelectedSortOption = option);

        _isUpdatingFilters = true;
        _sourceFilterItems.Add(_allSourcesOption);
        _sortOptionItems.Add(_defaultSortOption);
        SelectedSourceFilter = _allSourcesOption;
        SelectedSortOption = _defaultSortOption;
        _isUpdatingFilters = false;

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

    /// <inheritdoc />
    protected internal override async Task ViewLoaded(CancellationToken cancellationToken)
    {
        if (ActiveDetail is LoadedModDetailState loaded && string.IsNullOrWhiteSpace(loaded.ReadmeMarkdown))
        {
            loaded.SyncFromMod(forceReloadReadme: true);
        }

        if (!_hasFetchedCatalogs && _initialCatalogFetchTask is not { IsCompleted: false })
        {
            _initialCatalogFetchTask = FetchCatalogsCoreAsync(
                shouldForceRefresh: false,
                showErrorToast: false,
                CancellationToken.None);
        }

        await ShowIntroductionIfNeededAsync(cancellationToken);
    }

    private Task WaitForInitialCatalogsAsync(CancellationToken cancellationToken)
    {
        return _initialCatalogFetchTask is { IsCompleted: false } task
            ? task.WaitAsync(cancellationToken)
            : Task.CompletedTask;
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
        FetchCatalogsCoreAsync(shouldForceRefresh: true, showErrorToast: true, cancellationToken);

    /// <summary>
    /// Resets active category, source, and sort filters to their default values while preserving <see cref="SearchText"/>.
    /// </summary>
    [RelayCommand]
    private void ResetFilters() => ResetFiltersCore(shouldClearSearch: false);

    /// <summary>
    /// Clears both <see cref="SearchText"/> and all active filters.
    /// </summary>
    [RelayCommand]
    private void ResetSearchAndFilters() => ResetFiltersCore(shouldClearSearch: true);

    private void ResetFiltersCore(bool shouldClearSearch)
    {
        _isUpdatingFilters = true;
        try
        {
            if (shouldClearSearch)
            {
                SearchText = null;
            }

            _selectedCategoryIds.Clear();
            foreach (var category in _categoryFilterItems)
            {
                category.IsSelected = false;
            }

            SelectedSourceFilter = _allSourcesOption;
            RebuildCategoryAndSortOptions();
            SelectedSortOption = _defaultSortOption;
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();
    }

    /// <summary>
    /// Returns all currently installed mods that have an available compatible update.
    /// </summary>
    public IReadOnlyList<ModItemPresentation> GetUpdatableMods() =>
        _mods.Values
            .AsValueEnumerable()
            .Where(static item => item is { IsInstalled: true, HasUpdate: true })
            .OrderBy(static item => item, InstalledItemComparer)
            .ToArray();

    /// <summary>
    /// Imports a standalone <c>.zip</c> mod archive from <paramref name="path"/> and selects the imported mod.
    /// </summary>
    public Task<ModOperationResult> ImportZipFromPathAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteImportCoreAsync(token => ModManager.ImportZipAsync(path, token), cancellationToken);

    /// <summary>
    /// Imports an unpacked local development directory from <paramref name="path"/> and selects the imported mod.
    /// </summary>
    public Task<ModOperationResult> ImportDirectoryFromPathAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteImportCoreAsync(token => ModManager.ImportDirectoryAsync(path, token), cancellationToken);

    /// <summary>
    /// Batch-imports up to <see cref="ModManager.MaxLocalBatchImportCount"/> local <c>.zip</c> archives
    /// or unpacked development directories in a single runtime transition.
    /// </summary>
    public Task<ModOperationResult> ImportLocalBatchFromPathsAsync(
        IReadOnlyList<ModLocalImportItem> items,
        CancellationToken cancellationToken = default
    ) => ExecuteImportCoreAsync(token => ModManager.ImportLocalBatchAsync(items, token), cancellationToken);

    /// <summary>
    /// Executes an interactive drag-and-drop batch import, presenting any failure dialogs or batch success toast.
    /// </summary>
    internal async Task ImportLocalBatchInteractiveAsync(IReadOnlyList<ModLocalImportItem> items, CancellationToken cancellationToken)
    {
        var result = await ImportLocalBatchFromPathsAsync(items, cancellationToken);
        await PresentOperationResultAsync(result, cancellationToken);

        if (items.Count > 1 && result.Status == ModOperationStatus.Applied)
        {
            ToastHost
                .CreateToast(LocaleKey.ModPage_Toast_BatchImportSucceeded.I18N().Format(items.Count))
                .DismissOnClick()
                .ShowSuccess();
        }
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private async Task ImportZipAsync(CancellationToken cancellationToken)
    {
        var files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = LocaleKey.ModPage_ImportZipPicker_Title.I18N(),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Mod archive")
                    {
                        Patterns = ["*.zip"]
                    }
                ]
            });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var result = await ImportZipFromPathAsync(path, cancellationToken);
        await PresentOperationResultAsync(result, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private async Task ImportDirectoryAsync(CancellationToken cancellationToken)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = LocaleKey.ModPage_ImportDirectoryPicker_Title.I18N(),
                AllowMultiple = false
            });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        var result = await ImportDirectoryFromPathAsync(path, cancellationToken);
        await PresentOperationResultAsync(result, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task ManageSourcesAsync(CancellationToken cancellationToken)
    {
        var dialog = new ModSourcesDialog(ModManager);
        await DialogHost
            .CreateDialog(dialog, LocaleKey.ModPage_SourcesDialog_Title.I18N())
            .WithPrimaryButton(LocaleKey.Common_OK.I18N())
            .WithMaxWidth(720)
            .Dismissible()
            .ShowAsync(cancellationToken);

        if (dialog.HasChanges)
        {
            await FetchCatalogsCoreAsync(shouldForceRefresh: true, showErrorToast: false, cancellationToken);
        }
    }

    [RelayCommand]
    private async Task ShowRestartDetailsAsync(CancellationToken cancellationToken)
    {
        var snapshot = CreateRestartDetailsSnapshot();
        var body = new ModRestartDetailsDialog(snapshot);
        try
        {
            var dialogResult = await DialogHost
                .CreateDialog(body, LocaleKey.ModPage_RestartDialog_Title.I18N())
                .WithPrimaryButton(LocaleKey.ModPage_RestartDialog_RestartButton.I18N())
                .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                .WithMaxWidth(580)
                .Dismissible()
                .ShowAsync(cancellationToken);

            if (dialogResult == DialogResult.Primary)
            {
                (Application.Current as App)?.Restart("--ui");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    [RelayCommand]
    private async Task RestartNormallyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dialogResult = await DialogHost
                .CreateDialog(
                    LocaleKey.ModPage_RestartDialog_SaveWorkWarning.I18N(),
                    LocaleKey.ModPage_SafeMode_RestartDialog_Title.I18N())
                .WithPrimaryButton(LocaleKey.ModPage_SafeMode_RestartNormallyButton.I18N())
                .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                .Dismissible()
                .ShowAsync(cancellationToken);

            if (dialogResult == DialogResult.Primary)
            {
                (Application.Current as App)?.Restart("--ui");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    [RelayCommand]
    private async Task ShowLicenseAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is null || !item.HasLicense) return;

        try
        {
            var licenseText = await LoadCombinedLicenseDocumentAsync(item, cancellationToken);
            var titleArg = !string.IsNullOrWhiteSpace(item.LicenseSpdx)
                ? $"{item.DisplayName} ({item.LicenseSpdx})"
                : item.DisplayName;
            await DialogHost
                .CreateDialog(new ModLicenseDialogView(licenseText), LocaleKey.ModPage_LicenseDialog_Title.I18N().Format(titleArg))
                .WithPrimaryButton(LocaleKey.Common_OK.I18N())
                .Dismissible()
                .ShowAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ToastHost
                .CreateToast(LocaleKey.Common_Error.I18N())
                .WithContent(HandledSystemException.Handle(exception).GetFriendlyMessage())
                .DismissOnClick()
                .ShowError();
        }
    }

    [RelayCommand]
    private void ShowModDetail(ModItemPresentation? item)
    {
        if (item is null) return;

        if (item is { IsInstalled: false, IsEphemeral: false } &&
            SelectedSourceFilter is { Key: not AllFilterKey } filter &&
            item.HasCatalogFromSource(filter.Key))
        {
            item.SelectPreviewCatalog(filter.Key);
        }

        _navigationService.Navigate(MainViewNavigateMessage.ToMod(item.Id), ensureMainWindow: false);
    }

    [RelayCommand]
    private void BackToModList()
    {
        _navigationService.Navigate(MainViewNavigateMessage.ModPageRoute, ensureMainWindow: false, preferGoBack: true);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task UpdateAllModsAsync(CancellationToken cancellationToken)
    {
        var updatable = GetUpdatableMods();
        if (updatable.Count == 0) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                foreach (var item in updatable)
                {
                    token.ThrowIfCancellationRequested();
                    if (!item.CanUpdate || IsPersistenceReconciliationRequired) break;

                    var summary = item.InstalledSummary;
                    await RunPlannedInstallOrUpdateAsync(
                        item,
                        isUpdate: true,
                        preferredSourceId: summary?.SourceId is "builtin" ? null : summary?.SourceId,
                        channel: summary?.PreferredChannel,
                        token);
                }
            },
            ToastExceptionHandler,
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private async Task InstallModAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { CanInstall: true }) return;

        await InstallItemAsync(item, requestedVersion: null, forceConfirmation: false, cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task UpdateModAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { CanUpdate: true }) return Task.CompletedTask;

        var summary = item.InstalledSummary;
        return ExecuteBusyTaskAsync(
            token => RunPlannedInstallOrUpdateAsync(
                item,
                isUpdate: true,
                preferredSourceId: summary?.SourceId is "builtin" ? null : summary?.SourceId,
                channel: summary?.PreferredChannel,
                token),
            ToastExceptionHandler,
            cancellationToken);
    }

    internal Task SwitchModSourceAsync(
        ModItemPresentation? item,
        string targetSourceId,
        CancellationToken cancellationToken = default)
    {
        if (item is null ||
            !CanMutateMods ||
            string.IsNullOrWhiteSpace(targetSourceId) ||
            string.Equals(item.SourceId, targetSourceId, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }

        return InstallItemAsync(
            item,
            requestedVersion: null,
            forceConfirmation: true,
            cancellationToken,
            preferredSourceId: targetSourceId,
            requestedChannel: "stable");
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task UninstallModAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { IsInstalled: true, IsPendingUninstall: false }) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                var preview = CreateUninstallPreview(item);
                var form = new ModUninstallConfirmForm(preview);
                var confirmed = await DialogHost
                    .CreateDialog(form, LocaleKey.ModPage_ConfirmUninstall_DialogTitle.I18N().Format(item.DisplayName))
                    .WithPrimaryButton(LocaleKey.ModPage_UninstallButton_Content.I18N(), buttonStyle: ButtonStyle.Destructive)
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(token) == DialogResult.Primary;
                if (!confirmed) return;

                var result = await ModManager.UninstallAsync(
                    item.Id,
                    shouldDeleteData: form.ShouldDeleteData,
                    shouldCascadeDependents: preview.HasDependentsWarning,
                    shouldRemoveOrphanDependencies: form.ShouldRemoveOrphans,
                    cancellationToken: token);
                await PresentOperationResultAsync(result, token);

                if (ReferenceEquals(ActiveDetailMod, item) &&
                    item is { IsInstalled: false, HasCatalogEntry: false })
                {
                    BackToModList();
                }
            },
            ToastExceptionHandler,
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task CancelPendingOperationAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { HasCancellablePendingOperation: true }) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                var result = await ModManager.CancelPendingOperationAsync(item.Id, token);
                await PresentOperationResultAsync(result, token);
            },
            ToastExceptionHandler,
            cancellationToken);
    }

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task RollbackModAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { CanRollback: true, PreviousVersion: { Length: > 0 } previousVersion }) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            async token =>
            {
                var confirmed = await DialogHost
                    .CreateDialog(
                        LocaleKey.ModPage_ConfirmRollback_Message.I18N().Format(item.DisplayName, previousVersion),
                        LocaleKey.ModPage_ConfirmRollback_DialogTitle.I18N())
                    .WithPrimaryButton(LocaleKey.ModPage_RollbackButton_Content.I18N().Format(previousVersion))
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(token) == DialogResult.Primary;
                if (!confirmed) return;

                var result = await ModManager.RollbackAsync(item.Id, token);
                await PresentOperationResultAsync(result, token);
            },
            ToastExceptionHandler,
            cancellationToken);
    }

    private async Task<ModOperationResult> ExecuteImportCoreAsync(
        Func<CancellationToken, Task<ModOperationResult>> importAction,
        CancellationToken cancellationToken
    )
    {
        ModOperationResult? result = null;
        await ExecuteBusyTaskAsync(
            async token =>
            {
                result = await importAction(token);
                RebuildModels();
            },
            ToastExceptionHandler,
            cancellationToken);

        return result ?? new ModOperationResult { Status = ModOperationStatus.Failed };
    }

    /// <summary>
    /// Reloads an unpacked local development directory mod from disk.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private async Task ReloadLocalDirectoryAsync(ModItemPresentation? item, CancellationToken cancellationToken)
    {
        if (item is not { IsLocalDirectory: true }) return;

        await ExecuteBusyTaskAsync(
            async token =>
            {
                var result = await ModManager.ReloadLocalDirectoryAsync(item.Id, token);
                ReportOperationFailureToast(result);
            },
            ToastExceptionHandler,
            cancellationToken);
    }

    /// <summary>
    /// Opens the tracked unpacked local folder for a development mod.
    /// </summary>
    [RelayCommand]
    private static async Task OpenLocalDirectoryAsync(ModItemPresentation? item)
    {
        if (item?.LocalDirectoryPath is not { Length: > 0 } path || !Directory.Exists(path)) return;

        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    }

    private Task InvokeSetModEnabledAsync(ModItemPresentation item, bool targetEnabled, CancellationToken cancellationToken)
    {
        if (!item.IsInstalled || IsPersistenceReconciliationRequired || item.IsEnabled == targetEnabled) return Task.CompletedTask;

        return ExecuteBusyTaskAsync(
            token => HandleSetModEnabledAsync(item, targetEnabled, token),
            ToastExceptionHandler,
            cancellationToken);
    }

    private async Task HandleSetModEnabledAsync(ModItemPresentation item, bool targetEnabled, CancellationToken cancellationToken)
    {
        var result = await ModManager.SetEnabledAsync(
            item.Id,
            targetEnabled,
            shouldCascadeDependents: false,
            shouldCascadeDependencies: false,
            cancellationToken: cancellationToken);

        if (!targetEnabled &&
            result is { Status: ModOperationStatus.ConfirmationRequired, AffectedDependents.Count: > 0 })
        {
            var dependentNames = FormatModList(result.AffectedDependents);
            var message = LocaleKey.ModPage_ConfirmCascadeDisable_Message.I18N().Format(item.DisplayName, dependentNames);
            var confirmed = await DialogHost
                .CreateDialog(message, LocaleKey.ModPage_ConfirmCascadeDisable_DialogTitle.I18N())
                .WithPrimaryButton(LocaleKey.Common_Yes.I18N(), buttonStyle: ButtonStyle.Destructive)
                .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                .ShowAsync(cancellationToken) == DialogResult.Primary;
            if (!confirmed) return;

            result = await ModManager.SetEnabledAsync(
                item.Id,
                isEnabled: false,
                shouldCascadeDependents: true,
                shouldCascadeDependencies: false,
                cancellationToken: cancellationToken);
        }
        else if (targetEnabled && result.Status == ModOperationStatus.ConfirmationRequired)
        {
            var hasDownloads = result.SolveResult?.Packages.Any(static pkg => !pkg.IsAlreadyInstalledVersion) == true;
            if (hasDownloads || result.PendingLicenses.Count > 0)
            {
                var accepted = await ConfirmInstallPlanAsync(result, item.Id, cancellationToken);
                if (accepted is null) return;

                var summary = item.InstalledSummary;
                result = await RunDownloadWithProgressAsync(
                    item.DisplayName,
                    isUpdate: false,
                    progress => ModManager.InstallAsync(
                        item.Id,
                        preferredSourceId: summary?.SourceId,
                        channel: summary?.PreferredChannel,
                        acceptedLicenses: accepted,
                        progress: progress,
                        cancellationToken: cancellationToken));
            }
            else if (result.AffectedDependencies.Count > 0)
            {
                var dependencyNames = FormatModList(result.AffectedDependencies);
                var message = LocaleKey.ModPage_ConfirmCascadeEnable_Message
                    .I18N()
                    .Format(item.DisplayName, dependencyNames, result.AffectedDependencies.Count);
                var confirmed = await DialogHost
                    .CreateDialog(message, LocaleKey.ModPage_ConfirmCascadeEnable_DialogTitle.I18N())
                    .WithPrimaryButton(LocaleKey.Common_Yes.I18N())
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(cancellationToken) == DialogResult.Primary;
                if (!confirmed) return;

                result = await ModManager.SetEnabledAsync(
                    item.Id,
                    isEnabled: true,
                    shouldCascadeDependents: false,
                    shouldCascadeDependencies: true,
                    cancellationToken: cancellationToken);
            }
        }

        await PresentOperationResultAsync(result, cancellationToken);
    }

    private async Task RunPlannedInstallOrUpdateAsync(
        ModItemPresentation item,
        bool isUpdate,
        string? preferredSourceId,
        string? channel,
        CancellationToken cancellationToken,
        string? versionRange = null,
        bool forceConfirmation = false
    )
    {
        var plan = await ModManager.PlanInstallAsync(
            item.Id,
            preferredSourceId: preferredSourceId,
            versionRange: versionRange,
            channel: channel,
            cancellationToken: cancellationToken);
        if (plan.Status is not (ModOperationStatus.Applied or ModOperationStatus.ConfirmationRequired))
        {
            await PresentOperationResultAsync(plan, cancellationToken);
            return;
        }

        IReadOnlyDictionary<string, ModAcceptedLicense>? accepted = null;
        var hasExtraDownloads = plan.SolveResult?.Packages.Any(pkg =>
            !pkg.IsAlreadyInstalledVersion && !string.Equals(pkg.Id, item.Id, StringComparison.Ordinal)) == true;
        if (forceConfirmation || plan.PendingLicenses.Count > 0 || hasExtraDownloads || plan.AffectedDependencies.Count > 0)
        {
            accepted = await ConfirmInstallPlanAsync(plan, item.Id, cancellationToken);
            if (accepted is null) return;
        }

        var result = await RunDownloadWithProgressAsync(
            item.DisplayName,
            isUpdate,
            progress => isUpdate
                ? ModManager.UpdateAsync(
                    item.Id,
                    channel: channel,
                    acceptedLicenses: accepted,
                    progress: progress,
                    cancellationToken: cancellationToken)
                : ModManager.InstallAsync(
                    item.Id,
                    preferredSourceId: preferredSourceId,
                    versionRange: versionRange,
                    channel: channel,
                    acceptedLicenses: accepted,
                    progress: progress,
                    cancellationToken: cancellationToken));

        await PresentOperationResultAsync(result, cancellationToken);
    }

    private async Task<IReadOnlyDictionary<string, ModAcceptedLicense>?> ConfirmInstallPlanAsync(
        ModOperationResult plan,
        string targetModId,
        CancellationToken cancellationToken
    )
    {
        if (TryGetDialogHost() is not { } dialogHost) return null;

        var preview = BuildInstallPlanPreview(plan, targetModId);
        var form = new ModInstallConfirmForm(preview, ModManager);
        var dialogResult = await dialogHost
            .CreateDialog(form, form.TitleText)
            .WithPrimaryButton(form.PrimaryButtonText)
            .WithCancelButton(LocaleKey.Common_Cancel.I18N())
            .ShowAsync(cancellationToken);
        return dialogResult == DialogResult.Primary ? form.BuildAcceptedLicenses() : null;
    }

    private async Task PresentOperationResultAsync(ModOperationResult result, CancellationToken cancellationToken)
    {
        if (result is { Status: ModOperationStatus.Failed, SolveResult: { } solve })
        {
            var preview = BuildDependencyFailurePreview(solve, result.Message);
            await DialogHost
                .CreateDialog(new ModDependencyErrorDialog(preview), LocaleKey.ModPage_Error_DependenciesUnsatisfied_DialogTitle.I18N())
                .WithPrimaryButton(LocaleKey.Common_OK.I18N())
                .WithMaxWidth(540)
                .Dismissible()
                .ShowAsync(cancellationToken);
            return;
        }

        ReportOperationFailureToast(result);
    }

    /// <summary>
    /// Opens an external HTTP(S) URL in the default browser.
    /// </summary>
    [RelayCommand]
    private static async Task OpenUrlAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;

        await Launcher.LaunchUriAsync(uri);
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

    private void NotifyMutationCommandsCanExecuteChanged()
    {
        ImportZipCommand.NotifyCanExecuteChanged();
        ImportDirectoryCommand.NotifyCanExecuteChanged();
        InstallModCommand.NotifyCanExecuteChanged();
        UpdateModCommand.NotifyCanExecuteChanged();
        UpdateAllModsCommand.NotifyCanExecuteChanged();
        UninstallModCommand.NotifyCanExecuteChanged();
        RollbackModCommand.NotifyCanExecuteChanged();
        CancelPendingOperationCommand.NotifyCanExecuteChanged();
        ReloadLocalDirectoryCommand.NotifyCanExecuteChanged();
        foreach (var item in _mods.Values)
        {
            item.NotifyCanToggleChanged();
            item.NotifyNoticeCommandsCanExecuteChanged();
        }

        if (_activeDetail is LoadedModDetailState loaded)
        {
            loaded.NotifySourceOptionsCanExecuteChanged();
        }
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

    private async Task FetchCatalogsCoreAsync(bool shouldForceRefresh, bool showErrorToast, CancellationToken cancellationToken)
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
                .Where(c => !string.IsNullOrWhiteSpace(c.Error))
                .Select(c => $"{c.Source.Id}: {c.Error}")
                .ToArray();
            CatalogErrorSummary = errors.Length > 0 ? string.Join(Environment.NewLine, errors) : null;

            RebuildModels();

            if (showErrorToast && CatalogErrorSummary is not null)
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
            CatalogErrorSummary = exception.Message;
            if (showErrorToast) ToastExceptionHandler.HandleException(exception, LocaleKey.ModPage_Toast_CatalogRefreshFailed.I18N());
        }
        finally
        {
            IsInitialCatalogLoading = false;
        }
    }

    /// <summary>
    /// Runs an asynchronous download/install delegate while displaying a bottom-right progress toast.
    /// </summary>
    private async Task<ModOperationResult> RunDownloadWithProgressAsync(
        string displayName,
        bool isUpdate,
        Func<IProgress<double>, Task<ModOperationResult>> execute
    )
    {
        var progress = new Progress<double>();
        using var closeToastCts = new CancellationTokenSource();
        var toastTitle = (isUpdate ? LocaleKey.ModPage_ProgressToast_Updating : LocaleKey.ModPage_ProgressToast_Installing)
            .I18N()
            .Format(displayName);

        ToastHost
            .CreateToast(toastTitle)
            .WithProgress(progress)
            .WithCancellationToken(closeToastCts.Token)
            .OnBottomRight()
            .ShowInfo();

        try
        {
            var result = await execute(progress);
            await closeToastCts.CancelAsync();
            return result;
        }
        finally
        {
            if (!closeToastCts.IsCancellationRequested)
            {
                await closeToastCts.CancelAsync();
            }
        }
    }

    /// <summary>
    /// Projects an interactive installation plan result into View-ready display entries.
    /// </summary>
    public ModInstallPlanPreview BuildInstallPlanPreview(ModOperationResult plan, string targetModId)
    {
        var packagesToApply = (plan.SolveResult?.Packages ?? [])
            .Where(static pkg => !pkg.IsAlreadyInstalledVersion)
            .ToArray();
        var packageEntries = new List<ModInstallPackageEntry>(packagesToApply.Length);
        var sourcesById = ModManager.Sources.ToDictionary(static s => s.Id, StringComparer.Ordinal);
        var hasUnsigned = false;

        foreach (var pkg in packagesToApply)
        {
            var item = FindItem(pkg.Id);
            var displayName = item?.DisplayName ?? pkg.Id;
            var sourceNameKey = CreateSourceNameKey(pkg.SourceId);
            var catalogSnapshot = _catalogs.FirstOrDefault(c => string.Equals(c.Source.Id, pkg.SourceId, StringComparison.Ordinal));
            var configuredSource = sourcesById.GetValueOrDefault(pkg.SourceId);
            var isSigned = configuredSource?.IsSignatureRequired == true ||
                !string.IsNullOrWhiteSpace(configuredSource?.PublicKey) ||
                !string.IsNullOrWhiteSpace(catalogSnapshot?.Index?.PublicKey);

            IDynamicLocaleKey publisherBadgeKey;
            if (Modding.ModManager.IsOfficialFirstPartyMod(pkg.Id, pkg.SourceId, isSigned))
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Official);
            }
            else if (string.Equals(pkg.SourceId, Modding.ModManager.OfficialSourceId, StringComparison.Ordinal))
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_Community);
            }
            else
            {
                publisherBadgeKey = new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_ThirdParty);
                if (!isSigned && !string.Equals(pkg.SourceId, Modding.ModManager.BuiltInSourceId, StringComparison.Ordinal))
                {
                    hasUnsigned = true;
                }
            }

            var verification = ModItemPresentation.ComputeVerification(
                pkg.Id,
                pkg.SourceId,
                sourceNameKey,
                item?.FindCatalogFromSource(pkg.SourceId),
                configuredSource,
                ephemeralProbe: null);
            var prevInstalled = item?.InstalledSummary;
            var prevSourceNameKey = prevInstalled is not null &&
                !string.Equals(prevInstalled.SourceId, pkg.SourceId, StringComparison.Ordinal)
                    ? CreateSourceNameKey(prevInstalled.SourceId)
                    : null;
            long? artifactSize = pkg.IndexVersion?.Artifact.Size is > 0 and var size ? size : null;
            packageEntries.Add(
                new ModInstallPackageEntry(
                    Id: pkg.Id,
                    DisplayName: displayName,
                    Version: pkg.Version,
                    SourceNameKey: sourceNameKey,
                    IconSource: item?.IconSource,
                    Size: artifactSize,
                    LicenseSpdx: pkg.IndexEntry?.License?.Spdx ?? item?.LicenseSpdx,
                    SourceBadge: ComputeSourceBadge(pkg.SourceId, isSigned),
                    PublisherBadgeKey: publisherBadgeKey,
                    TrustIcon: verification.Icon,
                    TrustToolTipKey: verification.TextKey,
                    IsTrusted: verification.IsTrusted,
                    IsTrustWarning: verification.IsWarning,
                    PreviousVersion: prevInstalled?.Version,
                    PreviousSourceNameKey: prevSourceNameKey));
        }

        var licenseEntries = plan.PendingLicenses
            .AsValueEnumerable()
            .Select(requirement =>
            {
                var displayName = FindItem(requirement.ModId)?.DisplayName ?? requirement.ModId;
                var summaryText = LocaleKey.ModPage_ConfirmInstall_LicenseEntry
                    .I18N()
                    .Format(displayName, requirement.Version, requirement.Spdx);
                return new ModInstallLicenseEntry(
                    requirement.ModId,
                    requirement.Spdx,
                    summaryText,
                    requirement.SourceId,
                    requirement.LicenseDocumentReference);
            })
            .ToArray();
        var licensesByModId = new Dictionary<string, ModInstallLicenseEntry>(StringComparer.Ordinal);
        foreach (var license in licenseEntries)
        {
            licensesByModId.TryAdd(license.ModId, license);
        }

        ModInstallPackageEntry? heroPackage = null;
        var dependencies = new List<ModInstallDependencyEntry>(packageEntries.Count);
        var addedDependencyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in packageEntries)
        {
            if (heroPackage is null && string.Equals(entry.Id, targetModId, StringComparison.Ordinal))
            {
                heroPackage = entry;
                continue;
            }

            addedDependencyIds.Add(entry.Id);
            dependencies.Add(
                new ModInstallDependencyEntry(
                    Id: entry.Id,
                    DisplayName: entry.DisplayName,
                    IconSource: entry.IconSource,
                    SourceNameKey: entry.SourceNameKey,
                    VersionLabel: entry.VersionLabel,
                    PreviousVersionLabel: entry.HasVersionChange ? entry.PreviousVersionLabel : null,
                    Action: MapDependencyAction(entry.Kind),
                    IsTrustWarning: entry.IsTrustWarning,
                    License: licensesByModId.GetValueOrDefault(entry.Id)));
        }

        var disabledDependencies = plan.AffectedDependencies.Count > 0
            ? plan.AffectedDependencies
            : (plan.SolveResult?.Packages ?? [])
            .AsValueEnumerable()
            .Select(static pkg => pkg.Id)
            .Where(id =>
                !string.Equals(id, targetModId, StringComparison.Ordinal) &&
                FindItem(id) is { IsInstalled: true, IsEnabled: false })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        foreach (var depId in disabledDependencies)
        {
            if (!addedDependencyIds.Add(depId)) continue;

            var existing = FindItem(depId);
            dependencies.Add(
                new ModInstallDependencyEntry(
                    Id: depId,
                    DisplayName: existing?.DisplayName ?? depId,
                    IconSource: existing?.IconSource,
                    SourceNameKey: existing?.SourceDisplayNameKey ?? DirectLocaleKey.Empty,
                    VersionLabel: existing is not null ? $"v{ModInstallPackageEntry.StripBuildMetadata(existing.Version)}" : string.Empty,
                    PreviousVersionLabel: null,
                    Action: ModInstallDependencyAction.Enable,
                    IsTrustWarning: existing?.Verification.IsWarning ?? false,
                    License: licensesByModId.GetValueOrDefault(depId)));
        }

        return new ModInstallPlanPreview(
            heroPackage,
            dependencies,
            licenseEntries,
            hasUnsigned);
    }

    private static ModInstallDependencyAction MapDependencyAction(ModInstallPlanKind kind)
    {
        return kind switch
        {
            ModInstallPlanKind.Update => ModInstallDependencyAction.Update,
            ModInstallPlanKind.Downgrade => ModInstallDependencyAction.Downgrade,
            ModInstallPlanKind.SwitchSource => ModInstallDependencyAction.SwitchSource,
            _ => ModInstallDependencyAction.Install
        };
    }

    internal static ModSourceBadge? ComputeSourceBadge(string sourceId, bool isSigned)
    {
        return sourceId switch
        {
            BuiltInSourceId => new ModSourceBadge(TablerIconKind.RosetteDiscountCheck, IsTrusted: true, IsWarning: false),
            Modding.ModManager.OfficialSourceId when isSigned =>
                new ModSourceBadge(TablerIconKind.RosetteDiscountCheck, IsTrusted: true, IsWarning: false),
            ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId => null,
            _ when isSigned => new ModSourceBadge(TablerIconKind.ShieldCheck, IsTrusted: false, IsWarning: false),
            _ => new ModSourceBadge(TablerIconKind.ShieldExclamation, IsTrusted: false, IsWarning: true)
        };
    }

    /// <summary>
    /// Creates a View-ready preview of affected dependents and orphan auto-dependencies before uninstalling <paramref name="item"/>.
    /// </summary>
    public ModUninstallPreview CreateUninstallPreview(ModItemPresentation item)
    {
        var dependents = ModManager.GetReverseDependents(item.Id, shouldIncludeDisabled: true);
        var removeSet = new HashSet<string>(dependents, StringComparer.Ordinal) { item.Id };
        var orphans = ModManager.GetOrphanAutoDependencies(removeSet);

        var message = LocaleKey.ModPage_ConfirmUninstall_Message.I18N().Format(item.DisplayName);
        var dependentsWarning = dependents.Count > 0
            ? LocaleKey.ModPage_ConfirmUninstall_DependentsWarning.I18N().Format(FormatModList(dependents))
            : null;
        var orphansLabel = orphans.Count > 0
            ? LocaleKey.ModPage_ConfirmUninstall_RemoveOrphansCheckBox.I18N().Format(FormatModList(orphans))
            : null;

        return new ModUninstallPreview(item.Id, item.DisplayName, message, dependentsWarning, orphansLabel);
    }

    /// <summary>
    /// Creates a View-ready summary of pending restart entries and combined diagnostic logs.
    /// </summary>
    public ModRestartDetailsSnapshot CreateRestartDetailsSnapshot(IReadOnlyList<ModDiagnostic>? extraDiagnostics = null)
    {
        var pendingEntries = ModManager.InstalledMods
            .AsValueEnumerable()
            .Where(static summary => summary.IsPendingRestart)
            .Select(static summary =>
            {
                var displayName = ModLocalizedText.Resolve(summary.Name, summary.Id);
                return summary.PendingRestartKind switch
                {
                    ModPendingRestartKind.Uninstall => new ModRestartPendingEntry(
                        TablerIconKind.Trash,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionUninstall)),
                    ModPendingRestartKind.Update when summary.PendingOperation?.TargetInstallation is { } targetSlot =>
                        new ModRestartPendingEntry(
                            TablerIconKind.Refresh,
                            displayName,
                            new FormattedDynamicLocaleKey(
                                LocaleKey.ModPage_RestartDialog_ActionUpdate,
                                new DirectLocaleKey(targetSlot.Version))),
                    ModPendingRestartKind.Enable => new ModRestartPendingEntry(
                        TablerIconKind.PlugConnected,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionEnable)),
                    _ => new ModRestartPendingEntry(
                        TablerIconKind.PlugOff,
                        displayName,
                        new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_ActionDisable))
                };
            })
            .ToArray();

        var combinedDiagnostics = (extraDiagnostics is { Count: > 0 } ? extraDiagnostics : [])
            .AsValueEnumerable()
            .Concat(ModManager.RestartDiagnostics)
            .GroupBy(static d => $"{d.ModId}|{d.Code}|{d.Detail}", StringComparer.Ordinal)
            .Select(static g => g.First())
            .ToArray();

        var diagnosticText = combinedDiagnostics.Length > 0
            ? string.Join(
                Environment.NewLine,
                combinedDiagnostics.Select(static d =>
                    string.IsNullOrWhiteSpace(d.ModId)
                        ? $"[{d.Code}] {d.Detail}"
                        : $"[{d.ModId} / {d.Code}] {d.Detail}"))
            : null;

        var explanationKey = IsPersistenceReconciliationRequired
            ? new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_PersistenceDescription)
            : pendingEntries.Length > 0
                ? new DynamicLocaleKey(LocaleKey.ModPage_RestartDialog_Explanation)
                : new DynamicLocaleKey(LocaleKey.ModPage_RestartRequired_StartupFault_Description);

        return new ModRestartDetailsSnapshot(pendingEntries, diagnosticText, explanationKey);
    }

    /// <summary>
    /// Displays an error or warning toast when <paramref name="result"/> indicates failures; remains silent on success or restart-pending states.
    /// </summary>
    public void ReportOperationFailureToast(ModOperationResult result)
    {
        switch (result.Status)
        {
            case ModOperationStatus.CompletedWithErrors:
                ToastHost
                    .CreateToast(LocaleKey.ModPage_Toast_OperationCompletedWithErrors.I18N(), FormatConciseFailureSummary(result))
                    .OnBottomRight()
                    .DismissOnClick()
                    .ShowWarning();
                break;
            case ModOperationStatus.Failed:
            case ModOperationStatus.ConfirmationRequired:
                ToastHost
                    .CreateToast(LocaleKey.ModPage_Toast_OperationFailed.I18N(), FormatConciseFailureSummary(result))
                    .OnBottomRight()
                    .DismissOnClick()
                    .ShowError();
                break;
        }
    }

    /// <summary>
    /// Formats a concise single-line summary for diagnostic or operation failures.
    /// </summary>
    public string? FormatConciseFailureSummary(ModOperationResult result)
    {
        if (result.Diagnostics.Count > 0)
        {
            var firstDiagnostic = result.Diagnostics[0];
            var formatted = ModDiagnosticFormatter.Format(firstDiagnostic);

            var modLabel = firstDiagnostic.ModId is { Length: > 0 } modId && FindItem(modId) is { } modItem
                ? modItem.DisplayName
                : firstDiagnostic.ModId;
            var title = formatted.TitleKey.ToString() ?? string.Empty;
            var summary = formatted.SummaryKey.ToString();
            var header = !string.IsNullOrWhiteSpace(modLabel)
                ? $"{modLabel}: {title}"
                : title;

            return !string.IsNullOrWhiteSpace(summary) && !string.Equals(summary, title, StringComparison.Ordinal)
                ? $"{header} — {summary}"
                : header;
        }

        return result.MessageKey?.ToString() ?? result.Message;
    }

    private IDynamicLocaleKey CreateSourceNameKey(string sourceId)
    {
        var matching = _catalogs.FirstOrDefault(c => string.Equals(c.Source.Id, sourceId, StringComparison.Ordinal));
        if (matching?.Index?.Title is { Count: > 0 } titleMap && ModLocalizedText.ResolveEntry(titleMap) is { } localized)
        {
            return new DirectLocaleKey(localized);
        }

        return ModLocalizedText.CreateSourceDisplayNameKey(sourceId);
    }

    /// <summary>
    /// Builds a structured dependency failure preview for dialog presentation.
    /// </summary>
    public static ModDependencyFailurePreview BuildDependencyFailurePreview(ModSolveResult solve, string? fallbackMessage)
    {
        if (!solve.IsSuccess)
        {
            var missingClauses = solve.Conflicts
                .AsValueEnumerable()
                .Where(static clause => clause.Reason.Contains("was not found in any eligible source", StringComparison.Ordinal))
                .Select(static clause => new ModDependencyIssueEntry(
                    TablerIconKind.PackageOff,
                    clause.DependencyId,
                    clause.RequiredRange))
                .Distinct()
                .ToArray();

            if (missingClauses.Length > 0)
            {
                return new ModDependencyFailurePreview(
                    new DynamicLocaleKey(LocaleKey.ModPage_Error_MissingDependencies_Header),
                    missingClauses);
            }

            var conflictClauses = solve.Conflicts
                .AsValueEnumerable()
                .Select(static clause => new ModDependencyIssueEntry(
                    TablerIconKind.ArrowsDiff,
                    clause.ConsumerId is { Length: > 0 } consumer
                        ? $"{consumer}  →  {clause.DependencyId}"
                        : clause.DependencyId,
                    clause.Reason))
                .Distinct()
                .ToArray();

            if (conflictClauses.Length == 0 && !string.IsNullOrWhiteSpace(solve.FailureSummary))
            {
                conflictClauses =
                [
                    new ModDependencyIssueEntry(
                        TablerIconKind.ArrowsDiff,
                        solve.FailureSummary,
                        Detail: null)
                ];
            }

            return new ModDependencyFailurePreview(
                new DynamicLocaleKey(LocaleKey.ModPage_Error_DependencyConflict_Header),
                conflictClauses);
        }

        var missing = solve.Packages
            .AsValueEnumerable()
            .Where(static pkg => !pkg.IsAlreadyInstalledVersion)
            .Select(static pkg => new ModDependencyIssueEntry(TablerIconKind.PackageOff, pkg.Id, $"v{pkg.Version}"))
            .Distinct()
            .ToArray();

        if (missing.Length > 0)
        {
            return new ModDependencyFailurePreview(
                new DynamicLocaleKey(LocaleKey.ModPage_Error_MissingDependencies_Header),
                missing);
        }

        ModDependencyIssueEntry[] fallbackEntries = string.IsNullOrWhiteSpace(fallbackMessage)
            ? []
            : [new ModDependencyIssueEntry(TablerIconKind.ArrowsDiff, fallbackMessage, Detail: null)];
        return new ModDependencyFailurePreview(
            new DynamicLocaleKey(LocaleKey.ModPage_Error_DependencyConflict_Header),
            fallbackEntries);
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

        _isUpdatingFilters = true;
        try
        {
            RebuildSourceFilters();
            RebuildCategoryAndSortOptions();
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();
        _activeDetail?.RefreshLocale();
    }

    private void RebuildModels()
    {
        IsRestartRequired = ModManager.IsRestartRequired;
        IsPersistenceReconciliationRequired = ModManager.IsPersistenceReconciliationRequired;
        var hasPendingRestartEntries = ModManager.InstalledMods.AsValueEnumerable()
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
            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Quarantined_Description, new DirectLocaleKey(string.Join(", ", quarantined)))
            : null;
        var revoked = ModManager.RevokedModIds;
        RevokedModsDescriptionKey = revoked.Count > 0
            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Revoked_Description, new DirectLocaleKey(string.Join(", ", revoked)))
            : null;

        var host = ModManager.HostEnvironment;
        var installedById = ModManager.InstalledMods.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var sourcesById = ModManager.Sources.ToDictionary(source => source.Id, StringComparer.Ordinal);

        _isUpdatingFilters = true;
        try
        {
            RebuildSourceFilters();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        var catalogById = BuildCatalogLookup(host);
        var allIds = new HashSet<string>(installedById.Keys, StringComparer.Ordinal);
        allIds.UnionWith(catalogById.Keys);

        // Remove stale entries before reusing surviving presentation objects by stable ModId.
        foreach (var staleId in _mods.Keys.AsValueEnumerable().Where(id => !allIds.Contains(id)).ToArray())
        {
            _mods.Remove(staleId);
        }

        foreach (var id in allIds)
        {
            installedById.TryGetValue(id, out var installed);
            IReadOnlyList<ResolvedCatalogItem> availableCatalogs = catalogById.TryGetValue(id, out var list)
                ? list
                : [];

            if (!_mods.TryGetValue(id, out var presentation))
            {
                presentation = new ModItemPresentation(this, id);
                _mods[id] = presentation;
            }

            var catalog = SelectPrimaryCatalog(installed, availableCatalogs, presentation.SelectedPreviewSourceId);
            var owningSourceId = installed?.SourceId ?? catalog?.Source.Id;
            ModSourceInfo? configuredSource = null;
            if (owningSourceId is not null)
            {
                sourcesById.TryGetValue(owningSourceId, out configuredSource);
            }

            var updateVersion = ResolveAvailableUpdateVersion(installed, catalog, host);
            presentation.Update(
                installed,
                catalog,
                availableCatalogs,
                configuredSource,
                updateVersion,
                IsPersistenceReconciliationRequired);
        }

        _isUpdatingFilters = true;
        try
        {
            RebuildCategoryAndSortOptions();
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();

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
                    loaded.ReplaceMod(trackedMod);
                    OnPropertyChanged(nameof(ActiveDetailMod));
                }
                else
                {
                    loaded.SyncFromMod(forceReloadReadme: string.IsNullOrWhiteSpace(loaded.ReadmeMarkdown));
                }
            }
            else if (!loaded.Mod.IsEphemeral)
            {
                ActiveDetail = null;
            }
        }
        else if (_activeDetail is { } pendingDetail && _mods.TryGetValue(pendingDetail.TargetModId, out var nowAvailable))
        {
            ActiveDetail = new LoadedModDetailState(this, nowAvailable);
        }
    }

    private static ResolvedCatalogItem? SelectPrimaryCatalog(
        ModSummary? installed,
        IReadOnlyList<ResolvedCatalogItem> availableCatalogs,
        string? selectedPreviewSourceId)
    {
        if (availableCatalogs.Count == 0) return null;

        if (installed is not null)
        {
            return availableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, installed.SourceId, StringComparison.Ordinal))
                ?? availableCatalogs.FirstOrDefault(static c => c.CompatibleVersion is not null)
                ?? availableCatalogs[0];
        }

        if (!string.IsNullOrWhiteSpace(selectedPreviewSourceId) &&
            availableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, selectedPreviewSourceId, StringComparison.Ordinal)) is { } previewMatch)
        {
            return previewMatch;
        }

        return availableCatalogs.FirstOrDefault(static c => c.CompatibleVersion is not null) ?? availableCatalogs[0];
    }

    private Dictionary<string, List<ResolvedCatalogItem>> BuildCatalogLookup(ModHostEnvironment? host)
    {
        var result = new Dictionary<string, List<ResolvedCatalogItem>>(StringComparer.Ordinal);

        for (var sourceOrder = 0; sourceOrder < _catalogs.Count; sourceOrder++)
        {
            var catalog = _catalogs[sourceOrder];
            if (catalog.Index is null) continue;

            for (var modOrder = 0; modOrder < catalog.Index.Mods.Length; modOrder++)
            {
                var entry = catalog.Index.Mods[modOrder];
                if (!result.TryGetValue(entry.Id, out var bucket))
                {
                    bucket = [];
                    result[entry.Id] = bucket;
                }
                else if (bucket.Any(existing => string.Equals(existing.Source.Id, catalog.Source.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                bucket.Add(
                    CreateResolvedCatalogItem(
                        catalog.Source,
                        catalog.Index,
                        entry,
                        host,
                        sourceOrder,
                        modOrder,
                        catalog.ActiveIndexUri));
            }
        }

        return result;
    }

    private static ModIndexVersion? SelectCompatibleVersion(
        ModIndexEntry entry,
        ModHostEnvironment? host,
        out IDynamicLocaleKey? incompatibilityReason,
        string? exactVersion = null,
        string? preferredChannel = null
    )
    {
        incompatibilityReason = null;
        if (entry.Versions.Length == 0)
        {
            incompatibilityReason = new DynamicLocaleKey(LocaleKey.ModPage_Incompatible_NoPackagedVersions);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(exactVersion))
        {
            var matched = entry.Versions.FirstOrDefault(v => AreVersionsEquivalent(v.Version, exactVersion));
            if (matched is null)
            {
                incompatibilityReason = new DynamicLocaleKey(LocaleKey.ModPage_Incompatible_NoPackagedVersions);
                return null;
            }

            if (host is null) return matched;

            var parsedHostVersion = ModCompatibility.ParseVersion(host.HostVersion);
            var parsedApiVersion = ModCompatibility.ParseVersion(host.ModApiVersion);
            if (IsVersionHostCompatible(matched, host.RuntimeIdentifier, parsedHostVersion, parsedApiVersion, host.HostFramework))
            {
                return matched;
            }

            incompatibilityReason = DescribeIncompatibility(entry, host);
            return null;
        }

        var targetChannel = string.IsNullOrWhiteSpace(preferredChannel) ? "stable" : preferredChannel;
        entry.Channels.TryGetValue(targetChannel, out var preferredChannelVersion);

        if (host is null)
        {
            return entry.Versions
                .AsValueEnumerable()
                .OrderByDescending(v => preferredChannelVersion is not null && AreVersionsEquivalent(v.Version, preferredChannelVersion))
                .ThenByDescending(static v => ParseVersionSafe(v.Version))
                .FirstOrDefault();
        }

        var hostVersion = ModCompatibility.ParseVersion(host.HostVersion);
        var modApiVersion = ModCompatibility.ParseVersion(host.ModApiVersion);

        var compatible = entry.Versions
            .AsValueEnumerable()
            .Where(version => IsVersionHostCompatible(version, host.RuntimeIdentifier, hostVersion, modApiVersion, host.HostFramework))
            .OrderByDescending(version => preferredChannelVersion is not null && AreVersionsEquivalent(version.Version, preferredChannelVersion))
            .ThenByDescending(static version => ParseVersionSafe(version.Version))
            .FirstOrDefault();

        if (compatible is not null) return compatible;

        incompatibilityReason = DescribeIncompatibility(entry, host);
        return null;
    }

    private static bool AreVersionsEquivalent(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;

        if (SemanticVersion.TryParse(left, out var parsedLeft) && SemanticVersion.TryParse(right, out var parsedRight))
        {
            return parsedLeft.Equals(parsedRight);
        }

        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveAvailableUpdateVersion(
        ModSummary? installed,
        ResolvedCatalogItem? primaryCatalog,
        ModHostEnvironment? host
    )
    {
        if (installed is null ||
            installed.PinnedVersion is not null ||
            installed.SourceId is ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId)
        {
            return null;
        }

        var installedVersion = ParseVersionSafe(installed.Version);
        ModIndexVersion? candidate = null;

        // Prefer updates from the source that originally installed the mod when that catalog is available.
        var matchingSource = _catalogs.FirstOrDefault(c =>
            string.Equals(c.Source.Id, installed.SourceId, StringComparison.Ordinal) && c.Index is not null);
        var matchingEntry = matchingSource?.Index?.Mods.FirstOrDefault(m => string.Equals(m.Id, installed.Id, StringComparison.Ordinal));
        if (matchingEntry is not null)
        {
            candidate = SelectCompatibleVersion(matchingEntry, host, out _);
        }
        else if (installed.SourceId != BuiltInSourceId && primaryCatalog?.CompatibleVersion is { } compatible)
        {
            candidate = compatible;
        }

        if (candidate is null) return null;

        if (string.Equals(installed.SourceId, Modding.ModManager.OfficialSourceId, StringComparison.Ordinal) &&
            ModManager is ModManager { OfficialRevocations: { } officialRevocations } &&
            officialRevocations.FindMatching(installed.Id, candidate.Version, candidate.Artifact.Sha256, "disable") is not null)
        {
            return null;
        }

        var candidateVersion = ParseVersionSafe(candidate.Version);
        return candidateVersion > installedVersion ? candidate.Version : null;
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

    private void RebuildSourceFilters()
    {
        var previousKey = SelectedSourceFilter?.Key ?? AllFilterKey;
        var next = new List<ModFilterOption> { _allSourcesOption };

        foreach (var catalog in _catalogs)
        {
            if (catalog.Index is null || catalog.Index.Mods.Length == 0) continue;

            var localizedTitle = catalog.Index.Title is { Count: > 0 } rawTitle
                ? ModLocalizedText.ResolveEntry(rawTitle)
                : null;
            var label = !string.IsNullOrWhiteSpace(localizedTitle)
                ? new DirectLocaleKey(localizedTitle)
                : ModLocalizedText.CreateSourceDisplayNameKey(catalog.Source.Id);

            next.Add(new ModFilterOption(catalog.Source.Id, label, option => SelectedSourceFilter = option));
        }

        SyncCollection(_sourceFilterItems, next);
        SelectedSourceFilter = _sourceFilterItems.FirstOrDefault(item => string.Equals(item.Key, previousKey, StringComparison.Ordinal))
            ?? _allSourcesOption;
        UpdateOptionSelection(_sourceFilterItems, SelectedSourceFilter);
    }

    private void RebuildCategoryAndSortOptions()
    {
        var previousSort = SelectedSortOption?.Key;
        var activeSourceKey = SelectedSourceFilter?.Key;

        var categories = new Dictionary<string, Dictionary<string, string>?>(StringComparer.Ordinal);
        var sortKeys = new Dictionary<string, ModIndexSortKeyDeclaration>(StringComparer.Ordinal);

        foreach (var catalog in _catalogs)
        {
            if (catalog.Index is null) continue;
            if (activeSourceKey is not null &&
                activeSourceKey != AllFilterKey &&
                !string.Equals(catalog.Source.Id, activeSourceKey, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var (categoryId, declaration) in catalog.Index.Metadata.Categories)
            {
                categories.TryAdd(categoryId, declaration.Title);
            }

            foreach (var modEntry in catalog.Index.Mods)
            {
                if (!string.IsNullOrWhiteSpace(modEntry.Metadata.Category))
                {
                    categories.TryAdd(modEntry.Metadata.Category, null);
                }
            }

            foreach (var (sortKeyId, declaration) in catalog.Index.Metadata.SortKeys)
            {
                sortKeys.TryAdd(sortKeyId, declaration);
            }
        }

        var nextCategories = new List<ModFilterOption>(categories.Count);
        foreach (var (categoryId, titleMap) in categories.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var title = titleMap is not null ? ModLocalizedText.Resolve(titleMap, categoryId) : categoryId;
            nextCategories.Add(
                new ModFilterOption(
                    categoryId,
                    new DirectLocaleKey(title),
                    ToggleCategoryFilter)
                {
                    IsSelected = _selectedCategoryIds.Contains(categoryId)
                });
        }

        _selectedCategoryIds.IntersectWith(categories.Keys);
        SyncCollection(_categoryFilterItems, nextCategories);
        foreach (var option in _categoryFilterItems)
        {
            option.IsSelected = _selectedCategoryIds.Contains(option.Key);
        }

        var nextSorts = new List<ModSortOption> { _defaultSortOption };
        foreach (var (sortKeyId, declaration) in sortKeys)
        {
            nextSorts.Add(
                new ModSortOption(
                    sortKeyId,
                    declaration.Order,
                    new DirectLocaleKey(ModLocalizedText.Resolve(declaration.Title, sortKeyId)),
                    option => SelectedSortOption = option));
        }

        SyncCollection(_sortOptionItems, nextSorts);
        SelectedSortOption =
            _sortOptionItems.AsValueEnumerable().FirstOrDefault(item => string.Equals(item.Key, previousSort, StringComparison.Ordinal))
            ?? _defaultSortOption;
        UpdateOptionSelection(_sortOptionItems, SelectedSortOption);
    }

    private void ToggleCategoryFilter(ModFilterOption option)
    {
        if (!_selectedCategoryIds.Add(option.Key))
        {
            _selectedCategoryIds.Remove(option.Key);
        }

        option.IsSelected = _selectedCategoryIds.Contains(option.Key);
        if (_isUpdatingFilters) return;

        RebuildActiveFilterChips();
        NotifyFilterStateChanged();
        RebuildSections();
    }

    private void RebuildActiveFilterChips()
    {
        var next = new List<ModActiveFilterChip>();

        foreach (var option in _categoryFilterItems)
        {
            if (_selectedCategoryIds.Contains(option.Key))
            {
                var captured = option;
                next.Add(new ModActiveFilterChip($"cat:{option.Key}", option.TitleKey, () => ToggleCategoryFilter(captured)));
            }
        }

        if (SelectedSourceFilter is { Key: not AllFilterKey } sourceOption)
        {
            next.Add(new ModActiveFilterChip($"src:{sourceOption.Key}", sourceOption.TitleKey, () => SelectedSourceFilter = _allSourcesOption));
        }

        if (SelectedSortOption is { Key: not null } sortOption)
        {
            next.Add(new ModActiveFilterChip($"sort:{sortOption.Key}", sortOption.TitleKey, () => SelectedSortOption = _defaultSortOption));
        }

        SyncCollection(_activeFilterChips, next);
    }

    private void NotifyFilterStateChanged()
    {
        OnPropertyChanged(nameof(HasMultipleSources));
        OnPropertyChanged(nameof(HasCategoryFilters));
        OnPropertyChanged(nameof(HasSortOptions));
        OnPropertyChanged(nameof(HasFilterMenu));
        OnPropertyChanged(nameof(HasActiveSearchOrFilter));
        OnPropertyChanged(nameof(IsNoSearchResults));
    }

    private void RebuildSections()
    {
        var query = SearchText?.Trim();
        var hasCategoryFilter = _selectedCategoryIds.Count > 0;
        var sourceKey = SelectedSourceFilter?.Key;
        var hasExplicitSourceFilter = sourceKey is { Length: > 0 } && !string.Equals(sourceKey, AllFilterKey, StringComparison.Ordinal);
        var hasActiveSearchOrFilter = HasActiveSearchOrFilter;

        var allItems = _mods.Values;
        var installedFiltered = new List<ModItemPresentation>();
        var catalogByCategory = new Dictionary<string, List<ModItemPresentation>>(StringComparer.Ordinal);
        var hasAnyCatalogMods = false;
        var updateCount = 0;

        foreach (var item in allItems)
        {
            if (item is { IsInstalled: true, HasUpdate: true })
            {
                updateCount++;
            }

            if (item.HasCatalogEntry)
            {
                hasAnyCatalogMods = true;
            }

            if (item.IsInstalled &&
                MatchesSearch(item, query) &&
                (!hasCategoryFilter || (item.CategoryId is { } installedCategoryId && _selectedCategoryIds.Contains(installedCategoryId))))
            {
                installedFiltered.Add(item);
            }

            if (item.HasCatalogEntry &&
                MatchesSearch(item, query) &&
                (!hasExplicitSourceFilter || (sourceKey is not null && item.HasCatalogFromSource(sourceKey))))
            {
                var categoryKey = !string.IsNullOrWhiteSpace(item.CategoryId)
                    ? item.CategoryId
                    : UncategorizedSectionKey;
                if (!catalogByCategory.TryGetValue(categoryKey, out var bucket))
                {
                    bucket = [];
                    catalogByCategory[categoryKey] = bucket;
                }

                bucket.Add(item);
            }
        }

        installedFiltered.Sort(InstalledItemComparer);
        InstalledSection.IsAlwaysShown = true;
        InstalledSection.EmptyMessageKey = hasActiveSearchOrFilter
            ? new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyInstalledFiltered)
            : new DynamicLocaleKey(LocaleKey.ModPage_EmptyInstalled_Description);
        InstalledSection.UpdateItems(installedFiltered);

        var discoverComparer = BuildDiscoverComparer(SelectedSortOption);
        var desiredSections = new List<ModSectionPresentation>();

        foreach (var categoryOption in _categoryFilterItems)
        {
            if (hasCategoryFilter && !_selectedCategoryIds.Contains(categoryOption.Key))
            {
                continue;
            }

            if (!catalogByCategory.TryGetValue(categoryOption.Key, out var bucket))
            {
                bucket = [];
            }
            else if (bucket.Count > 1)
            {
                bucket.Sort(discoverComparer);
            }

            var section = GetOrCreateCategorySection(categoryOption.Key, categoryOption.TitleKey);
            section.TitleKey = categoryOption.TitleKey;
            section.IsAlwaysShown = hasCategoryFilter;
            section.EmptyMessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyCategory);
            section.UpdateItems(bucket);

            if (section.IsVisible)
            {
                desiredSections.Add(section);
            }
        }

        if (!hasCategoryFilter &&
            catalogByCategory.TryGetValue(UncategorizedSectionKey, out var uncategorizedBucket) &&
            uncategorizedBucket.Count > 0)
        {
            if (uncategorizedBucket.Count > 1)
            {
                uncategorizedBucket.Sort(discoverComparer);
            }

            var uncategorizedTitleKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_Uncategorized_Header);
            var uncategorizedSection = GetOrCreateCategorySection(UncategorizedSectionKey, uncategorizedTitleKey);
            uncategorizedSection.TitleKey = uncategorizedTitleKey;
            uncategorizedSection.IsAlwaysShown = false;
            uncategorizedSection.EmptyMessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyCategory);
            uncategorizedSection.UpdateItems(uncategorizedBucket);
            desiredSections.Add(uncategorizedSection);
        }

        SyncCollection(_categorySections, desiredSections);
        _hasAnyCatalogMods = hasAnyCatalogMods;
        _updateAvailableCount = updateCount;
        UpdateUpdatesAvailableTitleKey();
        OnPropertyChanged(nameof(HasCategorySections));
        OnPropertyChanged(nameof(IsNoSearchResults));
    }

    private void UpdateUpdatesAvailableTitleKey()
    {
        UpdatesAvailableTitleKey = _updateAvailableCount > 0 && !IsPersistenceReconciliationRequired
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_UpdatesAvailable_Title,
                new DirectLocaleKey(_updateAvailableCount.ToString(CultureInfo.CurrentCulture)))
            : null;
    }

    private ModSectionPresentation GetOrCreateCategorySection(string key, IDynamicLocaleKey titleKey)
    {
        if (_categorySectionCache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = new ModSectionPresentation(key, titleKey);
        _categorySectionCache[key] = created;
        return created;
    }

    private static void UpdateOptionSelection(IReadOnlyList<ModFilterOption> items, ModFilterOption? selected)
    {
        foreach (var item in items)
        {
            item.IsSelected =
                ReferenceEquals(item, selected) || selected is not null && string.Equals(item.Key, selected.Key, StringComparison.Ordinal);
        }
    }

    private static void UpdateOptionSelection(IReadOnlyList<ModSortOption> items, ModSortOption? selected)
    {
        foreach (var item in items)
        {
            item.IsSelected =
                ReferenceEquals(item, selected) || selected is not null && string.Equals(item.Key, selected.Key, StringComparison.Ordinal);
        }
    }

    private static IComparer<ModItemPresentation> BuildDiscoverComparer(ModSortOption? sortOption) =>
        Comparer<ModItemPresentation>.Create((left, right) =>
        {
            if (sortOption?.Key is { Length: > 0 } sortKey)
            {
                var leftValue = left.TryGetSortValue(sortKey);
                var rightValue = right.TryGetSortValue(sortKey);
                var hasValueComparison = rightValue.HasValue.CompareTo(leftValue.HasValue);
                if (hasValueComparison != 0) return hasValueComparison;

                if (leftValue.HasValue && rightValue.HasValue)
                {
                    var isAscending = string.Equals(sortOption.Order, "asc", StringComparison.OrdinalIgnoreCase);
                    var metricComparison = isAscending
                        ? leftValue.Value.CompareTo(rightValue.Value)
                        : rightValue.Value.CompareTo(leftValue.Value);
                    if (metricComparison != 0) return metricComparison;
                }
            }

            var sourceComparison = left.CatalogSourceOrder.CompareTo(right.CatalogSourceOrder);
            return sourceComparison != 0 ? sourceComparison : left.CatalogModOrder.CompareTo(right.CatalogModOrder);
        });

    private void ShowWarningToast(string title, string? content = null)
    {
        if (TryGetToastHost() is not { } toastHost) return;

        toastHost
            .CreateToast(title, content)
            .OnBottomRight()
            .DismissOnClick()
            .ShowWarning();
    }

    private void ShowInfoToast(string title, string? content = null)
    {
        if (TryGetToastHost() is not { } toastHost) return;

        toastHost
            .CreateToast(title, content)
            .OnBottomRight()
            .DismissOnClick()
            .ShowInfo();
    }

    /// <summary>
    /// Formats a list of mod identifiers using their localized display names where known.
    /// </summary>
    public string FormatModList(IReadOnlyList<string> modIds) =>
        string.Join(", ", modIds.Select(id => FindItem(id) is { } item ? $"{item.DisplayName} ({id})" : id));

    private static bool MatchesSearch(ModItemPresentation item, string? query) =>
        string.IsNullOrWhiteSpace(query) ||
        item.SearchValues.AsValueEnumerable().Any(value => value.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static void SyncCollection<T>(BindableList<T> target, IReadOnlyList<T> desired) where T : notnull
    {
        if (target.SequenceEqual(desired)) return;

        var desiredSet = new HashSet<T>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count && EqualityComparer<T>.Default.Equals(target[i], item)) continue;

            var existingIndex = target.IndexOf(item);
            if (existingIndex >= 0)
            {
                target.Move(existingIndex, i);
            }
            else
            {
                target.Insert(i, item);
            }
        }
    }

    private static bool IsVersionHostCompatible(
        ModIndexVersion version,
        string runtimeIdentifier,
        SemanticVersion hostVersion,
        SemanticVersion modApiVersion,
        string hostFramework
    )
    {
        var selected = ModPlatformSelector.Select(version.Entry, runtimeIdentifier);
        if (selected is null) return false;

        if (!SemanticVersionRange.TryParse(selected.ModApiVersion, out var apiRange) || !apiRange.Contains(modApiVersion))
        {
            return false;
        }

        if (selected.HostVersion is not null &&
            (!SemanticVersionRange.TryParse(selected.HostVersion, out var hostRange) || !hostRange.Contains(hostVersion)))
        {
            return false;
        }

        return ModCompatibility.IsFrameworkCompatible(hostFramework, selected.Framework);
    }

    private static FormattedDynamicLocaleKey DescribeIncompatibility(ModIndexEntry entry, ModHostEnvironment host)
    {
        var hasPlatform = entry.Versions.AsValueEnumerable().Any(v => ModPlatformSelector.Select(v.Entry, host.RuntimeIdentifier) is not null);
        return hasPlatform
            ? new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_Incompatible_Version,
                new DirectLocaleKey(host.HostVersion),
                new DirectLocaleKey(host.ModApiVersion))
            : new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_Incompatible_Platform,
                new DirectLocaleKey(host.RuntimeIdentifier));
    }

    private static SemanticVersion ParseVersionSafe(string? value) =>
        !string.IsNullOrWhiteSpace(value) && SemanticVersion.TryParse(value, out var parsed) ? parsed : new SemanticVersion(0);

    /// <summary>
    /// Represents a filter item in the Discover source or category menu.
    /// </summary>
    public sealed partial class ModFilterOption(
        string key,
        IDynamicLocaleKey titleKey,
        Action<ModFilterOption> onSelect
    ) : ObservableObject, IEquatable<ModFilterOption>
    {
        /// <summary>
        /// Gets the underlying filter key.
        /// </summary>
        public string Key { get; } = key;

        /// <summary>
        /// Gets the localized option label.
        /// </summary>
        public IDynamicLocaleKey TitleKey { get; } = titleKey;

        /// <summary>
        /// Gets whether this option is currently active.
        /// </summary>
        [ObservableProperty]
        public partial bool IsSelected { get; internal set; }

        [RelayCommand]
        private void Select() => onSelect(this);

        /// <inheritdoc />
        public bool Equals(ModFilterOption? other) =>
            other is not null &&
            string.Equals(Key, other.Key, StringComparison.Ordinal) &&
            Equals(TitleKey, other.TitleKey);

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as ModFilterOption);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Key, TitleKey);
    }

    /// <summary>
    /// Represents a sort mode option in the Discover sort menu.
    /// </summary>
    public sealed partial class ModSortOption(
        string? key,
        string order,
        IDynamicLocaleKey titleKey,
        Action<ModSortOption> onSelect
    ) : ObservableObject, IEquatable<ModSortOption>
    {
        /// <summary>
        /// Gets the repository metric key, or <see langword="null"/> for default index order.
        /// </summary>
        public string? Key { get; } = key;

        /// <summary>
        /// Gets the sort direction (<c>asc</c> or <c>desc</c>).
        /// </summary>
        public string Order { get; } = order;

        /// <summary>
        /// Gets the localized option label.
        /// </summary>
        public IDynamicLocaleKey TitleKey { get; } = titleKey;

        /// <summary>
        /// Gets whether this option is currently active.
        /// </summary>
        [ObservableProperty]
        public partial bool IsSelected { get; internal set; }

        [RelayCommand]
        private void Select() => onSelect(this);

        /// <inheritdoc />
        public bool Equals(ModSortOption? other) =>
            other is not null &&
            string.Equals(Key, other.Key, StringComparison.Ordinal) &&
            string.Equals(Order, other.Order, StringComparison.Ordinal) &&
            Equals(TitleKey, other.TitleKey);

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as ModSortOption);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Key, Order, TitleKey);
    }

    /// <summary>
    /// Represents a removable chip in the active filter bar for clearing one category, source, or sort option.
    /// </summary>
    public sealed partial class ModActiveFilterChip(
        string key,
        IDynamicLocaleKey titleKey,
        Action onRemove
    ) : ObservableObject, IEquatable<ModActiveFilterChip>
    {
        /// <summary>
        /// Gets the unique filter chip identifier.
        /// </summary>
        public string Key { get; } = key;

        /// <summary>
        /// Gets the localized display label for this filter chip.
        /// </summary>
        public IDynamicLocaleKey TitleKey { get; } = titleKey;

        [RelayCommand]
        private void Remove() => onRemove();

        /// <inheritdoc />
        public bool Equals(ModActiveFilterChip? other) =>
            other is not null &&
            string.Equals(Key, other.Key, StringComparison.Ordinal) &&
            Equals(TitleKey, other.TitleKey);

        /// <inheritdoc />
        public override bool Equals(object? obj) => Equals(obj as ModActiveFilterChip);

        /// <inheritdoc />
        public override int GetHashCode() => HashCode.Combine(Key, TitleKey);
    }

    /// <summary>
    /// Represents a stable, collapsible marketplace section (such as Installed or a catalog category)
    /// owning a bounded child list of <see cref="ModItemPresentation"/> items.
    /// </summary>
    public sealed partial class ModSectionPresentation(
        string key,
        IDynamicLocaleKey titleKey
    ) : ObservableObject
    {
        /// <summary>
        /// Gets the stable section identifier (<c>__installed__</c>, category ID, or <c>__uncategorized__</c>).
        /// </summary>
        public string Key { get; } = key;

        /// <summary>
        /// Gets the localized header label key for this section.
        /// </summary>
        [ObservableProperty]
        public partial IDynamicLocaleKey TitleKey { get; internal set; } = titleKey;

        /// <summary>
        /// Gets whether this section remains visible even when it contains zero matching mods.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsVisible))]
        public partial bool IsAlwaysShown { get; internal set; }

        /// <summary>
        /// Gets or sets whether the section card grid is expanded.
        /// </summary>
        [ObservableProperty]
        public partial bool IsExpanded { get; set; } = true;

        /// <summary>
        /// Gets the localized message displayed when the section is empty and <see cref="IsAlwaysShown"/> keeps it visible.
        /// </summary>
        [ObservableProperty]
        public partial IDynamicLocaleKey? EmptyMessageKey { get; internal set; }

        /// <summary>
        /// Gets the mod cards currently visible inside this section.
        /// </summary>
        public IReadOnlyBindableList<ModItemPresentation> Items => _items;

        /// <summary>
        /// Gets whether this section should be rendered on the page.
        /// </summary>
        public bool IsVisible => IsAlwaysShown || _items.Count > 0;

        private readonly BindableList<ModItemPresentation> _items = [];

        [RelayCommand]
        private void ToggleExpanded() => IsExpanded = !IsExpanded;

        internal void UpdateItems(IReadOnlyList<ModItemPresentation> desired)
        {
            var wasEmpty = _items.Count == 0;
            SyncCollection(_items, desired);
            if ((_items.Count == 0) != wasEmpty)
            {
                OnPropertyChanged(nameof(IsVisible));
            }
        }
    }

    /// <summary>
    /// Classifies the primary intent of a mod installation confirmation dialog.
    /// </summary>
    public enum ModInstallPlanKind
    {
        /// <summary>
        /// Installing a mod that is not yet installed (or reinstalling an identical version).
        /// </summary>
        Install,

        /// <summary>
        /// Updating an already-installed mod to a newer version from its current source.
        /// </summary>
        Update,

        /// <summary>
        /// Downgrading an already-installed mod to an older version from its current source.
        /// </summary>
        Downgrade,

        /// <summary>
        /// Migrating an already-installed mod to a different repository source.
        /// </summary>
        SwitchSource
    }

    /// <summary>
    /// Describes the verification icon badge displayed next to a source name inside the install confirmation dialog.
    /// </summary>
    public sealed record ModSourceBadge(TablerIconKind Icon, bool IsTrusted, bool IsWarning);

    /// <summary>
    /// Classifies the action taken on an affected dependency inside the install confirmation dialog.
    /// </summary>
    public enum ModInstallDependencyAction
    {
        /// <summary>
        /// Installing a dependency package that is not currently installed.
        /// </summary>
        Install,

        /// <summary>
        /// Updating an already-installed dependency to a newer version.
        /// </summary>
        Update,

        /// <summary>
        /// Downgrading an already-installed dependency to an older version.
        /// </summary>
        Downgrade,

        /// <summary>
        /// Migrating an already-installed dependency to a different source.
        /// </summary>
        SwitchSource,

        /// <summary>
        /// Enabling an already-installed but currently disabled dependency.
        /// </summary>
        Enable
    }

    /// <summary>
    /// Represents one package entry to display inside the install/update confirmation dialog.
    /// </summary>
    public sealed record ModInstallPackageEntry(
        string Id,
        string DisplayName,
        string Version,
        IDynamicLocaleKey SourceNameKey,
        string? IconSource = null,
        long? Size = null,
        string? LicenseSpdx = null,
        ModSourceBadge? SourceBadge = null,
        IDynamicLocaleKey? PublisherBadgeKey = null,
        TablerIconKind TrustIcon = TablerIconKind.Shield,
        IDynamicLocaleKey? TrustToolTipKey = null,
        bool IsTrusted = false,
        bool IsTrustWarning = false,
        string? PreviousVersion = null,
        IDynamicLocaleKey? PreviousSourceNameKey = null
    )
    {
        /// <summary>
        /// Gets the formatted target version label (with build metadata stripped unless only metadata changed).
        /// </summary>
        public string VersionLabel => $"v{(IsMetadataOnlyChange ? Version : StripBuildMetadata(Version))}";

        /// <summary>
        /// Gets the formatted previous version label when upgrading or switching versions.
        /// </summary>
        public string? PreviousVersionLabel
        {
            get
            {
                if (string.IsNullOrWhiteSpace(PreviousVersion)) return null;

                return $"v{(IsMetadataOnlyChange ? PreviousVersion : StripBuildMetadata(PreviousVersion))}";
            }
        }

        /// <summary>
        /// Gets the full version string including build metadata for tooltip inspection, or <see langword="null"/>.
        /// </summary>
        public string? FullVersionToolTip => Version.Contains('+') ? $"v{Version}" : null;

        /// <summary>
        /// Gets the human-readable package artifact size when available.
        /// </summary>
        public string? SizeLabel => Size is > 0 and var bytes ? Humanizer.HumanizeBytes(bytes) : null;

        /// <summary>
        /// Gets whether a positive package artifact size is available.
        /// </summary>
        public bool HasSize => Size is > 0;

        /// <summary>
        /// Gets whether this operation changes the installed version of the package.
        /// </summary>
        public bool HasVersionChange =>
            !string.IsNullOrWhiteSpace(PreviousVersion) &&
            !string.Equals(PreviousVersion, Version, StringComparison.Ordinal);

        /// <summary>
        /// Gets whether this operation migrates the package from a different source.
        /// </summary>
        public bool HasSourceChange => PreviousSourceNameKey is not null;

        /// <summary>
        /// Gets the primary intent kind derived from version and source transitions.
        /// </summary>
        public ModInstallPlanKind Kind
        {
            get
            {
                if (HasSourceChange) return ModInstallPlanKind.SwitchSource;
                if (string.IsNullOrWhiteSpace(PreviousVersion)) return ModInstallPlanKind.Install;

                var comparison = ParseVersionSafe(Version).CompareTo(ParseVersionSafe(PreviousVersion));
                return comparison switch
                {
                    > 0 => ModInstallPlanKind.Update,
                    < 0 => ModInstallPlanKind.Downgrade,
                    _ => ModInstallPlanKind.Install
                };
            }
        }

        private bool IsMetadataOnlyChange
        {
            get
            {
                if (!HasVersionChange || string.IsNullOrWhiteSpace(PreviousVersion)) return false;

                return string.Equals(
                    StripBuildMetadata(PreviousVersion),
                    StripBuildMetadata(Version),
                    StringComparison.Ordinal);
            }
        }

        internal static string StripBuildMetadata(string version)
        {
            var plusIndex = version.IndexOf('+');
            return plusIndex >= 0 ? version[..plusIndex] : version;
        }
    }

    /// <summary>
    /// Represents one affected dependency row inside the install/update confirmation dialog.
    /// </summary>
    public sealed record ModInstallDependencyEntry(
        string Id,
        string DisplayName,
        string? IconSource,
        IDynamicLocaleKey SourceNameKey,
        string VersionLabel,
        string? PreviousVersionLabel,
        ModInstallDependencyAction Action,
        bool IsTrustWarning,
        ModInstallLicenseEntry? License
    )
    {
        /// <summary>
        /// Gets the localized action label displayed ahead of the dependency version.
        /// </summary>
        public IDynamicLocaleKey ActionLabelKey
        {
            get
            {
                return Action switch
                {
                    ModInstallDependencyAction.Update =>
                        new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Update),
                    ModInstallDependencyAction.Downgrade =>
                        new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Downgrade),
                    ModInstallDependencyAction.SwitchSource =>
                        new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_SwitchSource),
                    ModInstallDependencyAction.Enable =>
                        new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Enable),
                    _ => new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_DependencyAction_Install)
                };
            }
        }

        /// <summary>
        /// Gets whether this dependency undergoes a version change.
        /// </summary>
        public bool HasVersionChange => PreviousVersionLabel is not null;

        /// <summary>
        /// Gets whether this dependency carries a license requiring explicit acceptance.
        /// </summary>
        public bool HasLicense => License is not null && !string.IsNullOrWhiteSpace(License.Spdx);

        /// <summary>
        /// Gets whether a previewable license document is attached to this dependency.
        /// </summary>
        public bool HasLicenseDocument => License?.HasDocument == true;

        /// <summary>
        /// Gets whether the dependency license should render as plain text without a preview link.
        /// </summary>
        public bool HasPlainLicense => HasLicense && !HasLicenseDocument;
    }

    /// <summary>
    /// Represents one pending license acceptance row inside the install/update confirmation dialog.
    /// </summary>
    public sealed record ModInstallLicenseEntry(
        string ModId,
        string Spdx,
        string SummaryText,
        string SourceId,
        string? DocumentReference
    )
    {
        /// <summary>
        /// Gets whether a remote or bundled license document reference can be previewed.
        /// </summary>
        public bool HasDocument => !string.IsNullOrWhiteSpace(DocumentReference);
    }

    /// <summary>
    /// Describes an unsubscribed remote repository source that will be added alongside a mod installation.
    /// </summary>
    public sealed record ModInstallNewSourceNotice(string Url, bool IsSigned)
    {
        /// <summary>
        /// Gets whether the new repository source does not carry a cryptographic signature.
        /// </summary>
        public bool IsUnsigned => !IsSigned;
    }

    /// <summary>
    /// Summarizes the hero package, affected dependencies, and licenses pending user approval before installation or update.
    /// </summary>
    public sealed record ModInstallPlanPreview(
        ModInstallPackageEntry? HeroPackage,
        IReadOnlyList<ModInstallDependencyEntry> Dependencies,
        IReadOnlyList<ModInstallLicenseEntry> PendingLicenses,
        bool HasUnsignedPackages = false,
        ModInstallNewSourceNotice? NewSourceNotice = null,
        Func<string, CancellationToken, Task<string?>>? DocumentReader = null
    )
    {
        /// <summary>
        /// Gets whether any package needs to be downloaded or installed (the hero package or non-enable dependencies).
        /// </summary>
        public bool HasPackages => HeroPackage is not null || Dependencies.Any(static d => d.Action != ModInstallDependencyAction.Enable);

        /// <summary>
        /// Gets whether a primary target package is shown in the hero section.
        /// </summary>
        public bool HasHeroPackage => HeroPackage is not null;

        /// <summary>
        /// Gets whether any dependency packages are installed, updated, switched, or enabled by this plan.
        /// </summary>
        public bool HasDependencies => Dependencies.Count > 0;

        /// <summary>
        /// Gets the total count of affected dependencies shown in the dependencies card header.
        /// </summary>
        public int DependencyCount => Dependencies.Count;

        /// <summary>
        /// Gets whether any license terms require explicit user acceptance.
        /// </summary>
        public bool HasLicenses => PendingLicenses.Count > 0;

        /// <summary>
        /// Gets whether confirming this plan also subscribes to a new remote repository source.
        /// </summary>
        public bool HasNewSourceNotice => NewSourceNotice is not null;

        /// <summary>
        /// Gets the pending license acceptance entry matching <see cref="HeroPackage"/>, if any.
        /// </summary>
        public ModInstallLicenseEntry? HeroLicense =>
            HeroPackage is { } hero ? PendingLicenses.FirstOrDefault(l => l.ModId == hero.Id) : null;

        /// <summary>
        /// Gets the SPDX label displayed for the hero package license row.
        /// </summary>
        public string? HeroLicenseLabel =>
            !string.IsNullOrWhiteSpace(HeroPackage?.LicenseSpdx) ? HeroPackage.LicenseSpdx : HeroLicense?.Spdx;

        /// <summary>
        /// Gets whether the hero package has a license label to display.
        /// </summary>
        public bool HasHeroLicense => !string.IsNullOrWhiteSpace(HeroLicenseLabel);

        /// <summary>
        /// Gets whether the hero package license has an attached previewable document requiring user consent.
        /// </summary>
        public bool HasHeroLicenseDocument => HeroLicense?.HasDocument == true;

        /// <summary>
        /// Gets whether the hero package license should be rendered as plain text without a preview link.
        /// </summary>
        public bool HasHeroPlainLicense => HasHeroLicense && !HasHeroLicenseDocument;

        /// <summary>
        /// Gets the primary intent kind of this confirmation dialog derived from <see cref="HeroPackage"/>.
        /// </summary>
        public ModInstallPlanKind Kind => HeroPackage?.Kind ?? ModInstallPlanKind.Install;
    }

    /// <summary>
    /// Summarizes affected dependents and orphan auto-dependencies before confirming mod uninstallation.
    /// </summary>
    public sealed record ModUninstallPreview(
        string ModId,
        string DisplayName,
        string Message,
        string? DependentsWarning,
        string? OrphansLabel
    )
    {
        /// <summary>
        /// Gets whether dependent mods will also be uninstalled alongside the target mod.
        /// </summary>
        public bool HasDependentsWarning => !string.IsNullOrWhiteSpace(DependentsWarning);

        /// <summary>
        /// Gets whether unused auto-installed dependencies can be cleaned up together.
        /// </summary>
        public bool HasOrphans => !string.IsNullOrWhiteSpace(OrphansLabel);
    }

    /// <summary>
    /// Represents one pending restart mod entry with its icon and action label.
    /// </summary>
    public sealed record ModRestartPendingEntry(
        TablerIconKind Icon,
        string DisplayName,
        IDynamicLocaleKey ActionBadgeKey
    );

    /// <summary>
    /// Summarizes pending restart operations and collected technical diagnostics for display in the restart dialog.
    /// </summary>
    public sealed record ModRestartDetailsSnapshot(
        IReadOnlyList<ModRestartPendingEntry> PendingEntries,
        string? DiagnosticText,
        IDynamicLocaleKey ExplanationKey
    )
    {
        /// <summary>
        /// Gets whether at least one mod operation is queued for host restart.
        /// </summary>
        public bool HasPendingEntries => PendingEntries.Count > 0;

        /// <summary>
        /// Gets whether any host or mod diagnostics were captured.
        /// </summary>
        public bool HasDiagnostics => !string.IsNullOrWhiteSpace(DiagnosticText);
    }

    /// <summary>
    /// Represents one missing dependency or conflict item shown in the dependency error dialog.
    /// </summary>
    public sealed record ModDependencyIssueEntry(
        TablerIconKind Icon,
        string Title,
        string? Detail
    )
    {
        /// <summary>
        /// Gets whether secondary detail text is present.
        /// </summary>
        public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
    }

    /// <summary>
    /// Summarizes dependency solver failures for structured dialog display.
    /// </summary>
    public sealed record ModDependencyFailurePreview(
        IDynamicLocaleKey HeaderKey,
        IReadOnlyList<ModDependencyIssueEntry> Entries
    );

    /// <summary>
    /// Represents one supplementary footer note displayed in a mod hover card or action flyout.
    /// </summary>
    public sealed record ModToolTipNote(TablerIconKind Icon, IDynamicLocaleKey TextKey, bool IsWarning = false);

    /// <summary>
    /// Classifies the visual severity and state of a card's top-right corner status badge.
    /// </summary>
    public enum ModCornerBadgeKind
    {
        None,
        Active,
        Disabled,
        Transitioning,
        PendingRestart,
        Update,
        Warning,
        Error
    }

    /// <summary>
    /// Immutable presentation snapshot for the card's top-right corner status badge.
    /// </summary>
    public sealed record ModCornerBadge(
        ModCornerBadgeKind Kind,
        TablerIconKind Icon,
        IDynamicLocaleKey? ToolTipKey
    )
    {
        public bool IsActive => Kind == ModCornerBadgeKind.Active;

        public bool IsPendingRestart => Kind == ModCornerBadgeKind.PendingRestart;

        public bool IsUpdate => Kind == ModCornerBadgeKind.Update;

        public bool IsWarning => Kind == ModCornerBadgeKind.Warning;

        public bool IsError => Kind == ModCornerBadgeKind.Error;
    }

    /// <summary>
    /// Classifies the runtime status badge displayed in the mod detail header and action menu.
    /// </summary>
    public enum ModStatusBadgeKind
    {
        None,
        Active,
        Inactive,
        Transitioning,
        PendingRestart,
        Warning,
        Error
    }

    /// <summary>
    /// Immutable presentation snapshot for a mod's runtime or compatibility status badge.
    /// </summary>
    public sealed record ModStatusBadge(ModStatusBadgeKind Kind, IDynamicLocaleKey TextKey)
    {
        public bool IsTransitioning => Kind == ModStatusBadgeKind.Transitioning;

        public bool IsPendingRestart => Kind == ModStatusBadgeKind.PendingRestart;

        public bool IsWarning => Kind == ModStatusBadgeKind.Warning;

        public bool IsError => Kind == ModStatusBadgeKind.Error;
    }

    /// <summary>
    /// Immutable presentation snapshot describing source trust and signature verification for a mod.
    /// </summary>
    public sealed record ModVerificationInfo(
        TablerIconKind Icon,
        IDynamicLocaleKey BadgeKey,
        IDynamicLocaleKey TextKey,
        bool IsTrusted = false,
        bool IsWarning = false,
        bool IsFirstPartyVerified = false
    );

    /// <summary>
    /// Represents a stable, UI-thread presentation model for one logical mod across Installed and Discover views.
    /// </summary>
    public sealed partial class ModItemPresentation : ObservableObject
    {
        private static readonly ModVerificationInfo DefaultVerification = new(
            TablerIconKind.RosetteDiscountCheck,
            DirectLocaleKey.Empty,
            DirectLocaleKey.Empty);

        /// <summary>
        /// Gets the canonical mod identifier.
        /// </summary>
        public string Id { get; }

        /// <summary>
        /// Gets the localized display name.
        /// </summary>
        [ObservableProperty]
        public partial string DisplayName { get; private set; }

        /// <summary>
        /// Gets the localized short description.
        /// </summary>
        [ObservableProperty]
        public partial string? Description { get; private set; }

        /// <summary>
        /// Gets the active installed version or latest catalog version string.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(VersionBadgeText))]
        public partial string Version { get; private set; } = "0.0.0";

        /// <summary>
        /// Gets the available newer catalog version when an update exists.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(
            nameof(HasUpdate),
            nameof(CanUpdate),
            nameof(UpdateButtonContentKey),
            nameof(VersionBadgeText))]
        public partial string? AvailableUpdateVersion { get; private set; }

        /// <summary>
        /// Gets the formatted version label shown in the hover card header.
        /// </summary>
        public string VersionBadgeText => HasUpdate && AvailableUpdateVersion is { Length: > 0 } next ? $"v{Version} → v{next}" : $"v{Version}";

        /// <summary>
        /// Gets whether a newer compatible repository update is available.
        /// </summary>
        public bool HasUpdate => !string.IsNullOrWhiteSpace(AvailableUpdateVersion);

        /// <summary>
        /// Gets the localized text for the update action button.
        /// </summary>
        public IDynamicLocaleKey? UpdateButtonContentKey => AvailableUpdateVersion is { Length: > 0 } nextVersion
            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_UpdateButton_Content, new DirectLocaleKey(nextVersion))
            : null;

        /// <summary>
        /// Gets the optional author string.
        /// </summary>
        [ObservableProperty]
        public partial string? Author { get; private set; }

        /// <summary>
        /// Gets the owning source identifier.
        /// </summary>
        [ObservableProperty]
        public partial string SourceId { get; private set; } = string.Empty;

        /// <summary>
        /// Gets the localized display label for <see cref="SourceId"/>.
        /// </summary>
        [ObservableProperty]
        public partial IDynamicLocaleKey SourceDisplayNameKey { get; private set; } = new DirectLocaleKey(string.Empty);

        /// <summary>
        /// Gets the resolved icon URI or data URL for <c>AsyncImageLoader</c>.
        /// </summary>
        [ObservableProperty]
        public partial string? IconSource { get; private set; }

        /// <summary>
        /// Gets whether the mod is currently installed.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(
            nameof(CanInstall),
            nameof(CanUpdate),
            nameof(CanRollback),
            nameof(CanToggleEnabled),
            nameof(CanShowEnableSwitch),
            nameof(CanUninstall),
            nameof(CanReloadLocalDirectory),
            nameof(CanRestartToApply),
            nameof(IsIncompatible))]
        public partial bool IsInstalled { get; private set; }

        /// <summary>
        /// Gets the pending cold-start action awaiting application restart for this mod, if any.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(
            nameof(IsPendingUninstall),
            nameof(IsPendingUpdate),
            nameof(HasCancellablePendingOperation),
            nameof(CanShowEnableSwitch),
            nameof(CanUninstall),
            nameof(CanReloadLocalDirectory),
            nameof(CanRestartToApply),
            nameof(CanUpdate),
            nameof(CanRollback),
            nameof(CanToggleEnabled))]
        public partial ModPendingRestartKind PendingRestartKind { get; private set; }

        /// <summary>
        /// Gets the localized cancel button label when a pending uninstall or update can be undone before restart.
        /// </summary>
        [ObservableProperty]
        public partial IDynamicLocaleKey? CancelPendingOperationLabelKey { get; private set; }

        /// <summary>
        /// Gets whether a list-initiated installation for this mod is currently in progress.
        /// </summary>
        [ObservableProperty]
        public partial bool IsInstalling { get; internal set; }

        /// <summary>
        /// Gets the user-desired enablement state for the installed mod.
        /// </summary>
        [ObservableProperty]
        public partial bool IsEnabled { get; private set; }

        /// <summary>
        /// Gets the runtime activation state.
        /// </summary>
        [ObservableProperty]
        public partial ModState State { get; private set; }

        /// <summary>
        /// Gets the current runtime or compatibility status badge snapshot, or <see langword="null"/> when none applies.
        /// </summary>
        [ObservableProperty]
        public partial ModStatusBadge? StatusBadge { get; private set; }

        /// <summary>
        /// Gets the source trust and signature verification snapshot.
        /// </summary>
        [ObservableProperty]
        public partial ModVerificationInfo Verification { get; private set; } = DefaultVerification;

        /// <summary>
        /// Gets the top-right corner status badge snapshot for installed mods, or <see langword="null"/> when uninstalled.
        /// </summary>
        [ObservableProperty]
        public partial ModCornerBadge? CornerBadge { get; private set; }

        /// <summary>
        /// Gets whether this mod is installed and currently in an inactive runtime state.
        /// </summary>
        [ObservableProperty]
        public partial bool IsInstalledAndDisabled { get; private set; }

        /// <summary>
        /// Gets icon-paired verification and secondary metadata items displayed in the action flyout.
        /// </summary>
        public IReadOnlyBindableList<ModHeaderMetaItem> ToolTipChips => _toolTipChips;

        /// <summary>
        /// Gets supplementary footer notes displayed in the hover card.
        /// </summary>
        public IReadOnlyBindableList<ModToolTipNote> ToolTipNotes => _toolTipNotes;

        /// <summary>
        /// Gets whether the Overview Resources section has at least one link or action to display.
        /// </summary>
        public bool HasResources =>
            !string.IsNullOrWhiteSpace(Homepage) ||
            !string.IsNullOrWhiteSpace(RepositoryUrl) ||
            HasLicense ||
            HasProvenance ||
            HasRevocationAdvisoryUrl ||
            HasAbuseReportUrl ||
            IsLocalDirectory;

        /// <summary>
        /// Gets whether this installed mod version is disabled by an active security revocation.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(
            nameof(CanShowEnableSwitch),
            nameof(CanToggleEnabled),
            nameof(CanInstall),
            nameof(CanUpdate),
            nameof(CanRollback))]
        public partial bool IsRevoked { get; private set; }

        /// <summary>
        /// Gets the optional HTTPS security advisory URL for a revoked mod.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasRevocationAdvisoryUrl), nameof(HasResources))]
        public partial string? RevocationAdvisoryUrl { get; private set; }

        /// <summary>
        /// Gets whether <see cref="RevocationAdvisoryUrl"/> is available.
        /// </summary>
        public bool HasRevocationAdvisoryUrl => !string.IsNullOrWhiteSpace(RevocationAdvisoryUrl);

        /// <summary>
        /// Gets the optional SLSA provenance metadata for the catalog version.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(
            nameof(HasProvenance),
            nameof(ProvenanceCommitUrl),
            nameof(ProvenanceLinkLabelKey),
            nameof(HasResources))]
        public partial ModArtifactProvenance? Provenance { get; private set; }

        /// <summary>
        /// Gets whether verified SLSA build provenance is available.
        /// </summary>
        public bool HasProvenance => Provenance is not null;

        /// <summary>
        /// Gets the HTTPS commit URL associated with <see cref="Provenance"/>, if available.
        /// </summary>
        public string? ProvenanceCommitUrl => Provenance is { Repository: { Length: > 0 } repo, Commit: { Length: > 0 } commit }
            ? $"https://github.com/{repo}/commit/{commit}"
            : null;

        /// <summary>
        /// Gets the localized label key for the verified-build resource link.
        /// </summary>
        public IDynamicLocaleKey? ProvenanceLinkLabelKey => Provenance is { Commit: { Length: >= 7 } commit }
            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Metadata_VerifiedBuild, new DirectLocaleKey(commit[..7]))
            : null;

        /// <summary>
        /// Gets the optional HTTPS abuse-report URL prefilled for this mod.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasAbuseReportUrl), nameof(HasResources))]
        public partial string? AbuseReportUrl { get; private set; }

        /// <summary>
        /// Gets whether <see cref="AbuseReportUrl"/> is available.
        /// </summary>
        public bool HasAbuseReportUrl => !string.IsNullOrWhiteSpace(AbuseReportUrl);

        /// <summary>
        /// Gets whether the mod is uninstalled and incompatible with the current host environment.
        /// </summary>
        public bool IsIncompatible => !IsInstalled && !IsCompatible;

        /// <summary>
        /// Gets whether this installed mod currently exposes a settings view via <see cref="IModSettingsRegistry"/>.
        /// </summary>
        [ObservableProperty]
        public partial bool HasSettings { get; private set; }

        /// <summary>
        /// Gets whether the mod was imported as an unpacked local directory.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasResources), nameof(CanReloadLocalDirectory))]
        public partial bool IsLocalDirectory { get; private set; }

        /// <summary>
        /// Gets the local directory path when <see cref="IsLocalDirectory"/> is true.
        /// </summary>
        [ObservableProperty]
        public partial string? LocalDirectoryPath { get; private set; }

        /// <summary>
        /// Gets the retained prior version for rollback when an <c>N=1</c> rollback slot is available.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanRollback), nameof(RollbackButtonContentKey))]
        public partial string? PreviousVersion { get; private set; }

        /// <summary>
        /// Gets the formatted label key for the rollback button.
        /// </summary>
        public IDynamicLocaleKey? RollbackButtonContentKey => PreviousVersion is { Length: > 0 }
            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_RollbackButton_Content, new DirectLocaleKey(PreviousVersion))
            : null;

        /// <summary>
        /// Gets whether a compatible version exists in the repository catalog.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanInstall), nameof(IsIncompatible))]
        public partial bool IsCompatible { get; private set; } = true;

        /// <summary>
        /// Gets a localized incompatibility message when <see cref="IsCompatible"/> is false.
        /// </summary>
        [ObservableProperty]
        public partial IDynamicLocaleKey? IncompatibilityReason { get; private set; }

        /// <summary>
        /// Gets whether the mod is scheduled to be uninstalled on the next application restart.
        /// </summary>
        public bool IsPendingUninstall => PendingRestartKind == ModPendingRestartKind.Uninstall;

        /// <summary>
        /// Gets whether the mod has a staged update or rollback waiting for the next application restart.
        /// </summary>
        public bool IsPendingUpdate => PendingRestartKind == ModPendingRestartKind.Update;

        /// <summary>
        /// Gets whether the mod has a cancellable pending uninstall or update operation.
        /// </summary>
        public bool HasCancellablePendingOperation => IsPendingUninstall || IsPendingUpdate;

        /// <summary>
        /// Gets whether the enable/disable switch should be shown for this mod.
        /// </summary>
        public bool CanShowEnableSwitch => IsInstalled && !IsPendingUninstall && !IsRevoked;

        /// <summary>
        /// Gets whether the uninstall button should be shown for this mod.
        /// </summary>
        public bool CanUninstall => IsInstalled && !IsPendingUninstall;

        /// <summary>
        /// Gets whether reloading an unpacked local folder is available.
        /// </summary>
        public bool CanReloadLocalDirectory => IsLocalDirectory && !IsPendingUninstall;

        /// <summary>
        /// Gets whether a direct restart button should be shown for pending changes on this mod.
        /// </summary>
        public bool CanRestartToApply => IsInstalled && PendingRestartKind != ModPendingRestartKind.None;

        /// <summary>
        /// Gets whether the Install button is available.
        /// </summary>
        public bool CanInstall => !IsInstalled && HasCatalogEntry && IsCompatible && !_isHostMutationBlocked && !IsRevoked;

        /// <summary>
        /// Gets whether the Update button is available.
        /// </summary>
        public bool CanUpdate => IsInstalled && HasUpdate && !_isHostMutationBlocked && !HasCancellablePendingOperation && !IsRevoked;

        /// <summary>
        /// Gets whether the Rollback button is available.
        /// </summary>
        public bool CanRollback => IsInstalled && PreviousVersion is { Length: > 0 } && !_isHostMutationBlocked && !HasCancellablePendingOperation;

        /// <summary>
        /// Gets whether the enablement switch may change this mod's state.
        /// </summary>
        public bool CanToggleEnabled => IsInstalled && !_isHostMutationBlocked && !IsPendingUninstall && !IsRevoked;

        /// <summary>
        /// Gets whether this mod has a catalog entry.
        /// </summary>
        public bool HasCatalogEntry => CatalogEntry is not null;

        /// <summary>
        /// Gets the optional homepage URL.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasResources))]
        public partial string? Homepage { get; private set; }

        /// <summary>
        /// Gets the optional source repository URL.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasResources))]
        public partial string? RepositoryUrl { get; private set; }

        /// <summary>
        /// Gets the optional SPDX license identifier.
        /// </summary>
        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasLicense), nameof(LicenseLabelKey), nameof(HasResources))]
        public partial string? LicenseSpdx { get; private set; }

        /// <summary>
        /// Gets whether license metadata or documentation is available.
        /// </summary>
        public bool HasLicense => !string.IsNullOrWhiteSpace(LicenseSpdx) ||
            InstalledSummary?.License?.File is { Length: > 0 } ||
            CatalogVersion?.LicenseUrl is { Length: > 0 };

        /// <summary>
        /// Gets the localized label shown on the license viewer button.
        /// </summary>
        public IDynamicLocaleKey LicenseLabelKey => !string.IsNullOrWhiteSpace(LicenseSpdx)
            ? new DirectLocaleKey(LicenseSpdx)
            : new DynamicLocaleKey(LocaleKey.ModPage_Metadata_ViewLicense);

        /// <summary>
        /// Gets host-owned runtime diagnostics and skip notices for display in the detail pane.
        /// </summary>
        public IReadOnlyBindableList<ModNoticeItem> Notices => _notices;

        /// <summary>
        /// Gets the localized category title declared by the repository.
        /// </summary>
        public string? CategoryTitle { get; private set; }

        /// <summary>
        /// Gets the category identifier declared by the repository.
        /// </summary>
        public string? CategoryId => CatalogEntry?.Metadata.Category;

        /// <summary>
        /// Gets the latest installed snapshot if installed.
        /// </summary>
        public ModSummary? InstalledSummary { get; private set; }

        /// <summary>
        /// Gets the merged catalog entry if present in an enabled catalog.
        /// </summary>
        public ModIndexEntry? CatalogEntry { get; private set; }

        /// <summary>
        /// Gets the repository index containing <see cref="CatalogEntry"/>, when available.
        /// </summary>
        public ModIndex? CatalogIndex { get; private set; }

        /// <summary>
        /// Gets the selected compatible catalog version, or fallback display version when incompatible.
        /// </summary>
        public ModIndexVersion? CatalogVersion { get; private set; }

        /// <summary>
        /// Gets the catalog source owning <see cref="CatalogEntry"/>.
        /// </summary>
        public ModSourceInfo? CatalogSource { get; private set; }

        /// <summary>
        /// Gets all enabled subscribed catalog entries available for this mod ID in source priority order.
        /// </summary>
        internal IReadOnlyList<ResolvedCatalogItem> AvailableCatalogs { get; private set; } = [];

        /// <summary>
        /// Gets the explicitly chosen preview source identifier while the mod is uninstalled.
        /// </summary>
        internal string? SelectedPreviewSourceId { get; private set; }

        /// <summary>
        /// Gets whether <paramref name="sourceId"/> offers this mod in <see cref="AvailableCatalogs"/>.
        /// </summary>
        internal bool HasCatalogFromSource(string sourceId) => FindCatalogFromSource(sourceId) is not null;

        /// <summary>
        /// Finds the catalog entry from <paramref name="sourceId"/> in <see cref="AvailableCatalogs"/>, if present.
        /// </summary>
        internal ResolvedCatalogItem? FindCatalogFromSource(string sourceId) =>
            AvailableCatalogs.FirstOrDefault(c => string.Equals(c.Source.Id, sourceId, StringComparison.Ordinal));

        /// <summary>
        /// Gets the best compatible catalog entry from a different source than <see cref="SourceId"/>,
        /// preferring the newest compatible version and breaking ties by source priority order.
        /// </summary>
        internal ResolvedCatalogItem? PrimaryAdoptionCatalog =>
            AvailableCatalogs
                .Where(c => c.CompatibleVersion is not null && !string.Equals(c.Source.Id, SourceId, StringComparison.Ordinal))
                .OrderByDescending(static c => c.CompatibleVersion is { } compat ? ParseVersionSafe(compat.Version) : new SemanticVersion(0))
                .ThenBy(static c => c.SourceOrder)
                .FirstOrDefault();

        /// <summary>
        /// Gets the source priority order in the merged catalog.
        /// </summary>
        internal int CatalogSourceOrder { get; private set; }

        /// <summary>
        /// Gets the entry order within its repository index.
        /// </summary>
        internal int CatalogModOrder { get; private set; }

        /// <summary>
        /// Gets all searchable strings for text filtering.
        /// </summary>
        internal IReadOnlyList<string> SearchValues { get; private set; } = [];

        /// <summary>
        /// Gets the probed unsubscribed remote source backing this item, or <see langword="null"/> for tracked mods.
        /// </summary>
        internal ModRemoteSourceProbeResult? EphemeralProbe { get; }

        /// <summary>
        /// Gets whether this presentation backs an ephemeral unsubscribed remote preview rather than a tracked source.
        /// </summary>
        internal bool IsEphemeral => EphemeralProbe is not null;

        private readonly BindableList<ModNoticeItem> _notices = [];
        private readonly BindableList<ModHeaderMetaItem> _toolTipChips = [];
        private readonly BindableList<ModToolTipNote> _toolTipNotes = [];
        private readonly ModPageViewModel _owner;
        private IReadOnlyDictionary<string, string>? _categoryTitleMap;
        private bool _isHostMutationBlocked;

        /// <summary>
        /// Initializes a presentation object with stable identity <paramref name="id"/>.
        /// </summary>
        internal ModItemPresentation(ModPageViewModel owner, string id, ModRemoteSourceProbeResult? ephemeralProbe = null)
        {
            _owner = owner;
            Id = id;
            EphemeralProbe = ephemeralProbe;
            DisplayName = id;
        }

        [RelayCommand(CanExecute = nameof(CanToggleEnabled))]
        private Task SetEnabledAsync(bool isEnabled, CancellationToken cancellationToken) =>
            _owner.InvokeSetModEnabledAsync(this, isEnabled, cancellationToken);

        /// <summary>
        /// Notifies UI bindings when external busy or persistence locks affect toggle availability.
        /// </summary>
        internal void NotifyCanToggleChanged() => SetEnabledCommand.NotifyCanExecuteChanged();

        /// <summary>
        /// Notifies actionable notice buttons when busy or persistence locks change.
        /// </summary>
        internal void NotifyNoticeCommandsCanExecuteChanged()
        {
            foreach (var notice in _notices)
            {
                if (notice.ActionCommand is IRelayCommand relay)
                {
                    relay.NotifyCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// Switches the active catalog preview to <paramref name="sourceId"/> while uninstalled.
        /// </summary>
        internal bool SelectPreviewCatalog(string sourceId)
        {
            if (IsInstalled || IsEphemeral) return false;

            var matched = FindCatalogFromSource(sourceId);
            if (matched is null) return false;

            SelectedPreviewSourceId = sourceId;
            Update(
                installed: null,
                matched,
                AvailableCatalogs,
                configuredSource: matched.Source,
                availableUpdateVersion: null,
                _isHostMutationBlocked);
            return true;
        }

        /// <summary>
        /// Updates the resolved icon URI asynchronously after loading an embedded or relative asset.
        /// </summary>
        internal void SetResolvedIconSource(string iconSource) => IconSource = iconSource;

        /// <summary>
        /// Updates all state and catalog fields in place without replacing this object reference.
        /// </summary>
        internal void Update(
            ModSummary? installed,
            ResolvedCatalogItem? catalog,
            IReadOnlyList<ResolvedCatalogItem> availableCatalogs,
            ModSourceInfo? configuredSource,
            string? availableUpdateVersion,
            bool isHostMutationBlocked
        )
        {
            InstalledSummary = installed;
            AvailableCatalogs = availableCatalogs;
            if (installed is not null)
            {
                SelectedPreviewSourceId = null;
            }
            CatalogEntry = catalog?.Entry;
            CatalogIndex = catalog?.Index;
            CatalogVersion = catalog?.DisplayVersion;
            CatalogSource = catalog?.Source;
            CatalogSourceOrder = catalog?.SourceOrder ?? int.MaxValue;
            CatalogModOrder = catalog?.ModOrder ?? int.MaxValue;
            _categoryTitleMap = catalog?.CategoryTitle;
            _isHostMutationBlocked = isHostMutationBlocked;

            IsInstalled = installed is not null;
            IsEnabled = installed?.IsEnabled ?? false;
            State = installed?.State ?? ModState.Inactive;
            PendingRestartKind = installed?.PendingRestartKind ?? ModPendingRestartKind.None;
            CancelPendingOperationLabelKey = PendingRestartKind switch
            {
                ModPendingRestartKind.Uninstall => new DynamicLocaleKey(LocaleKey.ModPage_CancelUninstallButton_Content),
                ModPendingRestartKind.Update => new DynamicLocaleKey(LocaleKey.ModPage_CancelUpdateButton_Content),
                _ => null
            };
            HasSettings = installed is not null && _owner.SettingsRegistry.HasSettings(Id);
            Version = installed?.Version ?? catalog?.DisplayVersion?.Version ?? "0.0.0";
            AvailableUpdateVersion = availableUpdateVersion;
            Author = installed?.Author ?? catalog?.Entry.Author;
            SourceId = installed?.SourceId ?? catalog?.Source.Id ?? string.Empty;
            SourceDisplayNameKey = EphemeralProbe is { } probe
                ? probe.Index?.Title is { Count: > 0 } titleMap && ModLocalizedText.ResolveEntry(titleMap) is { } localizedTitle
                    ? new DirectLocaleKey(localizedTitle)
                    : new DirectLocaleKey(probe.NormalizedUrl)
                : string.IsNullOrEmpty(SourceId)
                    ? DirectLocaleKey.Empty
                    : _owner.CreateSourceNameKey(SourceId);
            var resolvedIcon = ModLocalizedText.ResolveIconSource(
                installed,
                catalog?.Entry,
                catalog?.Source,
                catalog?.ActiveIndexUri);
            IconSource = resolvedIcon;
            if (!IsEphemeral &&
                resolvedIcon is null &&
                catalog?.Entry.Icon is { Length: > 0 } relativeIcon &&
                !relativeIcon.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
                !relativeIcon.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !relativeIcon.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                _owner.RequestEmbeddedIconAsync(this, catalog.Source.Id, relativeIcon);
            }

            IsLocalDirectory = installed?.SourceId == ModStateRecord.LocalDirectorySourceId;
            LocalDirectoryPath = installed?.LocalDirectoryPath;
            PreviousVersion = installed is { HasRollback: true } ? installed.PreviousVersion : null;
            IsRevoked = installed?.IsRevoked ?? false;
            RevocationAdvisoryUrl = installed?.ActiveRevocation?.AdvisoryUrl;

            var isCompatible = installed is not null || catalog is null || catalog.CompatibleVersion is not null;
            IsCompatible = isCompatible;
            IncompatibilityReason = isCompatible ? null : catalog?.IncompatibilityReason;

            Homepage = installed?.Homepage ?? catalog?.Entry.Homepage;
            RepositoryUrl = installed?.Repository?.Url ?? catalog?.Entry.Repository?.Url;
            LicenseSpdx = installed?.License?.Spdx ?? catalog?.Entry.License?.Spdx;
            Provenance = catalog?.DisplayVersion?.Provenance;
            AbuseReportUrl = SourceId is BuiltInSourceId or ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId
                ? null
                : ComputeAbuseReportUrl(
                    catalog?.Index,
                    Id,
                    Version,
                    RepositoryUrl ?? Homepage ?? catalog?.DisplayVersion?.Artifact.Url);
            OnPropertyChanged(nameof(HasLicense));
            OnPropertyChanged(nameof(HasResources));

            StatusBadge = ComputeStatusBadge(installed, catalog);
            Verification = ComputeVerification(Id, SourceId, SourceDisplayNameKey, catalog, configuredSource, EphemeralProbe);
            RebuildNotices(installed, catalog, configuredSource);
            CornerBadge = ComputeCornerBadge();
            IsInstalledAndDisabled = IsInstalled && StatusBadge?.Kind == ModStatusBadgeKind.Inactive;
            RefreshLocale();

            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(CanUpdate));
            OnPropertyChanged(nameof(CanRollback));
            OnPropertyChanged(nameof(CanToggleEnabled));
            OnPropertyChanged(nameof(IsIncompatible));
            OnPropertyChanged(nameof(VersionBadgeText));
            SetEnabledCommand.NotifyCanExecuteChanged();
        }

        /// <summary>
        /// Re-resolves locale-sensitive strings when the application language changes.
        /// </summary>
        internal void RefreshLocale()
        {
            DisplayName = ModLocalizedText.Resolve(
                InstalledSummary?.Name ?? CatalogEntry?.Name,
                fallback: Id);
            Description = ModLocalizedText.ResolveEntry(
                InstalledSummary?.Description ?? CatalogEntry?.Description);
            CategoryTitle = _categoryTitleMap is not null
                ? ModLocalizedText.Resolve(_categoryTitleMap, CategoryId ?? string.Empty)
                : null;

            RefreshToolTip();

            var search = new List<string> { Id, DisplayName };
            if (!string.IsNullOrWhiteSpace(Description)) search.Add(Description);
            if (!string.IsNullOrWhiteSpace(Author)) search.Add(Author);
            if (!string.IsNullOrWhiteSpace(SourceId)) search.Add(SourceId);
            if (!string.IsNullOrWhiteSpace(CategoryTitle)) search.Add(CategoryTitle);
            if (CatalogEntry?.Metadata.Keywords is { Length: > 0 } keywords) search.AddRange(keywords);
            SearchValues = search;
        }

        private static string? ComputeAbuseReportUrl(
            ModIndex? catalogIndex,
            string modId,
            string version,
            string? sourceUrl)
        {
            var template = catalogIndex?.AbuseReportUrl;
            if (string.IsNullOrWhiteSpace(template)) return null;

            var resolved = template
                .Replace("{modId}", Uri.EscapeDataString(modId), StringComparison.Ordinal)
                .Replace("{version}", Uri.EscapeDataString(version), StringComparison.Ordinal)
                .Replace("{sourceUrl}", Uri.EscapeDataString(sourceUrl ?? string.Empty), StringComparison.Ordinal);

            return Uri.TryCreate(resolved, UriKind.Absolute, out var uri) &&
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(uri.UserInfo)
                    ? uri.AbsoluteUri
                    : null;
        }

        internal static ModVerificationInfo ComputeVerification(
            string modId,
            string sourceId,
            IDynamicLocaleKey sourceDisplayNameKey,
            ResolvedCatalogItem? catalog,
            ModSourceInfo? configuredSource,
            ModRemoteSourceProbeResult? ephemeralProbe)
        {
            var effectiveSource = configuredSource ?? catalog?.Source;
            var isSigned = ephemeralProbe?.IsSigned ??
                effectiveSource?.IsSignatureRequired == true ||
                !string.IsNullOrWhiteSpace(effectiveSource?.PublicKey) ||
                !string.IsNullOrWhiteSpace(catalog?.Index.PublicKey);

            if (ephemeralProbe is null)
            {
                switch (sourceId)
                {
                    case BuiltInSourceId:
                        var builtInKey = new DynamicLocaleKey(LocaleKey.ModPage_Verification_BuiltIn);
                        return new ModVerificationInfo(
                            TablerIconKind.RosetteDiscountCheck,
                            builtInKey,
                            builtInKey,
                            IsTrusted: true,
                            IsFirstPartyVerified: true);
                    case Modding.ModManager.OfficialSourceId when isSigned && Modding.ModManager.IsReservedSourceId(modId):
                        return new ModVerificationInfo(
                            TablerIconKind.RosetteDiscountCheck,
                            new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_OfficialFirstParty),
                            new DynamicLocaleKey(LocaleKey.ModPage_Verification_OfficialFirstParty),
                            IsTrusted: true,
                            IsFirstPartyVerified: true);
                    case Modding.ModManager.OfficialSourceId when isSigned:
                        return new ModVerificationInfo(
                            TablerIconKind.Users,
                            new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_CommunityOfficialFeed),
                            new DynamicLocaleKey(LocaleKey.ModPage_Verification_CommunityOfficialFeed));
                    case ModStateRecord.LocalZipSourceId:
                        return new ModVerificationInfo(
                            TablerIconKind.Package,
                            new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_LocalArchive),
                            new DynamicLocaleKey(LocaleKey.ModPage_Verification_LocalArchive));
                    case ModStateRecord.LocalDirectorySourceId:
                        return new ModVerificationInfo(
                            TablerIconKind.FolderCode,
                            new DynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_LocalDirectory),
                            new DynamicLocaleKey(LocaleKey.ModPage_Verification_LocalDirectory));
                }
            }

            return isSigned
                ? new ModVerificationInfo(
                    TablerIconKind.ShieldCheck,
                    new FormattedDynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_CustomSigned, sourceDisplayNameKey),
                    new FormattedDynamicLocaleKey(LocaleKey.ModPage_Verification_CustomSigned, sourceDisplayNameKey))
                : new ModVerificationInfo(
                    TablerIconKind.ShieldExclamation,
                    new FormattedDynamicLocaleKey(LocaleKey.ModPage_VerificationBadge_UnsignedSource, sourceDisplayNameKey),
                    new FormattedDynamicLocaleKey(LocaleKey.ModPage_Verification_UnsignedSource, sourceDisplayNameKey),
                    IsWarning: true);
        }

        private void RefreshToolTip()
        {
            if (!IsInstalled)
            {
                _toolTipChips.Clear();
                _toolTipNotes.Clear();
                return;
            }

            var chips = new List<ModHeaderMetaItem>
            {
                new(
                    Verification.Icon,
                    Verification.BadgeKey,
                    Verification.TextKey,
                    Verification.IsTrusted,
                    Verification.IsWarning)
            };

            if (!string.IsNullOrWhiteSpace(Author))
            {
                chips.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.User,
                        new DirectLocaleKey(Author),
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Author)));
            }

            if (!string.IsNullOrWhiteSpace(LicenseSpdx))
            {
                chips.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.Scale,
                        new DirectLocaleKey(LicenseSpdx),
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_License)));
            }

            if (!string.IsNullOrWhiteSpace(CategoryTitle))
            {
                chips.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.Tag,
                        new DirectLocaleKey(CategoryTitle),
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Category)));
            }

            AppendSortMetricChips(chips, CatalogIndex, CatalogEntry);

            _toolTipChips.Reset(chips);

            var notes = new List<ModToolTipNote>();
            if (InstalledSummary?.Intent == ModInstallIntent.AutoDependency)
            {
                notes.Add(new ModToolTipNote(TablerIconKind.GitFork, new DynamicLocaleKey(LocaleKey.ModPage_ToolTip_AutoDependency)));
            }

            if (CatalogEntry?.Channels is { Count: > 0 } channels)
            {
                foreach (var (channelName, channelVersion) in channels)
                {
                    if (string.Equals(channelName, "stable", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(channelVersion, Version, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    notes.Add(
                        new ModToolTipNote(
                            TablerIconKind.Stack2,
                            new FormattedDynamicLocaleKey(
                                LocaleKey.ModPage_ToolTip_ChannelAvailable,
                                new DirectLocaleKey(channelName),
                                new DirectLocaleKey(channelVersion))));
                    break;
                }
            }

            if (InstalledSummary is { IsPendingRestart: true } pendingSummary)
            {
                notes.Add(
                    new ModToolTipNote(
                        TablerIconKind.Clock,
                        CreatePendingRestartLabelKey(pendingSummary),
                        IsWarning: false));
            }
            else if (_notices.FirstOrDefault(static n => !n.IsInfo) is { } warningOrErrorNotice)
            {
                notes.Add(new ModToolTipNote(warningOrErrorNotice.IconKind, warningOrErrorNotice.SummaryKey, IsWarning: true));
            }

            _toolTipNotes.Reset(notes);
        }

        /// <summary>
        /// Gets an optional numeric sort metric declared in repository catalog metadata.
        /// </summary>
        internal double? TryGetSortValue(string key) =>
            CatalogEntry?.Metadata.SortValues.TryGetValue(key, out var value) == true ? value : null;

        private static ModStatusBadge? ComputeStatusBadge(ModSummary? installed, ResolvedCatalogItem? catalog)
        {
            if (installed is null)
            {
                return catalog is { CompatibleVersion: null }
                    ? new ModStatusBadge(ModStatusBadgeKind.Warning, new DynamicLocaleKey(LocaleKey.ModPage_IncompatibleBadge))
                    : null;
            }

            if (installed.IsRevoked)
            {
                return new ModStatusBadge(
                    ModStatusBadgeKind.Error,
                    new DynamicLocaleKey(LocaleKey.ModPage_Status_Revoked));
            }

            if (installed.IsPendingRestart)
            {
                return new ModStatusBadge(ModStatusBadgeKind.PendingRestart, CreatePendingRestartLabelKey(installed));
            }

            return installed.State switch
            {
                ModState.Active => new ModStatusBadge(ModStatusBadgeKind.Active, new DynamicLocaleKey(LocaleKey.ModPage_Status_Active)),
                ModState.Initializing or ModState.Stopping => new ModStatusBadge(
                    ModStatusBadgeKind.Transitioning,
                    new DynamicLocaleKey(LocaleKey.ModPage_Status_Loading)),
                ModState.Failed or ModState.Blocked => new ModStatusBadge(
                    ModStatusBadgeKind.Error,
                    new DynamicLocaleKey(LocaleKey.ModPage_Status_Error)),
                ModState.Skipped => new ModStatusBadge(ModStatusBadgeKind.Warning, new DynamicLocaleKey(LocaleKey.ModPage_Status_Skipped)),
                _ => new ModStatusBadge(ModStatusBadgeKind.Inactive, new DynamicLocaleKey(LocaleKey.ModPage_Status_Inactive))
            };
        }

        private ModCornerBadge? ComputeCornerBadge()
        {
            if (!IsInstalled) return null;

            if (StatusBadge?.Kind == ModStatusBadgeKind.PendingRestart)
            {
                return new ModCornerBadge(
                    ModCornerBadgeKind.PendingRestart,
                    TablerIconKind.Clock,
                    StatusBadge.TextKey);
            }

            var firstAlertNotice = _notices.FirstOrDefault(static n => !n.IsInfo);
            if (StatusBadge?.Kind == ModStatusBadgeKind.Error)
            {
                return new ModCornerBadge(
                    ModCornerBadgeKind.Error,
                    IsRevoked ? TablerIconKind.ShieldOff : TablerIconKind.AlertCircle,
                    firstAlertNotice?.TitleKey ?? StatusBadge.TextKey);
            }

            if (StatusBadge?.Kind == ModStatusBadgeKind.Warning || firstAlertNotice is not null)
            {
                return new ModCornerBadge(
                    ModCornerBadgeKind.Warning,
                    TablerIconKind.AlertTriangle,
                    firstAlertNotice?.TitleKey ?? StatusBadge?.TextKey);
            }

            if (HasUpdate)
            {
                return new ModCornerBadge(ModCornerBadgeKind.Update, TablerIconKind.ArrowUp, UpdateButtonContentKey);
            }

            return StatusBadge?.Kind switch
            {
                ModStatusBadgeKind.Active => new ModCornerBadge(ModCornerBadgeKind.Active, TablerIconKind.Check, StatusBadge.TextKey),
                ModStatusBadgeKind.Transitioning => new ModCornerBadge(ModCornerBadgeKind.Transitioning, TablerIconKind.Loader, StatusBadge.TextKey),
                _ => new ModCornerBadge(ModCornerBadgeKind.Disabled, TablerIconKind.CircleOff, StatusBadge?.TextKey)
            };
        }

        private static IDynamicLocaleKey CreatePendingRestartLabelKey(ModSummary summary) =>
            summary.PendingRestartKind switch
            {
                ModPendingRestartKind.Uninstall => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Uninstall),
                ModPendingRestartKind.Update when summary.PendingOperation?.TargetInstallation is { } targetSlot =>
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_PendingRestart_Update_WithVersion,
                        new DirectLocaleKey(targetSlot.Version)),
                ModPendingRestartKind.Update => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Update),
                ModPendingRestartKind.Enable => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Enable),
                _ => new DynamicLocaleKey(LocaleKey.ModPage_PendingRestart_Disable)
            };

        private void RebuildNotices(ModSummary? installed, ResolvedCatalogItem? catalog, ModSourceInfo? configuredSource)
        {
            var next = new List<ModNoticeItem>();
            if (EphemeralProbe != null)
            {
                var summaryKey = EphemeralProbe.IsSigned
                    ? new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_SignedSummary,
                        new DirectLocaleKey(EphemeralProbe.NormalizedUrl))
                    : new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_UnsignedSummary,
                        new DirectLocaleKey(EphemeralProbe.NormalizedUrl));
                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_UnsubscribedNotice_Title),
                        summaryKey,
                        TechnicalDetail: null,
                        IsError: false));
            }
            else if (installed is { SourceId: ModStateRecord.LocalZipSourceId, IsPendingRestart: false } &&
                     PrimaryAdoptionCatalog is { CompatibleVersion: { } adoptVersion } zipAdoption)
            {
                var targetSourceId = zipAdoption.Source.Id;
                var targetSourceNameKey = _owner.CreateSourceNameKey(targetSourceId);
                var isNewer = ParseVersionSafe(adoptVersion.Version) > ParseVersionSafe(installed.Version);
                var adoptCommand = new AsyncRelayCommand(
                    token => _owner.SwitchModSourceAsync(this, targetSourceId, token),
                    () => _owner.CanMutateMods);

                if (isNewer)
                {
                    next.Add(
                        new ModNoticeItem(
                            new DynamicLocaleKey(LocaleKey.ModPage_Notice_LocalZipUpdateAvailable_Title),
                            new FormattedDynamicLocaleKey(
                                LocaleKey.ModPage_Notice_LocalZipUpdateAvailable_Summary,
                                targetSourceNameKey,
                                new DirectLocaleKey(adoptVersion.Version),
                                new DirectLocaleKey(installed.Version)),
                            TechnicalDetail: null,
                            IsError: false,
                            SeverityOverride: ModNoticeSeverity.Info,
                            ActionLabelKey: new DynamicLocaleKey(LocaleKey.ModPage_Notice_SwitchAndUpdate_Button),
                            ActionCommand: adoptCommand));
                }
                else
                {
                    next.Add(
                        new ModNoticeItem(
                            new DynamicLocaleKey(LocaleKey.ModPage_Notice_LocalZipAdoptable_Title),
                            new FormattedDynamicLocaleKey(
                                LocaleKey.ModPage_Notice_LocalZipAdoptable_Summary,
                                targetSourceNameKey,
                                new DirectLocaleKey(adoptVersion.Version)),
                            TechnicalDetail: null,
                            IsError: false,
                            SeverityOverride: ModNoticeSeverity.Info,
                            ActionLabelKey: new DynamicLocaleKey(LocaleKey.ModPage_Notice_SwitchToManaged_Button),
                            ActionCommand: adoptCommand));
                }
            }
            else if (installed is not null &&
                     configuredSource is null &&
                     !string.IsNullOrWhiteSpace(installed.SourceId) &&
                     installed.SourceId is not (BuiltInSourceId or ModStateRecord.LocalZipSourceId or ModStateRecord.LocalDirectorySourceId))
            {
                IDynamicLocaleKey? switchLabelKey = null;
                ICommand? switchCommand = null;
                if (!installed.IsPendingRestart && PrimaryAdoptionCatalog is { CompatibleVersion: not null } missingAdoption)
                {
                    var targetSourceId = missingAdoption.Source.Id;
                    switchLabelKey = new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_Notice_SwitchSourceTo_Button,
                        _owner.CreateSourceNameKey(targetSourceId));
                    switchCommand = new AsyncRelayCommand(
                        token => _owner.SwitchModSourceAsync(this, targetSourceId, token),
                        () => _owner.CanMutateMods);
                }

                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_Notice_MissingSource_Title),
                        new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_Notice_MissingSource_Summary,
                            new DirectLocaleKey(installed.SourceId)),
                        TechnicalDetail: null,
                        IsError: false,
                        ActionLabelKey: switchLabelKey,
                        ActionCommand: switchCommand));
            }

            if (installed?.ActiveRevocation is { } activeRevocation)
            {
                var localizedReason = ModLocalizedText.Resolve(activeRevocation.Reason, activeRevocation.Id);
                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_ModRevoked),
                        new DirectLocaleKey(localizedReason),
                        TechnicalDetail: $"{activeRevocation.Id} ({activeRevocation.Severity})",
                        IsError: true));
            }

            if (installed?.SkipReason is { } skipReason)
            {
                var (skipTitle, skipSummary) = skipReason == ModSkipReason.UnsupportedPlatform
                    ? (
                        new DynamicLocaleKey(LocaleKey.ModPage_SkipReason_UnsupportedPlatform_Title) as IDynamicLocaleKey,
                        new DynamicLocaleKey(LocaleKey.ModPage_SkipReason_UnsupportedPlatform_Detail) as IDynamicLocaleKey
                    )
                    : (
                        new FormattedDynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic, new DirectLocaleKey(skipReason.ToString())),
                        new DynamicLocaleKey(LocaleKey.ModPage_Diagnostic_Generic_Summary)
                    );
                next.Add(new ModNoticeItem(skipTitle, skipSummary, TechnicalDetail: null, IsError: false));
            }
            else if (catalog is { CompatibleVersion: null, IncompatibilityReason: { } reasonKey })
            {
                next.Add(
                    new ModNoticeItem(
                        new DynamicLocaleKey(LocaleKey.ModPage_IncompatibleBadge),
                        reasonKey,
                        TechnicalDetail: null,
                        IsError: false));
            }

            if (installed is { Diagnostics.Count: > 0 })
            {
                var initFailedDiagnostic = installed.Diagnostics.FirstOrDefault(static d =>
                    d.Code is "ModInitializeFailed" or "ModBinaryIncompatible");
                var initCleanupDiagnostic = installed.Diagnostics.FirstOrDefault(static d =>
                    string.Equals(d.Code, "ModInitializeCleanupFailed", StringComparison.Ordinal));
                var shouldConsolidateCleanup = initFailedDiagnostic is not null && initCleanupDiagnostic is not null;

                foreach (var diagnostic in installed.Diagnostics)
                {
                    if (installed.ActiveRevocation is not null &&
                        string.Equals(diagnostic.Code, "ModRevoked", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (shouldConsolidateCleanup && ReferenceEquals(diagnostic, initCleanupDiagnostic))
                    {
                        continue;
                    }

                    var notice = CreateDiagnosticNotice(diagnostic);
                    if (shouldConsolidateCleanup &&
                        ReferenceEquals(diagnostic, initFailedDiagnostic) &&
                        !string.IsNullOrWhiteSpace(initCleanupDiagnostic?.Detail))
                    {
                        var cleanupDetail = initCleanupDiagnostic.Detail.Trim();
                        var combinedDetail = string.IsNullOrWhiteSpace(notice.TechnicalDetail)
                            ? cleanupDetail
                            : $"{notice.TechnicalDetail}\n\n--- Cleanup error ---\n{cleanupDetail}";
                        notice = notice with { TechnicalDetail = combinedDetail };
                    }

                    next.Add(notice);
                }
            }

            _notices.Reset(next);
        }
    }

    private static ModNoticeItem CreateDiagnosticNotice(ModDiagnostic diagnostic)
    {
        var presentation = ModDiagnosticFormatter.Format(diagnostic);
        return new ModNoticeItem(
            presentation.TitleKey,
            presentation.SummaryKey,
            presentation.TechnicalDetail,
            presentation.IsError);
    }

    /// <summary>
    /// Classifies the severity level of a detail-pane notice banner.
    /// </summary>
    public enum ModNoticeSeverity
    {
        Info,
        Warning,
        Error
    }

    /// <summary>
    /// Represents a warning, error, or informational guidance banner displayed above a mod's detail tabs.
    /// </summary>
    public sealed record ModNoticeItem(
        IDynamicLocaleKey TitleKey,
        IDynamicLocaleKey SummaryKey,
        string? TechnicalDetail,
        bool IsError,
        ModNoticeSeverity? SeverityOverride = null,
        IDynamicLocaleKey? ActionLabelKey = null,
        ICommand? ActionCommand = null
    )
    {
        /// <summary>
        /// Gets the effective severity of this notice.
        /// </summary>
        public ModNoticeSeverity Severity => SeverityOverride ?? (IsError ? ModNoticeSeverity.Error : ModNoticeSeverity.Warning);

        /// <summary>
        /// Gets whether this notice is informational only and should not mark list cards with warnings.
        /// </summary>
        public bool IsInfo => Severity == ModNoticeSeverity.Info;

        /// <summary>
        /// Gets whether an inline action button should be displayed alongside the notice text.
        /// </summary>
        public bool HasAction => ActionCommand is not null && ActionLabelKey is not null;

        /// <summary>
        /// Gets the Tabler icon matching the notice severity.
        /// </summary>
        public TablerIconKind IconKind => Severity switch
        {
            ModNoticeSeverity.Error => TablerIconKind.AlertCircle,
            ModNoticeSeverity.Info => TablerIconKind.InfoCircle,
            _ => TablerIconKind.AlertTriangle
        };
    }

    /// <summary>
    /// Represents one selectable repository source entry in the detail-pane source switcher flyout.
    /// </summary>
    public sealed record ModSourceSwitchOption(
        string SourceId,
        IDynamicLocaleKey SourceNameKey,
        IDynamicLocaleKey VersionLabelKey,
        TablerIconKind VerificationIcon,
        bool IsTrusted,
        bool IsWarning,
        bool IsCurrent,
        bool IsCompatible,
        ICommand SelectCommand
    );

    internal sealed record ResolvedCatalogItem(
        ModSourceInfo Source,
        ModIndex Index,
        ModIndexEntry Entry,
        ModIndexVersion? CompatibleVersion,
        ModIndexVersion? DisplayVersion,
        IDynamicLocaleKey? IncompatibilityReason,
        IReadOnlyDictionary<string, string>? CategoryTitle,
        int SourceOrder,
        int ModOrder,
        Uri? ActiveIndexUri = null
    );
}
