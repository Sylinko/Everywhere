using Everywhere.Modding;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Navigation;
using Everywhere.Views.Modding;
using ShadUI;

namespace Everywhere.ViewModels;

public sealed partial class ModPageViewModel
{
    /// <inheritdoc />
    protected internal override async Task OnNavigatedToAsync(NavigationContext context, CancellationToken cancellationToken)
    {
        var segments = context.Segments;
        if (segments.Count == 0)
        {
            ActiveDetail = null;
            return;
        }

        var action = segments[0];
        if (string.Equals(action, ModDeepLink.AddSourceAction, StringComparison.OrdinalIgnoreCase))
        {
            await HandleAddSourceDeepLinkAsync(context, cancellationToken);
            return;
        }

        if (segments.Count >= 2 && string.Equals(action, ModDeepLink.OpenAction, StringComparison.OrdinalIgnoreCase))
        {
            await HandleOpenDeepLinkAsync(segments[1], context, cancellationToken);
            return;
        }

        if (segments.Count >= 2 && string.Equals(action, ModDeepLink.InstallAction, StringComparison.OrdinalIgnoreCase))
        {
            await HandleInstallDeepLinkAsync(segments[1], context, cancellationToken);
            return;
        }

        var modId = action.Trim();
        if (modId.Length == 0) return;

        await OpenModDetailCoreAsync(modId, sourceUrl: null, mirrors: null, cancellationToken);
    }

    private async Task HandleAddSourceDeepLinkAsync(NavigationContext context, CancellationToken cancellationToken)
    {
        if (!ModDeepLink.TryParseAddSourceQuery(
                context.GetQueryValue("url"),
                context.GetQueryValue("id"),
                ModDeepLink.GetMirrorsFromNavigationContext(context),
                out var addRequest))
        {
            return;
        }

        ActiveDetail = null;
        if (TryGetDialogHost() is not { } dialogHost) return;

        var isAdded = await ModSourcesDialog.ShowAddSourceDialogAsync(
            ModManager,
            dialogHost,
            initialUrl: addRequest.Url,
            initialCustomId: addRequest.CustomId,
            initialMirrors: FormatMirrorsForForm(addRequest.Mirrors),
            cancellationToken: cancellationToken);
        if (isAdded)
        {
            await FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: false, cancellationToken);
        }
    }

    private async Task HandleOpenDeepLinkAsync(
        string rawModId,
        NavigationContext context,
        CancellationToken cancellationToken)
    {
        if (!ModDeepLink.TryParseTargetAndOptionalSource(
                rawModId,
                context.GetQueryValue("sourceUrl"),
                ModDeepLink.GetMirrorsFromNavigationContext(context),
                out var modId,
                out var sourceUrl,
                out var mirrors))
        {
            return;
        }

        await OpenModDetailCoreAsync(modId, sourceUrl, mirrors, cancellationToken);
    }

    private async Task OpenModDetailCoreAsync(
        string modId,
        string? sourceUrl,
        string[]? mirrors,
        CancellationToken cancellationToken)
    {
        var targetItem = await ResolveDeepLinkTargetAsync(
            modId,
            sourceUrl,
            mirrors,
            shouldPreferExistingWhenUnsubscribed: true,
            isRetry: false,
            retryAction: null,
            cancellationToken);

        ApplyPreferredPreviewSource(targetItem, sourceUrl);
    }

    private async Task HandleInstallDeepLinkAsync(
        string rawModId,
        NavigationContext context,
        CancellationToken cancellationToken)
    {
        if (!ModDeepLink.TryParseTargetAndOptionalSource(
                rawModId,
                context.GetQueryValue("sourceUrl"),
                ModDeepLink.GetMirrorsFromNavigationContext(context),
                out var modId,
                out var sourceUrl,
                out var mirrors) ||
            !ModDeepLink.TryParseInstallVersionAndChannel(
                context.GetQueryValue("version"),
                context.GetQueryValue("channel"),
                out var requestedVersion,
                out var requestedChannel))
        {
            return;
        }

        var configuredSource = !string.IsNullOrWhiteSpace(sourceUrl)
            ? ModCatalogView.FindConfiguredSourceByUrl(ModManager.Sources, sourceUrl)
            : null;
        if (configuredSource is { IsEnabled: false })
        {
            ActiveDetail = null;
            ShowWarningToast(LocaleKey.ModPage_DeepLink_SourceDisabled.I18N().Format(configuredSource.Id));
            return;
        }

        var existing = FindItem(modId);
        var shouldProbeUnsubscribedSource = !string.IsNullOrWhiteSpace(sourceUrl) && configuredSource is null;
        if (existing is { IsInstalled: true } && !shouldProbeUnsubscribedSource)
        {
            // Render the already-installed mod detail immediately without showing a detail skeleton,
            // then await initial catalogs if they are still in flight so upgrade/adoption catalogs are available.
            ActiveDetailMod = existing;
            if (!_hasFetchedCatalogs)
            {
                await EnsureInitialCatalogsAsync().WaitAsync(cancellationToken);
                existing = FindItem(modId);
                if (existing is null) return;
            }

            if (configuredSource is not null && !existing.HasCatalogFromSource(configuredSource.Id))
            {
                await FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: false, cancellationToken);
                existing = FindItem(modId);
                if (existing is null) return;
            }

            ActiveDetailMod = existing;
            var resolved = ResolveInstalledDeepLinkInstallTarget(
                existing,
                configuredSource,
                requestedVersion,
                requestedChannel,
                out var failureReason);

            if (configuredSource is not null &&
                resolved is { TargetCatalog: not null, IsAlreadyLatestOnTarget: true })
            {
                await FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: false, cancellationToken);
                existing = FindItem(modId);
                if (existing is null) return;

                ActiveDetailMod = existing;
                resolved = ResolveInstalledDeepLinkInstallTarget(
                    existing,
                    configuredSource,
                    requestedVersion,
                    requestedChannel,
                    out failureReason);
            }

            if (resolved is null)
            {
                if (configuredSource is not null)
                {
                    ShowWarningToast(
                        LocaleKey.ModPage_RemotePreview_LoadFailed_Title.I18N(),
                        LocaleKey.ModPage_RemotePreview_ModNotFoundInSource.I18N().Format(modId, configuredSource.Url));
                }
                else if (failureReason is not null)
                {
                    ShowWarningToast(LocaleKey.ModPage_IncompatibleBadge.I18N(), failureReason.ToString());
                }
                else
                {
                    ShowInfoToast(LocaleKey.ModPage_DeepLink_AlreadyInstalled.I18N().Format(existing.DisplayName));
                }

                return;
            }

            if (resolved.TargetCatalog is null)
            {
                if (failureReason is not null)
                {
                    ShowWarningToast(LocaleKey.ModPage_IncompatibleBadge.I18N(), failureReason.ToString());
                }
                else
                {
                    ShowInfoToast(LocaleKey.ModPage_DeepLink_AlreadyInstalled.I18N().Format(existing.DisplayName));
                }

                return;
            }

            if (resolved.IsAlreadyLatestOnTarget)
            {
                ShowInfoToast(LocaleKey.ModPage_DeepLink_AlreadyLatest.I18N().Format(existing.DisplayName, existing.Version));
                return;
            }

            await InstallItemAsync(
                existing,
                requestedVersion,
                shouldForceConfirmation: true,
                cancellationToken,
                preferredSourceId: resolved.TargetCatalog.Source.Id,
                requestedChannel: requestedVersion is null ? (requestedChannel ?? "stable") : null);
            return;
        }

        await ResolveAndInstallAsync(isRetry: false, cancellationToken);

        async Task ResolveAndInstallAsync(bool isRetry, CancellationToken token)
        {
            var targetItem = await ResolveDeepLinkTargetAsync(
                modId,
                sourceUrl,
                mirrors,
                shouldPreferExistingWhenUnsubscribed: false,
                isRetry: isRetry,
                retryAction: retryToken => ResolveAndInstallAsync(isRetry: true, retryToken),
                token);
            if (targetItem is null || !ReferenceEquals(ActiveDetailMod, targetItem))
            {
                return;
            }

            ApplyPreferredPreviewSource(targetItem, sourceUrl);

            await InstallItemAsync(
                targetItem,
                requestedVersion,
                shouldForceConfirmation: true,
                token,
                preferredSourceId: configuredSource?.Id ?? targetItem.CatalogSource?.Id,
                requestedChannel: requestedChannel);
        }
    }

    private void ApplyPreferredPreviewSource(ModItemPresentation? targetItem, string? sourceUrl)
    {
        if (targetItem is not { IsInstalled: false, IsEphemeral: false } ||
            string.IsNullOrWhiteSpace(sourceUrl) ||
            ModCatalogView.FindConfiguredSourceByUrl(ModManager.Sources, sourceUrl) is not { IsEnabled: true } configuredSource)
        {
            return;
        }

        if (targetItem.SelectPreviewCatalog(configuredSource.Id, CatalogView) &&
            ActiveDetail is LoadedModDetailState loaded &&
            ReferenceEquals(loaded.Mod, targetItem))
        {
            loaded.SyncFromMod(CatalogView, CanMutateMods, forceReloadReadme: true);
        }
    }

    private InstalledDeepLinkInstallTarget? ResolveInstalledDeepLinkInstallTarget(
        ModItemPresentation existing,
        ModSourceInfo? configuredSource,
        string? requestedVersion,
        string? requestedChannel,
        out IDynamicLocaleKey? incompatibilityReason)
    {
        incompatibilityReason = null;
        var targetCatalog = configuredSource is not null
            ? existing.FindCatalogFromSource(configuredSource.Id)
            : existing.FindCatalogFromSource(existing.SourceId) ?? existing.PrimaryAdoptionCatalog;
        if (targetCatalog is null)
        {
            return null;
        }

        var targetVersion = ModCatalogView.SelectCompatibleVersion(
            targetCatalog.Entry,
            ModManager.HostEnvironment,
            out incompatibilityReason,
            exactVersion: requestedVersion,
            preferredChannel: requestedChannel);
        if (targetVersion is null)
        {
            return new InstalledDeepLinkInstallTarget(TargetCatalog: null, IsAlreadyLatestOnTarget: false);
        }

        var installedVersionText = existing.InstalledSummary?.Version;
        var isSameSource = string.Equals(existing.SourceId, targetCatalog.Source.Id, StringComparison.Ordinal);
        var isSameVersion = ModHostCompatibility.AreVersionsEquivalent(installedVersionText, targetVersion.Version);
        var isInstalledNewerThanTarget =
            ModHostCompatibility.ParseVersionOrZero(installedVersionText) >
            ModHostCompatibility.ParseVersionOrZero(targetVersion.Version);
        var isAlreadyLatestOnTarget = isSameSource &&
            (isSameVersion || (requestedVersion is null && requestedChannel is null && isInstalledNewerThanTarget));

        return new InstalledDeepLinkInstallTarget(targetCatalog, isAlreadyLatestOnTarget);
    }

    private async Task<ModItemPresentation?> ResolveDeepLinkTargetAsync(
        string modId,
        string? sourceUrl,
        string[]? mirrors,
        bool shouldPreferExistingWhenUnsubscribed,
        bool isRetry,
        Func<CancellationToken, Task>? retryAction,
        CancellationToken navigationToken)
    {
        var configuredSource = !string.IsNullOrWhiteSpace(sourceUrl)
            ? ModCatalogView.FindConfiguredSourceByUrl(ModManager.Sources, sourceUrl)
            : null;
        if (configuredSource is { IsEnabled: false })
        {
            ActiveDetail = null;
            ShowWarningToast(LocaleKey.ModPage_DeepLink_SourceDisabled.I18N().Format(configuredSource.Id));
            return null;
        }

        var isUnsubscribedSource = !string.IsNullOrWhiteSpace(sourceUrl) && configuredSource is null;
        var existing = FindItem(modId);
        if (existing is not null && (shouldPreferExistingWhenUnsubscribed || !isUnsubscribedSource))
        {
            ActiveDetailMod = existing;
            return existing;
        }

        // Enter LoadingModDetailState immediately so any unknown mod route (plain ModPage/<id> during initial
        // catalog skeleton, cold-start deep link, or remote probe) shows the detail-pane skeleton without blocking.
        var loadingState = new LoadingModDetailState(modId, sourceUrl, isAwaitingRemoteProbe: isUnsubscribedSource);
        ActiveDetail = loadingState;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(navigationToken, loadingState.Token);
        var effectiveToken = linkedCts.Token;

        retryAction ??= retryToken => ResolveDeepLinkTargetAsync(
            modId,
            sourceUrl,
            mirrors,
            shouldPreferExistingWhenUnsubscribed,
            isRetry: true,
            retryAction: null,
            retryToken);

        if (isUnsubscribedSource && sourceUrl is not null)
        {
            return await ProbeAndLoadRemotePreviewAsync(
                modId,
                sourceUrl,
                mirrors,
                loadingState,
                retryAction,
                effectiveToken);
        }

        try
        {
            if (isRetry || configuredSource is not null)
            {
                if (!isRetry && _initialCatalogFetchTask is { IsCompleted: false } inFlight)
                {
                    await inFlight.WaitAsync(effectiveToken);
                }

                if (isRetry || FindItem(modId) is null)
                {
                    await FetchCatalogsCoreAsync(
                        shouldForceRefresh: true,
                        shouldShowErrorToast: false,
                        effectiveToken);
                }
            }
            else if (!_hasFetchedCatalogs)
            {
                await EnsureInitialCatalogsAsync().WaitAsync(effectiveToken);
            }
        }
        catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
        {
            return null;
        }

        if (!ReferenceEquals(ActiveDetail, loadingState) || effectiveToken.IsCancellationRequested)
        {
            return null;
        }

        if (FindItem(modId) is { } resolvedItem)
        {
            ActiveDetailMod = resolvedItem;
            return resolvedItem;
        }

        if (configuredSource is not null)
        {
            ActiveDetail = new FailedModDetailState(
                modId,
                new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title),
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_ModNotFoundInSource,
                    new DirectLocaleKey(modId),
                    new DirectLocaleKey(configuredSource.Url)),
                technicalDetail: CatalogErrorSummary,
                retryAction: retryAction);
            return null;
        }

        var failureTitleKey = !string.IsNullOrWhiteSpace(CatalogErrorSummary)
            ? new DynamicLocaleKey(LocaleKey.ModPage_Toast_CatalogRefreshFailed)
            : new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title);
        ActiveDetail = new FailedModDetailState(
            modId,
            failureTitleKey,
            new FormattedDynamicLocaleKey(
                LocaleKey.ModPage_DeepLink_ModNotFound,
                new DirectLocaleKey(modId)),
            technicalDetail: CatalogErrorSummary,
            retryAction: retryAction);
        return null;
    }

    private async Task<ModItemPresentation?> ProbeAndLoadRemotePreviewAsync(
        string modId,
        string sourceUrl,
        string[]? mirrors,
        LoadingModDetailState loadingState,
        Func<CancellationToken, Task> retryAction,
        CancellationToken cancellationToken)
    {
        ModRemoteSourceProbeResult probe;
        try
        {
            probe = await ModManager.ProbeRemoteSourceAsync(sourceUrl, mirrors, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(ActiveDetail, loadingState))
            {
                ActiveDetail = new FailedModDetailState(
                    modId,
                    new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title),
                    new FormattedDynamicLocaleKey(
                        LocaleKey.ModPage_RemotePreview_LoadFailed_Description,
                        new DirectLocaleKey(sourceUrl)),
                    technicalDetail: exception.Message,
                    retryAction: retryAction);
            }

            return null;
        }

        if (!ReferenceEquals(ActiveDetail, loadingState) || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        if (!probe.IsSuccess || probe.Index is null)
        {
            ActiveDetail = new FailedModDetailState(
                modId,
                new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title),
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_LoadFailed_Description,
                    new DirectLocaleKey(string.IsNullOrWhiteSpace(probe.NormalizedUrl) ? sourceUrl : probe.NormalizedUrl)),
                technicalDetail: probe.ErrorMessage,
                retryAction: retryAction);
            return null;
        }

        var entry = probe.Index.Mods.FirstOrDefault(m => string.Equals(m.Id, modId, StringComparison.Ordinal));
        if (entry is null)
        {
            ActiveDetail = new FailedModDetailState(
                modId,
                new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title),
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_ModNotFoundInSource,
                    new DirectLocaleKey(modId),
                    new DirectLocaleKey(probe.NormalizedUrl)),
                retryAction: retryAction);
            return null;
        }

        var previewItem = ModItemPresentation.CreateEphemeralRemotePreview(
            probe,
            entry,
            ModManager.HostEnvironment,
            IsPersistenceReconciliationRequired);
        ActiveDetail = new LoadedModDetailState(ModManager, CatalogView, previewItem, CanMutateMods);
        return previewItem;
    }

    private async Task InstallFromProbedSourceAsync(
        ModRemoteSourceProbeResult probe,
        ModItemPresentation previewItem,
        string? requestedVersion,
        string? requestedChannel,
        CancellationToken cancellationToken)
    {
        var index = probe.Index;
        var entry = previewItem.CatalogEntry ??
            index?.Mods.FirstOrDefault(m => string.Equals(m.Id, previewItem.Id, StringComparison.Ordinal));
        if (entry is null)
        {
            ShowWarningToast(LocaleKey.ModPage_DeepLink_ModNotFound.I18N().Format(previewItem.Id));
            return;
        }

        var selectedVersion = ModCatalogView.SelectCompatibleVersion(
            entry,
            ModManager.HostEnvironment,
            out var incompatibilityReason,
            exactVersion: requestedVersion,
            preferredChannel: requestedChannel);
        if (selectedVersion is null)
        {
            ShowWarningToast(
                LocaleKey.ModPage_IncompatibleBadge.I18N(),
                incompatibilityReason?.ToString());
            return;
        }

        if (TryGetDialogHost() is not { } dialogHost) return;

        var existingInstalled = FindItem(entry.Id)?.InstalledSummary;
        var preview = ModOperationPreviewBuilder.BuildRemoteProbeInstallPreview(
            probe,
            entry,
            selectedVersion,
            CatalogView,
            existingInstalled,
            previewItem.IconSource ?? FindItem(entry.Id)?.IconSource);
        var form = new ModInstallConfirmForm(preview, ModManager);
        var dialogResult = await dialogHost
            .CreateDialog(form, form.TitleText)
            .WithPrimaryButton(form.PrimaryButtonText)
            .WithCancelButton(LocaleKey.Common_Cancel.I18N())
            .ShowAsync(cancellationToken);
        if (dialogResult != DialogResult.Primary) return;

        var preAccepted = form.BuildAcceptedLicenses();
        previewItem.IsInstalling = true;
        try
        {
            await ExecuteBusyTaskAsync(
                async token =>
                {
                    var addResult = await ModManager.AddCustomSourceAsync(
                        probe.NormalizedUrl,
                        id: null,
                        mirrors: probe.NormalizedMirrors,
                        isUntrustedConfirmed: !probe.IsSigned,
                        cancellationToken: token);
                    if (addResult.Status != ModOperationStatus.Applied)
                    {
                        await PresentOperationResultAsync(addResult, token);
                        return;
                    }

                    var addedSourceId =
                        ModCatalogView.FindConfiguredSourceByUrl(ModManager.Sources, probe.NormalizedUrl)?.Id
                        ?? probe.SuggestedSourceId;
                    await FetchCatalogsCoreAsync(shouldForceRefresh: true, shouldShowErrorToast: false, token);

                    var exactVersionRange = requestedVersion is not null ? $"[{selectedVersion.Version}]" : null;
                    var effectiveChannel = requestedVersion is null ? (requestedChannel ?? "stable") : null;
                    var plan = await ModManager.PlanInstallAsync(
                        entry.Id,
                        preferredSourceId: addedSourceId,
                        versionRange: exactVersionRange,
                        channel: effectiveChannel,
                        cancellationToken: token);
                    if (plan.Status is not (ModOperationStatus.Applied or ModOperationStatus.ConfirmationRequired))
                    {
                        await PresentOperationResultAsync(plan, token);
                        return;
                    }

                    var mergedAccepted = new Dictionary<string, ModAcceptedLicense>(preAccepted, StringComparer.Ordinal);
                    var hasUnacceptedLicenses = plan.PendingLicenses.Any(req => !mergedAccepted.ContainsKey(req.ModId));
                    var hasExtraDownloads = plan.SolveResult?.Packages.Any(pkg =>
                        !pkg.IsAlreadyInstalledVersion && !string.Equals(pkg.Id, entry.Id, StringComparison.Ordinal)) == true;
                    if (hasUnacceptedLicenses || hasExtraDownloads || plan.AffectedDependencies.Count > 0)
                    {
                        var extraAccepted = await ConfirmInstallPlanAsync(plan, entry.Id, token);
                        if (extraAccepted is null) return;

                        foreach (var pair in extraAccepted)
                        {
                            mergedAccepted[pair.Key] = pair.Value;
                        }
                    }

                    var displayName = ModLocalizedText.Resolve(entry.Name, entry.Id);
                    var installResult = await RunDownloadWithProgressAsync(
                        displayName,
                        isUpdate: existingInstalled is not null,
                        progress => ModManager.InstallAsync(
                            entry.Id,
                            preferredSourceId: addedSourceId,
                            versionRange: exactVersionRange,
                            channel: effectiveChannel,
                            acceptedLicenses: mergedAccepted,
                            progress: progress,
                            cancellationToken: token));
                    await PresentOperationResultAsync(installResult, token);
                },
                ToastExceptionHandler,
                cancellationToken);
        }
        finally
        {
            previewItem.IsInstalling = false;
        }
    }

    private static string? FormatMirrorsForForm(IReadOnlyList<string>? mirrors) =>
        mirrors is { Count: > 0 } ? string.Join(", ", mirrors) : null;

    private sealed record InstalledDeepLinkInstallTarget(
        ModResolvedCatalogItem? TargetCatalog,
        bool IsAlreadyLatestOnTarget
    );
}
