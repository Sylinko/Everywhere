using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Hosting;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Views.Modding;
using ShadUI;

namespace Everywhere.ViewModels;

public sealed partial class ModPageViewModel
{
    /// <summary>
    /// Imports a standalone <c>.zip</c> mod archive from <paramref name="path"/>.
    /// </summary>
    public Task<ModOperationResult> ImportZipFromPathAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteImportCoreAsync(token => ModManager.ImportZipAsync(path, token), cancellationToken);

    /// <summary>
    /// Imports an unpacked local development directory from <paramref name="path"/>.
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

    /// <summary>
    /// Toggles the enabled state of <paramref name="item"/>, presenting any cascade or download confirmation dialogs.
    /// </summary>
    public Task SetModEnabledAsync(
        ModItemPresentation? item,
        bool isTargetEnabled,
        CancellationToken cancellationToken = default)
    {
        if (item is not { IsInstalled: true } || IsPersistenceReconciliationRequired || item.IsEnabled == isTargetEnabled)
        {
            return Task.CompletedTask;
        }

        return ExecuteBusyTaskAsync(
            token => HandleSetModEnabledAsync(item, isTargetEnabled, token),
            ToastExceptionHandler,
            cancellationToken);
    }

    /// <summary>
    /// Migrates <paramref name="item"/> to <paramref name="targetSourceId"/> with user confirmation.
    /// </summary>
    public Task SwitchModSourceAsync(
        ModItemPresentation? item,
        string? targetSourceId,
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
            shouldForceConfirmation: true,
            cancellationToken,
            preferredSourceId: targetSourceId,
            requestedChannel: "stable");
    }

    /// <summary>
    /// Loads the primary license text and any bundled third-party notices for <paramref name="item"/>.
    /// </summary>
    public Task<string?> LoadCombinedLicenseDocumentAsync(
        ModItemPresentation item,
        CancellationToken cancellationToken = default) =>
        ModDocumentReader.LoadCombinedLicenseDocumentAsync(ModManager, item, cancellationToken);

    /// <summary>
    /// Projects an interactive installation plan result into View-ready display entries.
    /// </summary>
    public ModInstallPlanPreview BuildInstallPlanPreview(ModOperationResult plan, string targetModId) =>
        ModOperationPreviewBuilder.BuildInstallPlanPreview(plan, targetModId, CatalogView, _mods);

    /// <summary>
    /// Creates a View-ready preview of affected dependents and orphan auto-dependencies before uninstalling <paramref name="item"/>.
    /// </summary>
    public ModUninstallPreview CreateUninstallPreview(ModItemPresentation item) =>
        ModOperationPreviewBuilder.CreateUninstallPreview(item, ModManager, _mods);

    /// <summary>
    /// Creates a View-ready summary of pending restart entries and combined diagnostic logs.
    /// </summary>
    public ModRestartDetailsSnapshot CreateRestartDetailsSnapshot(IReadOnlyList<ModDiagnostic>? extraDiagnostics = null) =>
        ModOperationPreviewBuilder.CreateRestartDetailsSnapshot(ModManager, IsPersistenceReconciliationRequired, extraDiagnostics);

    /// <summary>
    /// Displays an error or warning toast when <paramref name="result"/> indicates failures; remains silent on success or restart-pending states.
    /// </summary>
    public void ReportOperationFailureToast(ModOperationResult result)
    {
        switch (result.Status)
        {
            case ModOperationStatus.CompletedWithErrors:
                ToastHost
                    .CreateToast(
                        LocaleKey.ModPage_Toast_OperationCompletedWithErrors.I18N(),
                        ModOperationPreviewBuilder.FormatConciseFailureSummary(result, _mods))
                    .OnBottomRight()
                    .DismissOnClick()
                    .ShowWarning();
                break;
            case ModOperationStatus.Failed:
            case ModOperationStatus.ConfirmationRequired:
                ToastHost
                    .CreateToast(
                        LocaleKey.ModPage_Toast_OperationFailed.I18N(),
                        ModOperationPreviewBuilder.FormatConciseFailureSummary(result, _mods))
                    .OnBottomRight()
                    .DismissOnClick()
                    .ShowError();
                break;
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
        var path = folders.AsValueEnumerable().FirstOrDefault()?.TryGetLocalPath();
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
            await FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: false, cancellationToken);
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
                        preferredSourceId: summary?.SourceId is Modding.ModManager.BuiltInSourceId ? null : summary?.SourceId,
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

        await InstallItemAsync(item, requestedVersion: null, shouldForceConfirmation: false, cancellationToken);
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
                preferredSourceId: summary?.SourceId is Modding.ModManager.BuiltInSourceId ? null : summary?.SourceId,
                channel: summary?.PreferredChannel,
                token),
            ToastExceptionHandler,
            cancellationToken);
    }

    [RelayCommand]
    private Task SetActiveDetailModEnabledAsync(bool isEnabled, CancellationToken cancellationToken) =>
        SetModEnabledAsync(ActiveDetailMod, isEnabled, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanMutateMods))]
    private Task SwitchActiveModSourceAsync(string? targetSourceId, CancellationToken cancellationToken) =>
        SwitchModSourceAsync(ActiveDetailMod, targetSourceId, cancellationToken);

    [RelayCommand]
    private Task SelectActiveModSourceAsync(ModSourceSwitchOption? option, CancellationToken cancellationToken)
    {
        if (option is not { CanSelect: true } || ActiveDetail is not LoadedModDetailState loaded)
        {
            return Task.CompletedTask;
        }

        if (loaded.Mod.IsInstalled)
        {
            return SwitchModSourceAsync(loaded.Mod, option.SourceId, cancellationToken);
        }

        loaded.SelectPreviewSource(option.SourceId, CatalogView);
        return Task.CompletedTask;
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
                var isConfirmed = await DialogHost
                    .CreateDialog(form, LocaleKey.ModPage_ConfirmUninstall_DialogTitle.I18N().Format(item.DisplayName))
                    .WithPrimaryButton(LocaleKey.ModPage_UninstallButton_Content.I18N(), buttonStyle: ButtonStyle.Destructive)
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(token) == DialogResult.Primary;
                if (!isConfirmed) return;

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
                var isConfirmed = await DialogHost
                    .CreateDialog(
                        LocaleKey.ModPage_ConfirmRollback_Message.I18N().Format(item.DisplayName, previousVersion),
                        LocaleKey.ModPage_ConfirmRollback_DialogTitle.I18N())
                    .WithPrimaryButton(LocaleKey.ModPage_RollbackButton_Content.I18N().Format(previousVersion))
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(token) == DialogResult.Primary;
                if (!isConfirmed) return;

                var result = await ModManager.RollbackAsync(item.Id, token);
                await PresentOperationResultAsync(result, token);
            },
            ToastExceptionHandler,
            cancellationToken);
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

    /// <summary>
    /// Opens an external HTTP(S) URL in the default browser.
    /// </summary>
    [RelayCommand]
    private static async Task OpenUrlAsync(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;

        await Launcher.LaunchUriAsync(uri);
    }

    private void NotifyMutationCommandsCanExecuteChanged()
    {
        ImportZipCommand.NotifyCanExecuteChanged();
        ImportDirectoryCommand.NotifyCanExecuteChanged();
        InstallModCommand.NotifyCanExecuteChanged();
        UpdateModCommand.NotifyCanExecuteChanged();
        UpdateAllModsCommand.NotifyCanExecuteChanged();
        SwitchActiveModSourceCommand.NotifyCanExecuteChanged();
        UninstallModCommand.NotifyCanExecuteChanged();
        RollbackModCommand.NotifyCanExecuteChanged();
        CancelPendingOperationCommand.NotifyCanExecuteChanged();
        ReloadLocalDirectoryCommand.NotifyCanExecuteChanged();

        foreach (var item in _mods.Values)
        {
            item.SetHostMutationBlocked(IsPersistenceReconciliationRequired);
        }

        if (_activeDetail is LoadedModDetailState loaded)
        {
            loaded.UpdateMutationAvailability(CanMutateMods);
        }
    }

    private async Task<ModOperationResult> ExecuteImportCoreAsync(
        Func<CancellationToken, Task<ModOperationResult>> importAction,
        CancellationToken cancellationToken)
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

    private async Task InstallItemAsync(
        ModItemPresentation item,
        string? requestedVersion,
        bool shouldForceConfirmation,
        CancellationToken cancellationToken,
        string? preferredSourceId = null,
        string? requestedChannel = null)
    {
        if (item.EphemeralProbe is { } probe)
        {
            await InstallFromProbedSourceAsync(
                probe,
                item,
                requestedVersion,
                requestedChannel,
                cancellationToken);
            return;
        }

        var versionRange = string.IsNullOrWhiteSpace(requestedVersion) ? null : $"[{requestedVersion}]";
        var effectiveSourceId = preferredSourceId ?? item.CatalogSource?.Id;
        var effectiveChannel = requestedVersion is null ? requestedChannel : null;
        item.IsInstalling = true;
        try
        {
            await ExecuteBusyTaskAsync(
                token => RunPlannedInstallOrUpdateAsync(
                    item,
                    isUpdate: false,
                    preferredSourceId: effectiveSourceId,
                    channel: effectiveChannel,
                    token,
                    versionRange: versionRange,
                    shouldForceConfirmation: shouldForceConfirmation),
                ToastExceptionHandler,
                cancellationToken);
        }
        finally
        {
            item.IsInstalling = false;
        }
    }

    private async Task HandleSetModEnabledAsync(ModItemPresentation item, bool isTargetEnabled, CancellationToken cancellationToken)
    {
        var result = await ModManager.SetEnabledAsync(
            item.Id,
            isTargetEnabled,
            shouldCascadeDependents: false,
            shouldCascadeDependencies: false,
            cancellationToken: cancellationToken);

        if (!isTargetEnabled &&
            result is { Status: ModOperationStatus.ConfirmationRequired, AffectedDependents.Count: > 0 })
        {
            var dependentNames = ModOperationPreviewBuilder.FormatModList(result.AffectedDependents, _mods);
            var message = LocaleKey.ModPage_ConfirmCascadeDisable_Message.I18N().Format(item.DisplayName, dependentNames);
            var isConfirmed = await DialogHost
                .CreateDialog(message, LocaleKey.ModPage_ConfirmCascadeDisable_DialogTitle.I18N())
                .WithPrimaryButton(LocaleKey.Common_Yes.I18N(), buttonStyle: ButtonStyle.Destructive)
                .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                .ShowAsync(cancellationToken) == DialogResult.Primary;
            if (!isConfirmed) return;

            result = await ModManager.SetEnabledAsync(
                item.Id,
                isEnabled: false,
                shouldCascadeDependents: true,
                shouldCascadeDependencies: false,
                cancellationToken: cancellationToken);
        }
        else if (isTargetEnabled && result.Status == ModOperationStatus.ConfirmationRequired)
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
                var dependencyNames = ModOperationPreviewBuilder.FormatModList(result.AffectedDependencies, _mods);
                var message = LocaleKey.ModPage_ConfirmCascadeEnable_Message
                    .I18N()
                    .Format(item.DisplayName, dependencyNames, result.AffectedDependencies.Count);
                var isConfirmed = await DialogHost
                    .CreateDialog(message, LocaleKey.ModPage_ConfirmCascadeEnable_DialogTitle.I18N())
                    .WithPrimaryButton(LocaleKey.Common_Yes.I18N())
                    .WithCancelButton(LocaleKey.Common_Cancel.I18N())
                    .ShowAsync(cancellationToken) == DialogResult.Primary;
                if (!isConfirmed) return;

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
        bool shouldForceConfirmation = false)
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
        if (shouldForceConfirmation || plan.PendingLicenses.Count > 0 || hasExtraDownloads || plan.AffectedDependencies.Count > 0)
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
        CancellationToken cancellationToken)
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
            var preview = ModOperationPreviewBuilder.BuildDependencyFailurePreview(solve, result.Message);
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

    private async Task<ModOperationResult> RunDownloadWithProgressAsync(
        string displayName,
        bool isUpdate,
        Func<IProgress<double>, Task<ModOperationResult>> execute)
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
}
