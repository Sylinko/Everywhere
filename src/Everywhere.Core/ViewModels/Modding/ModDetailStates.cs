using System.Globalization;
using Avalonia.Input.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Modding;
using Everywhere.Modding.Packaging;
using Everywhere.Utilities;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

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
/// Represents an in-flight remote repository probe or initial catalog wait before the target mod detail is ready.
/// Disposing this state cancels the pending operation automatically when the user navigates away.
/// </summary>
public sealed class LoadingModDetailState(
    string targetModId,
    string? sourceUrl = null,
    bool isAwaitingRemoteProbe = false
) : ModDetailState(targetModId)
{
    /// <summary>
    /// Gets the optional remote repository URL currently being probed or refreshed.
    /// </summary>
    public string? SourceUrl { get; } = sourceUrl;

    /// <summary>
    /// Gets whether this loading state is probing an unsubscribed remote source rather than waiting on subscribed catalogs.
    /// </summary>
    public bool IsAwaitingRemoteProbe { get; } = isAwaitingRemoteProbe;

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

    /// <inheritdoc />
    public override void Dispose()
    {
    }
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

    private readonly IModManager _modManager;
    private readonly BindableList<ModHeaderMetaItem> _headerMetaItems = [];
    private readonly BindableList<ModMetadataField> _metadataFields = [];
    private readonly BindableList<string> _tags = [];
    private readonly BindableList<ModDependencyDisplayItem> _dependencyItems = [];
    private readonly BindableList<ModSourceSwitchOption> _sourceOptions = [];

    private ModCatalogView _catalogView;
    private CancellationTokenSource? _readmeCts;
    private bool _canMutateMods;
    private bool _isDisposed;

    /// <summary>
    /// Initializes a loaded detail session for <paramref name="mod"/> using narrowed <see cref="IModManager"/> and <see cref="ModCatalogView"/> dependencies.
    /// </summary>
    public LoadedModDetailState(
        IModManager modManager,
        ModCatalogView catalogView,
        ModItemPresentation mod,
        bool canMutateMods
    ) : base(mod.Id)
    {
        _modManager = modManager;
        _catalogView = catalogView;
        _canMutateMods = canMutateMods;
        Mod = mod;
        SyncFromMod(catalogView, canMutateMods, forceReloadReadme: true);
    }

    /// <summary>
    /// Replaces an ephemeral preview presentation with the newly subscribed tracked <see cref="ModItemPresentation"/>
    /// while keeping the active detail view mounted.
    /// </summary>
    public void ReplaceMod(ModItemPresentation next, ModCatalogView catalogView, bool canMutateMods)
    {
        if (ReferenceEquals(Mod, next)) return;

        Mod = next;
        OnPropertyChanged(nameof(Mod));
        SyncFromMod(catalogView, canMutateMods, forceReloadReadme: string.IsNullOrWhiteSpace(ReadmeMarkdown));
    }

    /// <summary>
    /// Recomputes detail projections from <see cref="Mod"/> and optionally reloads its README document.
    /// </summary>
    public void SyncFromMod(ModCatalogView catalogView, bool canMutateMods, bool forceReloadReadme)
    {
        if (_isDisposed) return;

        _catalogView = catalogView;
        _canMutateMods = canMutateMods;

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
    /// Updates source-option selectability when host busy or persistence locks change.
    /// </summary>
    public void UpdateMutationAvailability(bool canMutateMods)
    {
        if (_isDisposed || _canMutateMods == canMutateMods) return;

        _canMutateMods = canMutateMods;
        RefreshMetadata();
    }

    /// <summary>
    /// Switches the previewed source while <see cref="Mod"/> is uninstalled and refreshes detail projections and README.
    /// </summary>
    public void SelectPreviewSource(string sourceId, ModCatalogView catalogView)
    {
        if (_isDisposed) return;

        if (Mod.SelectPreviewCatalog(sourceId, catalogView))
        {
            SyncFromMod(catalogView, _canMutateMods, forceReloadReadme: true);
        }
    }

    /// <summary>
    /// Cancels any in-flight README fetch when the view unloads without discarding the state.
    /// </summary>
    public void CancelReadmeLoad()
    {
        DisposeHelper.CancelAndDisposeToDefault(ref _readmeCts);
        IsLoadingReadme = false;
    }

    /// <inheritdoc />
    public override void RefreshLocale()
    {
        if (_isDisposed) return;

        Mod.RefreshLocale();
        SyncFromMod(_catalogView, _canMutateMods, forceReloadReadme: true);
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

        ModTrustPresentation.AppendSortMetricChips(items, Mod.CatalogIndex, Mod.CatalogEntry);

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
            var sourceNameKey = _catalogView.CreateSourceNameKey(sourceId);
            var verification = ModTrustPresentation.ComputeVerification(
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
            var canSelect = Mod.IsInstalled
                ? _canMutateMods && !isCurrent && isCompatible
                : !isCurrent;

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
                    canSelect));
        }

        if (Mod.IsInstalled &&
            !string.IsNullOrEmpty(Mod.SourceId) &&
            !nextSourceOptions.Any(static o => o.IsCurrent))
        {
            var currentVerification = ModTrustPresentation.ComputeVerification(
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
                    CanSelect: false));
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
            _modManager.HostEnvironment?.RuntimeIdentifier);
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
            ? declaredDependencies
                .AsValueEnumerable()
                .Select(static dep => new ModDependencyDisplayItem(
                    dep.Id,
                    dep.IsOptional
                        ? new FormattedDynamicLocaleKey(LocaleKey.ModPage_Metadata_DependencyOptional, new DirectLocaleKey(dep.Version))
                        : new DirectLocaleKey(dep.Version)))
                .ToArray()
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
            var markdown = await ModDocumentReader.ReadModReadmeAsync(_modManager, mod, token);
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
}

/// <summary>
/// Stateless document reader loading installed or remote README and license texts for <see cref="ModItemPresentation"/>.
/// </summary>
public static class ModDocumentReader
{
    /// <summary>
    /// Reads the localized README Markdown document for <paramref name="item"/>, or <see langword="null"/> when none is packaged.
    /// </summary>
    public static Task<string?> ReadModReadmeAsync(
        IModManager modManager,
        ModItemPresentation item,
        CancellationToken cancellationToken)
    {
        if (item is { IsEphemeral: false, InstalledSummary.Readme: { Count: > 0 } installedReadme } &&
            ModLocalizedText.ResolveEntry(installedReadme) is { } relativePath)
        {
            return modManager.ReadInstalledDocumentAsync(item.Id, relativePath, cancellationToken);
        }

        if (item.CatalogVersion?.Readme is { Count: > 0 } catalogReadme &&
            ModLocalizedText.ResolveEntry(catalogReadme) is { } docRef)
        {
            return ReadCatalogDocumentAsync(modManager, item, docRef, cancellationToken);
        }

        return Task.FromResult<string?>(null);
    }

    /// <summary>
    /// Loads the primary license text and any bundled third-party notices for <paramref name="item"/>.
    /// </summary>
    public static async Task<string?> LoadCombinedLicenseDocumentAsync(
        IModManager modManager,
        ModItemPresentation item,
        CancellationToken cancellationToken = default)
    {
        string? primary = null;
        var thirdPartyTexts = new List<string>();

        if (item is { IsEphemeral: false, InstalledSummary.License.File: { Length: > 0 } installedLicensePath })
        {
            primary = await modManager.ReadInstalledDocumentAsync(item.Id, installedLicensePath, cancellationToken);
        }
        else if (item.CatalogVersion?.LicenseUrl is { Length: > 0 } licenseUrl)
        {
            primary = await ReadCatalogDocumentAsync(modManager, item, licenseUrl, cancellationToken);
        }

        if (item is { IsEphemeral: false, InstalledSummary.License.ThirdPartyFiles: { Length: > 0 } localThirdParty })
        {
            foreach (var file in localThirdParty)
            {
                var content = await modManager.ReadInstalledDocumentAsync(item.Id, file, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content)) thirdPartyTexts.Add(content);
            }
        }
        else if (item.CatalogVersion?.ThirdPartyLicenseUrls is { Length: > 0 } remoteThirdParty)
        {
            foreach (var docRef in remoteThirdParty)
            {
                var content = await ReadCatalogDocumentAsync(modManager, item, docRef, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content)) thirdPartyTexts.Add(content);
            }
        }

        return FormatCombinedLicenseDocument(primary, thirdPartyTexts);
    }

    private static Task<string?> ReadCatalogDocumentAsync(
        IModManager modManager,
        ModItemPresentation item,
        string docRef,
        CancellationToken cancellationToken)
    {
        if (item.EphemeralProbe is { } probe)
        {
            return probe.DocumentReader is { } reader ? reader(docRef, cancellationToken) : Task.FromResult<string?>(null);
        }

        return item.CatalogSource is { } source
            ? modManager.ReadDocumentAsync(source.Id, docRef, cancellationToken)
            : Task.FromResult<string?>(null);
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
}
