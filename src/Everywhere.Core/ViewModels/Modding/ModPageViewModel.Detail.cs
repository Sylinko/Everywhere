using System.Globalization;
using System.Windows.Input;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Hosting.Resolution;
using Everywhere.Modding.Packaging;
using Everywhere.Utilities;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

public sealed partial class ModPageViewModel
{
    /// <summary>
    /// Represents the active in-page detail route state (loading skeleton, error state, or loaded mod details).
    /// </summary>
    public abstract class ModDetailState(string targetModId) : ObservableObject, IDisposable
    {
        /// <summary>
        /// Gets the canonical identifier of the mod targeted by the active detail route.
        /// </summary>
        public string TargetModId { get; } = targetModId;

        /// <summary>
        /// Refreshes locale-sensitive fields held by this detail state when the application language changes.
        /// </summary>
        public virtual void RefreshLocale()
        {
        }

        /// <inheritdoc />
        public abstract void Dispose();
    }

    /// <summary>
    /// Represents an in-flight remote repository probe or catalog refresh before the target mod detail is ready.
    /// Disposing this state cancels the pending operation automatically when the user navigates away.
    /// </summary>
    public sealed class LoadingModDetailState(string targetModId, string? sourceUrl = null) : ModDetailState(targetModId)
    {
        /// <summary>
        /// Gets the optional remote repository URL currently being probed.
        /// </summary>
        public string? SourceUrl { get; } = sourceUrl;

        /// <summary>
        /// Gets a cancellation token canceled automatically if the user leaves this detail view.
        /// </summary>
        public CancellationToken Token => _cts.Token;

        private readonly CancellationTokenSource _cts = new();
        private bool _isDisposed;

        /// <inheritdoc />
        public override void Dispose()
        {
            if (_isDisposed) return;

            _isDisposed = true;
            _cts.Cancel();
            _cts.Dispose();
        }
    }

    /// <summary>
    /// Represents a failed remote probe or missing mod lookup within the detail view, with an optional retry action.
    /// </summary>
    public sealed partial class FailedModDetailState : ModDetailState
    {
        /// <summary>
        /// Gets the localized heading describing the failure.
        /// </summary>
        public IDynamicLocaleKey TitleKey { get; }

        /// <summary>
        /// Gets the localized summary explaining why the preview could not be displayed.
        /// </summary>
        public IDynamicLocaleKey DescriptionKey { get; }

        /// <summary>
        /// Gets optional raw diagnostic details shown inside an optional details flyout.
        /// </summary>
        public string? TechnicalDetail { get; }

        /// <summary>
        /// Gets whether <see cref="TechnicalDetail"/> has content worth displaying.
        /// </summary>
        public bool HasTechnicalDetail => !string.IsNullOrEmpty(TechnicalDetail);

        /// <summary>
        /// Gets whether a retry command is available.
        /// </summary>
        public bool CanRetry => RetryCommand is not null;

        /// <summary>
        /// Gets the command that retries loading this detail target, if supported.
        /// </summary>
        public IAsyncRelayCommand? RetryCommand { get; }

        /// <summary>
        /// Initializes a new <see cref="FailedModDetailState"/> for <paramref name="targetModId"/>.
        /// </summary>
        public FailedModDetailState(
            string targetModId,
            IDynamicLocaleKey titleKey,
            IDynamicLocaleKey descriptionKey,
            string? technicalDetail = null,
            Func<CancellationToken, Task>? retryAction = null
        ) : base(targetModId)
        {
            TitleKey = titleKey;
            DescriptionKey = descriptionKey;
            TechnicalDetail = string.IsNullOrWhiteSpace(technicalDetail) ? null : technicalDetail.Trim();
            RetryCommand = retryAction is not null ? new AsyncRelayCommand(retryAction) : null;
        }

        [RelayCommand]
        private Task CopyTechnicalDetailAsync() => App.Clipboard.SetTextAsync(TechnicalDetail ?? string.Empty);

        public override void Dispose() { }
    }

    /// <summary>
    /// Represents a resolved mod detail session owning detail-only metadata projections,
    /// selected tab state, and asynchronous README loading independently of list cards.
    /// </summary>
    public sealed partial class LoadedModDetailState : ModDetailState
    {
        /// <summary>
        /// Gets the underlying mod presentation model.
        /// </summary>
        public ModItemPresentation Mod { get; private set; }

        /// <summary>
        /// Gets or sets the selected detail tab index (<c>0</c> Overview, <c>1</c> Settings).
        /// </summary>
        [ObservableProperty]
        public partial int SelectedTabIndex { get; set; }

        /// <summary>
        /// Gets the lazily loaded Markdown README content for <see cref="Mod"/>.
        /// </summary>
        [ObservableProperty]
        public partial string? ReadmeMarkdown { get; private set; }

        /// <summary>
        /// Gets whether the README document for <see cref="Mod"/> is currently being loaded.
        /// </summary>
        [ObservableProperty]
        public partial bool IsLoadingReadme { get; private set; }

        /// <summary>
        /// Gets icon-paired metadata and verification items displayed in the detail header subtitle row.
        /// </summary>
        public IReadOnlyBindableList<ModHeaderMetaItem> HeaderMetaItems => _headerMetaItems;

        /// <summary>
        /// Gets metadata rows displayed in the Overview details card.
        /// </summary>
        public IReadOnlyBindableList<ModMetadataField> MetadataFields => _metadataFields;

        /// <summary>
        /// Gets localized category and label tags displayed in the Overview details sidebar.
        /// </summary>
        public IReadOnlyBindableList<string> Tags => _tags;

        /// <summary>
        /// Gets logical mod dependencies displayed in the Overview details sidebar.
        /// </summary>
        public IReadOnlyBindableList<ModDependencyDisplayItem> DependencyItems => _dependencyItems;

        /// <summary>
        /// Gets all enabled subscribed sources available for this mod in priority order.
        /// </summary>
        public IReadOnlyBindableList<ModSourceSwitchOption> SourceOptions => _sourceOptions;

        /// <summary>
        /// Gets whether a source selector flyout should be exposed on the metadata Source row.
        /// </summary>
        [ObservableProperty]
        public partial bool CanSwitchSource { get; private set; }

        private readonly ModPageViewModel _owner;
        private readonly BindableList<ModHeaderMetaItem> _headerMetaItems = [];
        private readonly BindableList<ModMetadataField> _metadataFields = [];
        private readonly BindableList<string> _tags = [];
        private readonly BindableList<ModDependencyDisplayItem> _dependencyItems = [];
        private readonly BindableList<ModSourceSwitchOption> _sourceOptions = [];
        private CancellationTokenSource? _readmeCts;
        private bool _isDisposed;

        /// <summary>
        /// Initializes a loaded detail session for <paramref name="mod"/>.
        /// </summary>
        public LoadedModDetailState(ModPageViewModel owner, ModItemPresentation mod) : base(mod.Id)
        {
            _owner = owner;
            Mod = mod;
            SyncFromMod(forceReloadReadme: true);
        }

        /// <summary>
        /// Replaces an ephemeral preview presentation with the newly subscribed tracked <see cref="ModItemPresentation"/>
        /// while keeping the active detail view mounted.
        /// </summary>
        internal void ReplaceMod(ModItemPresentation next)
        {
            if (ReferenceEquals(Mod, next)) return;

            Mod = next;
            OnPropertyChanged(nameof(Mod));
            SyncFromMod(forceReloadReadme: string.IsNullOrWhiteSpace(ReadmeMarkdown));
        }

        /// <summary>
        /// Recomputes detail projections from <see cref="Mod"/> and optionally reloads its README document.
        /// </summary>
        internal void SyncFromMod(bool forceReloadReadme)
        {
            if (_isDisposed) return;

            if (!Mod.HasSettings && SelectedTabIndex != 0)
            {
                SelectedTabIndex = 0;
            }

            RefreshHeaderMeta();
            RefreshMetadata();

            if (forceReloadReadme)
            {
                LoadReadmeAsync(Mod).Detach(IExceptionHandler.DangerouslyIgnoreAllException);
            }
        }

        /// <summary>
        /// Cancels any in-flight README fetch when the view unloads without discarding the state.
        /// </summary>
        internal void CancelReadmeLoad()
        {
            DisposeHelper.CancelAndDisposeToDefault(ref _readmeCts);
            IsLoadingReadme = false;
        }

        /// <inheritdoc />
        public override void RefreshLocale()
        {
            if (_isDisposed) return;

            Mod.RefreshLocale();
            SyncFromMod(forceReloadReadme: true);
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            if (_isDisposed) return;

            _isDisposed = true;
            DisposeHelper.CancelAndDisposeToDefault(ref _readmeCts);
            ReadmeMarkdown = null;
            IsLoadingReadme = false;
        }

        /// <summary>
        /// Notifies source switcher menu commands when host mutation availability changes.
        /// </summary>
        internal void NotifySourceOptionsCanExecuteChanged()
        {
            foreach (var option in _sourceOptions)
            {
                if (option.SelectCommand is IRelayCommand relay)
                {
                    relay.NotifyCanExecuteChanged();
                }
            }
        }

        private void SelectPreviewSource(string sourceId)
        {
            if (_isDisposed) return;

            if (Mod.SelectPreviewCatalog(sourceId))
            {
                SyncFromMod(forceReloadReadme: true);
            }
        }

        private void RefreshHeaderMeta()
        {
            var items = new List<ModHeaderMetaItem>();
            if (!string.IsNullOrWhiteSpace(Mod.Author))
            {
                items.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.User,
                        new DirectLocaleKey(Mod.Author),
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Author)));
            }

            items.Add(
                new ModHeaderMetaItem(
                    Mod.Verification.Icon,
                    Mod.Verification.BadgeKey,
                    Mod.Verification.TextKey,
                    Mod.Verification.IsTrusted,
                    Mod.Verification.IsWarning));

            if (Mod.Provenance is { Repository: { Length: > 0 } repo, Commit: { Length: >= 7 } commit })
            {
                items.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.ShieldCheck,
                        new DynamicLocaleKey(LocaleKey.ModPage_Provenance_Badge),
                        new FormattedDynamicLocaleKey(
                            LocaleKey.ModPage_Provenance_ToolTip,
                            new DirectLocaleKey(repo),
                            new DirectLocaleKey(commit[..7]))));
            }

            AppendSortMetricChips(items, Mod.CatalogIndex, Mod.CatalogEntry);

            if (!string.IsNullOrWhiteSpace(Mod.LicenseSpdx))
            {
                items.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.Scale,
                        new DirectLocaleKey(Mod.LicenseSpdx),
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_License)));
            }

            _headerMetaItems.Reset(items);
        }

        private void RefreshMetadata()
        {
            var nextSourceOptions = new List<ModSourceSwitchOption>(Mod.AvailableCatalogs.Count + 1);
            foreach (var catalog in Mod.AvailableCatalogs)
            {
                var sourceId = catalog.Source.Id;
                var sourceNameKey = _owner.CreateSourceNameKey(sourceId);
                var verification = ModItemPresentation.ComputeVerification(
                    Mod.Id,
                    sourceId,
                    sourceNameKey,
                    catalog,
                    catalog.Source,
                    ephemeralProbe: null);
                var isCurrent = string.Equals(Mod.SourceId, sourceId, StringComparison.Ordinal);
                var isCompatible = catalog.CompatibleVersion is not null;
                IDynamicLocaleKey versionLabelKey = catalog.CompatibleVersion is { } compat
                    ? new DirectLocaleKey($"v{compat.Version}")
                    : new DynamicLocaleKey(LocaleKey.ModPage_IncompatibleBadge);
                ICommand selectCommand = Mod.IsInstalled
                    ? new AsyncRelayCommand(
                        token => _owner.SwitchModSourceAsync(Mod, sourceId, token),
                        () => _owner.CanMutateMods && !isCurrent && isCompatible)
                    : new RelayCommand(
                        () => SelectPreviewSource(sourceId),
                        () => !isCurrent);

                nextSourceOptions.Add(
                    new ModSourceSwitchOption(
                        sourceId,
                        sourceNameKey,
                        versionLabelKey,
                        verification.Icon,
                        verification.IsTrusted,
                        verification.IsWarning,
                        isCurrent,
                        isCompatible,
                        selectCommand));
            }

            if (Mod.IsInstalled &&
                !string.IsNullOrEmpty(Mod.SourceId) &&
                !nextSourceOptions.Any(static o => o.IsCurrent))
            {
                var currentVerification = ModItemPresentation.ComputeVerification(
                    Mod.Id,
                    Mod.SourceId,
                    Mod.SourceDisplayNameKey,
                    catalog: null,
                    configuredSource: null,
                    ephemeralProbe: null);
                var installedVersion = Mod.InstalledSummary?.Version ?? Mod.Version;
                nextSourceOptions.Insert(
                    0,
                    new ModSourceSwitchOption(
                        Mod.SourceId,
                        Mod.SourceDisplayNameKey,
                        new DirectLocaleKey($"v{installedVersion}"),
                        currentVerification.Icon,
                        currentVerification.IsTrusted,
                        currentVerification.IsWarning,
                        IsCurrent: true,
                        IsCompatible: true,
                        new RelayCommand(static () => { }, static () => false)));
            }
            else if (nextSourceOptions.FindIndex(static o => o.IsCurrent) is > 0 and var currentIndex)
            {
                var currentOption = nextSourceOptions[currentIndex];
                nextSourceOptions.RemoveAt(currentIndex);
                nextSourceOptions.Insert(0, currentOption);
            }

            _sourceOptions.Reset(nextSourceOptions);
            CanSwitchSource = !Mod.IsEphemeral &&
                (Mod.AvailableCatalogs.Count >= 2 ||
                    (Mod.IsInstalled && _sourceOptions.AsValueEnumerable().Any(static o => o is { IsCurrent: false, IsCompatible: true })));

            var selectedEntry = ResolveSelectedEntry(
                Mod.InstalledSummary,
                Mod.CatalogVersion,
                _owner.ModManager.HostEnvironment?.RuntimeIdentifier);
            var next = new List<ModMetadataField>
            {
                new(new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Id), Mod.Id, IsMonospace: true),
                new(new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Version), Mod.Version, IsMonospace: true),
                new(
                    new DynamicLocaleKey(LocaleKey.ModPage_Metadata_Source),
                    Value: null,
                    LocalizedValueKey: Mod.SourceDisplayNameKey,
                    SourceOptions: CanSwitchSource ? SourceOptions : null)
            };

            if (Mod.CatalogVersion?.Artifact.Size is > 0 and var artifactSize)
            {
                next.Add(
                    new ModMetadataField(
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_PackageSize),
                        Humanizer.HumanizeBytes(artifactSize)));
            }

            if (Mod.CatalogVersion?.PublishedAt is > 0 and var publishedAt)
            {
                var publishedText = DateTimeOffset.FromUnixTimeSeconds(publishedAt)
                    .ToLocalTime()
                    .ToString("yyyy-MM-dd", CultureInfo.CurrentUICulture);
                next.Add(new ModMetadataField(new DynamicLocaleKey(LocaleKey.ModPage_Metadata_PublishedAt), publishedText));
            }

            if (selectedEntry?.ModApiVersion is { Length: > 0 } apiVersion)
            {
                next.Add(new ModMetadataField(new DynamicLocaleKey(LocaleKey.ModPage_Metadata_ApiVersion), apiVersion, IsMonospace: true));
            }

            if (!string.IsNullOrWhiteSpace(Mod.LocalDirectoryPath))
            {
                next.Add(
                    new ModMetadataField(
                        new DynamicLocaleKey(LocaleKey.ModPage_Metadata_LocalPath),
                        Mod.LocalDirectoryPath,
                        IsMonospace: true));
            }

            _metadataFields.Reset(next);

            var tags = new List<string>();
            var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(Mod.CategoryTitle) && seenTags.Add(Mod.CategoryTitle))
            {
                tags.Add(Mod.CategoryTitle);
            }

            if (Mod.CatalogEntry?.Metadata.Labels is { Length: > 0 } labelIds)
            {
                foreach (var labelId in labelIds)
                {
                    if (string.IsNullOrWhiteSpace(labelId)) continue;

                    var labelTitle = Mod.CatalogIndex?.Metadata.Labels.TryGetValue(labelId, out var decl) == true &&
                        decl.Title.Count > 0
                            ? ModLocalizedText.Resolve(decl.Title, labelId)
                            : labelId;
                    if (!string.IsNullOrWhiteSpace(labelTitle) && seenTags.Add(labelTitle))
                    {
                        tags.Add(labelTitle);
                    }
                }
            }

            _tags.Reset(tags);

            var dependencies = selectedEntry?.Dependencies is { Length: > 0 } declaredDependencies
                ? declaredDependencies.Select(static dep => new ModDependencyDisplayItem(
                        dep.Id,
                        dep.IsOptional
                            ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Metadata_DependencyOptional, new DirectLocaleKey(dep.Version))
                            : new DirectLocaleKey(dep.Version)))
                    .ToList()
                : [];
            _dependencyItems.Reset(dependencies);
        }

        private async Task LoadReadmeAsync(ModItemPresentation mod)
        {
            DisposeHelper.CancelAndDisposeToDefault(ref _readmeCts);
            var cts = new CancellationTokenSource();
            _readmeCts = cts;
            var token = cts.Token;

            IsLoadingReadme = true;
            try
            {
                var markdown = await _owner.ReadModReadmeAsync(mod, token);
                if (_isDisposed || token.IsCancellationRequested || !ReferenceEquals(Mod, mod)) return;

                ReadmeMarkdown = string.IsNullOrWhiteSpace(markdown) ? null : markdown;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception)
            {
                if (!_isDisposed && !token.IsCancellationRequested && ReferenceEquals(Mod, mod))
                {
                    ReadmeMarkdown = null;
                }
            }
            finally
            {
                if (ReferenceEquals(_readmeCts, cts))
                {
                    IsLoadingReadme = false;
                }
            }
        }
    }

    internal static ResolvedCatalogItem CreateResolvedCatalogItem(
        ModSourceInfo source,
        ModIndex index,
        ModIndexEntry entry,
        ModHostEnvironment? host,
        int sourceOrder,
        int modOrder,
        Uri? activeIndexUri)
    {
        var compatibleVersion = SelectCompatibleVersion(entry, host, out var incompatibilityReason);
        var displayVersion = compatibleVersion ?? entry.Versions.FirstOrDefault();

        IReadOnlyDictionary<string, string>? categoryTitle = null;
        if (!string.IsNullOrWhiteSpace(entry.Metadata.Category) &&
            index.Metadata.Categories.TryGetValue(entry.Metadata.Category, out var categoryDecl))
        {
            categoryTitle = categoryDecl.Title;
        }

        return new ResolvedCatalogItem(
            source,
            index,
            entry,
            compatibleVersion,
            displayVersion,
            incompatibilityReason,
            categoryTitle,
            sourceOrder,
            modOrder,
            activeIndexUri);
    }

    internal static ModItemPresentation CreateEphemeralRemotePreview(
        ModPageViewModel owner,
        ModRemoteSourceProbeResult probe,
        ModIndexEntry entry,
        ModHostEnvironment? host)
    {
        var index = probe.Index ?? throw new ArgumentException("Remote source probe succeeded without an index.", nameof(probe));
        var syntheticSource = new ModSourceInfo
        {
            Id = probe.SuggestedSourceId ?? probe.NormalizedUrl,
            Url = probe.NormalizedUrl,
            Mirrors = probe.NormalizedMirrors,
            IsEnabled = true,
            IsSignatureRequired = probe.IsSigned,
            PublicKey = probe.PublicKey
        };

        var modOrder = Array.IndexOf(index.Mods, entry);
        var resolvedCatalog = CreateResolvedCatalogItem(
            syntheticSource,
            index,
            entry,
            host,
            sourceOrder: int.MaxValue,
            modOrder: modOrder >= 0 ? modOrder : 0,
            activeIndexUri: probe.ActiveIndexUri);

        var presentation = new ModItemPresentation(owner, entry.Id, probe);
        presentation.Update(
            installed: null,
            resolvedCatalog,
            availableCatalogs: [resolvedCatalog],
            configuredSource: null,
            availableUpdateVersion: null,
            isHostMutationBlocked: owner.IsPersistenceReconciliationRequired);
        return presentation;
    }

    private Task<string?> ReadModReadmeAsync(ModItemPresentation item, CancellationToken cancellationToken)
    {
        if (item is { IsEphemeral: false, InstalledSummary.Readme: { Count: > 0 } installedReadme } &&
            ModLocalizedText.ResolveEntry(installedReadme) is { } relativePath)
        {
            return ModManager.ReadInstalledDocumentAsync(item.Id, relativePath, cancellationToken);
        }

        if (item.CatalogVersion?.Readme is { Count: > 0 } catalogReadme &&
            ModLocalizedText.ResolveEntry(catalogReadme) is { } docRef)
        {
            return ReadCatalogDocumentAsync(item, docRef, cancellationToken);
        }

        return Task.FromResult<string?>(null);
    }

    private Task<string?> ReadCatalogDocumentAsync(ModItemPresentation item, string docRef, CancellationToken cancellationToken) =>
        item.EphemeralProbe is { } probe
            ? probe.DocumentReader is { } reader ? reader(docRef, cancellationToken) : Task.FromResult<string?>(null)
            : item.CatalogSource is { } source
                ? ModManager.ReadDocumentAsync(source.Id, docRef, cancellationToken)
                : Task.FromResult<string?>(null);

    /// <summary>
    /// Loads the primary license text and any bundled third-party notices for <paramref name="item"/>.
    /// </summary>
    public async Task<string?> LoadCombinedLicenseDocumentAsync(
        ModItemPresentation item,
        CancellationToken cancellationToken = default)
    {
        string? primary = null;
        var thirdPartyTexts = new List<string>();

        if (item is { IsEphemeral: false, InstalledSummary.License.File: { Length: > 0 } installedLicensePath })
        {
            primary = await ModManager.ReadInstalledDocumentAsync(item.Id, installedLicensePath, cancellationToken);
        }
        else if (item.CatalogVersion?.LicenseUrl is { Length: > 0 } licenseUrl)
        {
            primary = await ReadCatalogDocumentAsync(item, licenseUrl, cancellationToken);
        }

        if (item is { IsEphemeral: false, InstalledSummary.License.ThirdPartyFiles: { Length: > 0 } localThirdParty })
        {
            foreach (var file in localThirdParty)
            {
                var content = await ModManager.ReadInstalledDocumentAsync(item.Id, file, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content)) thirdPartyTexts.Add(content);
            }
        }
        else if (item.CatalogVersion?.ThirdPartyLicenseUrls is { Length: > 0 } remoteThirdParty)
        {
            foreach (var docRef in remoteThirdParty)
            {
                var content = await ReadCatalogDocumentAsync(item, docRef, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content)) thirdPartyTexts.Add(content);
            }
        }

        return FormatCombinedLicenseDocument(primary, thirdPartyTexts);
    }

    private async Task InstallItemAsync(
        ModItemPresentation item,
        string? requestedVersion,
        bool forceConfirmation,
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
                    forceConfirmation: forceConfirmation),
                ToastExceptionHandler,
                cancellationToken);
        }
        finally
        {
            item.IsInstalling = false;
        }
    }

    private static string? FormatCombinedLicenseDocument(string? primary, IReadOnlyList<string> thirdPartyTexts)
    {
        if (thirdPartyTexts.Count == 0) return primary;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(primary)) parts.Add(primary.TrimEnd());
        parts.Add(
            $"""
             --- {LocaleKey.ModPage_LicenseDialog_ThirdPartySection.I18N()} ---

             {string.Join("\n\n---\n\n", thirdPartyTexts)}
             """);
        return string.Join("\n\n", parts);
    }

    private static UniversalModEntry? ResolveSelectedEntry(
        ModSummary? installed,
        ModIndexVersion? catalogVersion,
        string? runtimeIdentifier)
    {
        var entry = installed?.Entry ?? catalogVersion?.Entry;
        if (entry is null) return null;

        var rid = runtimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        return ModPlatformSelector.Select(entry, rid) ?? (entry is PlatformModEntry platformEntry ? platformEntry.Variants.FirstOrDefault() : null);
    }

    private static void AppendSortMetricChips(
        List<ModHeaderMetaItem> items,
        ModIndex? catalogIndex,
        ModIndexEntry? catalogEntry)
    {
        if (catalogEntry?.Metadata.SortValues is not { Count: > 0 } sortValues) return;

        foreach (var (metricKey, metricValue) in sortValues)
        {
            if (!metricValue.HasValue) continue;

            var metricTitle = ResolveSortKeyTitle(catalogIndex, metricKey);
            var formattedValue = Humanizer.HumanizeNumber(metricValue.Value, "0.#", CultureInfo.CurrentUICulture);
            var exactToolTip = new DirectLocaleKey($"{metricTitle}: {metricValue.Value.ToString("N0", CultureInfo.CurrentUICulture)}");
            if (IsDownloadsMetricKey(metricKey))
            {
                items.Add(new ModHeaderMetaItem(TablerIconKind.Download, new DirectLocaleKey(formattedValue), exactToolTip));
            }
            else
            {
                items.Add(
                    new ModHeaderMetaItem(
                        TablerIconKind.ChartHistogram,
                        new DirectLocaleKey($"{metricTitle}: {formattedValue}"),
                        exactToolTip));
            }
        }
    }

    private static string ResolveSortKeyTitle(ModIndex? catalogIndex, string metricKey) =>
        catalogIndex?.Metadata.SortKeys.TryGetValue(metricKey, out var decl) == true && decl.Title.Count > 0
            ? ModLocalizedText.Resolve(decl.Title, metricKey)
            : metricKey;

    private static bool IsDownloadsMetricKey(string key) =>
        string.Equals(key, "downloads", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "download_count", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "installs", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Represents one metadata key/value entry inside the Overview details card.
    /// </summary>
    public sealed record ModMetadataField(
        IDynamicLocaleKey LabelKey,
        string? Value,
        IDynamicLocaleKey? LocalizedValueKey = null,
        bool IsMonospace = false,
        IReadOnlyBindableList<ModSourceSwitchOption>? SourceOptions = null)
    {
        /// <summary>
        /// Gets whether this metadata row exposes selectable repository sources.
        /// </summary>
        public bool HasSourceOptions => SourceOptions is { Count: > 0 };

        /// <summary>
        /// Gets whether a non-interactive localized label should be displayed instead of a source switcher trigger.
        /// </summary>
        public bool HasStaticLocalizedValue => LocalizedValueKey is not null && !HasSourceOptions;
    }

    /// <summary>
    /// Represents one icon-paired metadata or verification item displayed in the detail header subtitle row.
    /// </summary>
    public sealed record ModHeaderMetaItem(
        TablerIconKind Icon,
        IDynamicLocaleKey TextKey,
        IDynamicLocaleKey? ToolTipKey = null,
        bool IsTrusted = false,
        bool IsWarning = false
    );

    /// <summary>
    /// Represents a declared logical mod dependency displayed in the Overview details sidebar.
    /// </summary>
    public sealed record ModDependencyDisplayItem(
        string Id,
        IDynamicLocaleKey VersionLabelKey
    );
}
