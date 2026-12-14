using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Hosting.Management;
using Everywhere.Modding.Packaging;
using Everywhere.Navigation;
using Everywhere.Views.Modding;
using ShadUI;

namespace Everywhere.ViewModels;

public sealed partial class ModPageViewModel
{
    /// <summary>
    /// Finds a currently tracked installed or subscribed catalog presentation by canonical mod ID.
    /// </summary>
    public ModItemPresentation? FindItem(string id) => _mods.GetValueOrDefault(id);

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

        ActiveDetailMod = FindItem(action);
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

        var added = await ModSourcesDialog.ShowAddSourceDialogAsync(
            ModManager,
            dialogHost,
            initialUrl: addRequest.Url,
            initialCustomId: addRequest.CustomId,
            initialMirrors: FormatMirrorsForForm(addRequest.Mirrors),
            cancellationToken: cancellationToken);
        if (added)
        {
            await FetchCatalogsCoreAsync(shouldForceRefresh: true, showErrorToast: false, cancellationToken);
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

        await ResolveDeepLinkTargetAsync(
            modId,
            sourceUrl,
            mirrors,
            preferExistingWhenUnsubscribed: true,
            retryAction: retryToken => ResolveDeepLinkTargetAsync(
                modId,
                sourceUrl,
                mirrors,
                preferExistingWhenUnsubscribed: true,
                retryAction: null,
                retryToken),
            cancellationToken);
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
                out var mirrors))
        {
            return;
        }

        string? requestedVersion = null;
        var rawVersion = context.GetQueryValue("version")?.Trim();
        if (!string.IsNullOrEmpty(rawVersion))
        {
            if (!SemanticVersion.TryParse(rawVersion, out var parsedVersion))
            {
                return;
            }

            requestedVersion = parsedVersion.ToNormalizedString();
        }

        var existing = FindItem(modId);
        if (existing is { IsInstalled: true })
        {
            ActiveDetailMod = existing;
            if (requestedVersion is null ||
                string.Equals(existing.InstalledSummary?.Version, requestedVersion, StringComparison.OrdinalIgnoreCase))
            {
                ShowInfoToast(LocaleKey.ModPage_DeepLink_AlreadyInstalled.I18N().Format(existing.DisplayName));
                return;
            }

            await InstallItemAsync(existing, requestedVersion, forceConfirmation: true, cancellationToken);
            return;
        }

        Task ExecuteInstallAsync(CancellationToken token) =>
            ResolveAndInstallAsync(token);

        await ExecuteInstallAsync(cancellationToken);

        async Task ResolveAndInstallAsync(CancellationToken token)
        {
            var targetItem = await ResolveDeepLinkTargetAsync(
                modId,
                sourceUrl,
                mirrors,
                preferExistingWhenUnsubscribed: false,
                retryAction: ExecuteInstallAsync,
                token);
            if (targetItem is null || !ReferenceEquals(ActiveDetailMod, targetItem))
            {
                return;
            }

            await InstallItemAsync(targetItem, requestedVersion, forceConfirmation: true, token);
        }
    }

    private async Task<ModItemPresentation?> ResolveDeepLinkTargetAsync(
        string modId,
        string? sourceUrl,
        string[]? mirrors,
        bool preferExistingWhenUnsubscribed,
        Func<CancellationToken, Task>? retryAction,
        CancellationToken navigationToken)
    {
        var existing = FindItem(modId);
        var configuredSource = !string.IsNullOrWhiteSpace(sourceUrl) ? FindConfiguredSourceByUrl(sourceUrl) : null;

        if (configuredSource is { IsEnabled: false })
        {
            ActiveDetail = null;
            ShowWarningToast(LocaleKey.ModPage_DeepLink_SourceDisabled.I18N().Format(configuredSource.Id));
            return null;
        }

        if (existing is not null && (preferExistingWhenUnsubscribed || sourceUrl is null || configuredSource is not null))
        {
            ActiveDetailMod = existing;
            return existing;
        }

        if (string.IsNullOrWhiteSpace(sourceUrl))
        {
            ActiveDetail = null;
            ShowWarningToast(LocaleKey.ModPage_DeepLink_ModNotFound.I18N().Format(modId));
            return null;
        }

        var loadingState = new LoadingModDetailState(modId, sourceUrl);
        ActiveDetail = loadingState;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(navigationToken, loadingState.Token);
        var effectiveToken = linkedCts.Token;

        retryAction ??= retryToken => ResolveDeepLinkTargetAsync(
            modId,
            sourceUrl,
            mirrors,
            preferExistingWhenUnsubscribed,
            retryAction: null,
            retryToken);

        if (configuredSource is not null)
        {
            await FetchCatalogsCoreAsync(shouldForceRefresh: true, showErrorToast: false, effectiveToken);
            if (!ReferenceEquals(ActiveDetail, loadingState) || effectiveToken.IsCancellationRequested)
            {
                return null;
            }

            if (FindItem(modId) is { } refreshedItem)
            {
                ActiveDetailMod = refreshedItem;
                return refreshedItem;
            }

            ActiveDetail = new FailedModDetailState(
                modId,
                new DynamicLocaleKey(LocaleKey.ModPage_RemotePreview_LoadFailed_Title),
                new FormattedDynamicLocaleKey(
                    LocaleKey.ModPage_RemotePreview_ModNotFoundInSource,
                    new DirectLocaleKey(modId),
                    new DirectLocaleKey(configuredSource.Url)),
                retryAction: retryAction);
            return null;
        }

        return await ProbeAndLoadRemotePreviewAsync(
            modId,
            sourceUrl,
            mirrors,
            loadingState,
            retryAction,
            effectiveToken);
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

        var previewItem = CreateEphemeralRemotePreview(this, probe, entry, ModManager.HostEnvironment);
        ActiveDetail = new LoadedModDetailState(this, previewItem);
        return previewItem;
    }

    private async Task InstallFromProbedSourceAsync(
        ModRemoteSourceProbeResult probe,
        ModItemPresentation previewItem,
        string? requestedVersion,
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

        var selectedVersion = SelectCompatibleVersion(
            entry,
            ModManager.HostEnvironment,
            out var incompatibilityReason,
            exactVersion: requestedVersion);
        if (selectedVersion is null)
        {
            ShowWarningToast(
                LocaleKey.ModPage_IncompatibleBadge.I18N(),
                incompatibilityReason?.ToString());
            return;
        }

        if (TryGetDialogHost() is not { } dialogHost) return;

        var preview = BuildRemoteProbeInstallPreview(probe, entry, selectedVersion);
        var form = new ModInstallConfirmForm(preview, ModManager);
        var dialogResult = await dialogHost
            .CreateDialog(form, LocaleKey.ModPage_ConfirmInstall_DialogTitle.I18N())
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

                    var addedSourceId = FindConfiguredSourceByUrl(probe.NormalizedUrl)?.Id ?? probe.SuggestedSourceId;
                    await FetchCatalogsCoreAsync(shouldForceRefresh: true, showErrorToast: false, token);

                    var exactVersionRange = requestedVersion is not null ? $"[{requestedVersion}]" : null;
                    var plan = await ModManager.PlanInstallAsync(
                        entry.Id,
                        preferredSourceId: addedSourceId,
                        versionRange: exactVersionRange,
                        channel: null,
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
                        isUpdate: false,
                        progress => ModManager.InstallAsync(
                            entry.Id,
                            preferredSourceId: addedSourceId,
                            versionRange: exactVersionRange,
                            channel: null,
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

    private static ModInstallPlanPreview BuildRemoteProbeInstallPreview(
        ModRemoteSourceProbeResult probe,
        ModIndexEntry entry,
        ModIndexVersion selectedVersion)
    {
        var displayName = ModLocalizedText.Resolve(entry.Name, entry.Id);
        var sourceLabel = probe.Index?.Title is { Count: > 0 } titleMap && ModLocalizedText.ResolveEntry(titleMap) is { } localizedTitle
            ? (IDynamicLocaleKey)new DirectLocaleKey(localizedTitle)
            : new DirectLocaleKey(probe.SuggestedSourceId ?? probe.NormalizedUrl);
        var packageEntry = new ModInstallPackageEntry(
            displayName,
            selectedVersion.Version,
            sourceLabel,
            new DynamicLocaleKey(LocaleKey.ModPage_ConfirmInstall_Publisher_ThirdParty));

        var licenseEntries = new List<ModInstallLicenseEntry>();
        if (entry.License is { IsAcceptanceRequired: true, Spdx.Length: > 0 } license)
        {
            var summaryText = LocaleKey.ModPage_ConfirmInstall_LicenseEntry.I18N().Format(displayName, selectedVersion.Version, license.Spdx);
            licenseEntries.Add(
                new ModInstallLicenseEntry(
                    entry.Id,
                    license.Spdx,
                    summaryText,
                    probe.SuggestedSourceId ?? string.Empty,
                    selectedVersion.LicenseUrl));
        }

        return new ModInstallPlanPreview(
            [packageEntry],
            [],
            licenseEntries,
            HasCommunityOrThirdPartyPackages: true,
            HasUnsignedPackages: !probe.IsSigned,
            NewSourceNotice: new ModInstallNewSourceNotice(probe.NormalizedUrl, probe.IsSigned),
            DocumentReader: probe.DocumentReader);
    }

    private static string? FormatMirrorsForForm(IReadOnlyList<string>? mirrors) =>
        mirrors is { Count: > 0 } ? string.Join(", ", mirrors) : null;

    private ModSourceInfo? FindConfiguredSourceByUrl(string sourceUrl)
    {
        var normalized = Uri.TryCreate(sourceUrl.Trim(), UriKind.Absolute, out var parsed)
            ? parsed.AbsoluteUri
            : sourceUrl.Trim();
        return ModManager.Sources.FirstOrDefault(source =>
        {
            var existing = Uri.TryCreate(source.Url.Trim(), UriKind.Absolute, out var existingUri)
                ? existingUri.AbsoluteUri
                : source.Url.Trim();
            return string.Equals(existing, normalized, StringComparison.OrdinalIgnoreCase);
        });
    }
}
