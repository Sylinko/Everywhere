using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Collections;
using Everywhere.Common;
using LiveMarkdown.Avalonia;
using Microsoft.Extensions.Logging;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.ViewModels;

public sealed class ReleaseInfo
{
    public DateTimeOffset PublishedDate { get; set; }

    public string? Tag { get; set; }

    public Uri? HtmlUrl { get; set; }

    public string? ReleaseNotes { get; set; }

    public bool IsCurrent { get; set; }

    [field: AllowNull, MaybeNull]
    public ObservableStringBuilder MarkdownBuilder => field ??= new ObservableStringBuilder().Append(ReleaseNotes);
}

public enum UpdatePageAction
{
    Hidden,
    DownloadAndInstall,
    Install,
    InstallFallback,
    Retry,
    Cancel
}

public sealed partial class ChangeLogViewModel : BusyViewModelBase
{
    [GeneratedRegex(@"^##\s+\[(?<tag>v[0-9.]+)\]\((?<url>[^\)]+)\)\s+-\s+(?<date>\d{4}-\d{2}-\d{2})")]
    private static partial Regex VersionHeaderRegex();

    public ISoftwareUpdater SoftwareUpdater { get; }

    public IReadOnlyBindableList<ReleaseInfo> ReleaseInfos { get; }

    [ObservableProperty]
    public partial ReleaseInfo? SelectedReleaseInfo { get; set; }

    /// <summary>
    /// Gets the action projected from page discovery and the shared operation, without a second workflow state.
    /// </summary>
    public UpdatePageAction UpdateAction
    {
        get
        {
            if (SoftwareUpdater.CurrentOperation is { IsActive: true } operation)
                return operation.CanCancel ? UpdatePageAction.Cancel : UpdatePageAction.Hidden;
            if (IsBusy) return UpdatePageAction.Hidden;
            if (_resolvedAction is UpdatePageAction.Install or UpdatePageAction.DownloadAndInstall)
                return SoftwareUpdater.ReadyUpdate?.HasSamePackageIdentity(_resolvedTarget) == true
                    ? UpdatePageAction.Install
                    : UpdatePageAction.DownloadAndInstall;
            return _resolvedAction;
        }
    }

    /// <summary>
    /// Gets the active operation's target, or the release resolved by this page.
    /// </summary>
    public SoftwareUpdateMetadata? UpdateTarget
    {
        get
        {
            if (IsBusy) return null;
            return SoftwareUpdater.CurrentOperation is { IsActive: true, Target: { } target } ? target : _resolvedTarget;
        }
    }

    public bool IsUpdateButtonVisible =>
        IsUpdateInProgress ||
        UpdateAction != UpdatePageAction.Hidden &&
        (SoftwareUpdater.CanInstallInApp || UpdateAction == UpdatePageAction.Retry);

    /// <summary>
    /// Keeps non-cancellable handoff and cancellation stages visible without accepting another action.
    /// </summary>
    public bool IsUpdateButtonEnabled => UpdateAction != UpdatePageAction.Hidden;

    /// <summary>
    /// Gets whether hover and keyboard focus should expose cancellation.
    /// </summary>
    public bool CanCancelUpdate => UpdateAction == UpdatePageAction.Cancel;

    /// <summary>
    /// Gets the live-localized status or next action shown inside the update button.
    /// </summary>
    public IDynamicLocaleKey UpdateButtonContentKey
    {
        get
        {
            if (SoftwareUpdater.CurrentOperation is { IsActive: true } operation)
            {
                return operation.Stage switch
                {
                    SoftwareUpdateOperationStage.Checking => new DynamicLocaleKey(LocaleKey.CommonSettings_SoftwareUpdate_CheckingUpdateTitle_Text),
                    SoftwareUpdateOperationStage.Downloading when HasUpdateProgress => new FormattedDynamicLocaleKey(
                        LocaleKey.ChangeLogView_DownloadingProgress_Text, Math.Round(UpdateProgress * 100)),
                    SoftwareUpdateOperationStage.Downloading => new DynamicLocaleKey(LocaleKey.ChangeLogView_Downloading_Text),
                    SoftwareUpdateOperationStage.Validating => new DynamicLocaleKey(LocaleKey.CommonSettings_SoftwareUpdate_Toast_ValidatingUpdate),
                    SoftwareUpdateOperationStage.Cancelling => new DynamicLocaleKey(LocaleKey.CommonSettings_SoftwareUpdate_Toast_CancellingUpdate),
                    SoftwareUpdateOperationStage.Installing => new DynamicLocaleKey(LocaleKey.ChangeLogView_StartingInstaller_Text),
                    _ => DirectLocaleKey.Empty
                };
            }

            var hasFailed = SoftwareUpdater.CurrentOperation is { Stage: SoftwareUpdateOperationStage.Failed, Target: { } target } &&
                target.HasSamePackageIdentity(UpdateTarget);
            return UpdateAction switch
            {
                UpdatePageAction.DownloadAndInstall => new DynamicLocaleKey(hasFailed
                    ? LocaleKey.ChangeLogView_RetryDownloadButton_Content
                    : LocaleKey.ChangeLogView_DownloadButton_Content),
                UpdatePageAction.Install or UpdatePageAction.InstallFallback => new DynamicLocaleKey(hasFailed
                    ? LocaleKey.ChangeLogView_RetryInstallButton_Content
                    : LocaleKey.ChangeLogView_InstallUpdateButton_Content),
                UpdatePageAction.Retry => new DynamicLocaleKey(LocaleKey.ChangeLogView_RecheckButton_Content),
                _ => DirectLocaleKey.Empty
            };
        }
    }

    /// <summary>
    /// Retains the exact target version and cached-package caveat without crowding the button label.
    /// </summary>
    public IDynamicLocaleKey? UpdateButtonToolTipKey => UpdateAction switch
    {
        UpdatePageAction.DownloadAndInstall => new FormattedDynamicLocaleKey(
            LocaleKey.ChangeLogView_DownloadAndInstallButton_Content, UpdateTarget?.Version),
        UpdatePageAction.Install => new FormattedDynamicLocaleKey(LocaleKey.ChangeLogView_InstallButton_Content, UpdateTarget?.Version),
        UpdatePageAction.InstallFallback => new FormattedDynamicLocaleKey(
            LocaleKey.ChangeLogView_InstallFallbackButton_Content, UpdateTarget?.Version),
        _ => null
    };

    /// <summary>
    /// Gets the icon for the idle action. Active work uses the view's rotating loading indicator.
    /// </summary>
    public TablerIconKind UpdateButtonIcon => UpdateAction switch
    {
        UpdatePageAction.Install or UpdatePageAction.InstallFallback => TablerIconKind.Package,
        UpdatePageAction.Retry => TablerIconKind.Refresh,
        _ => TablerIconKind.Download
    };

    /// <summary>
    /// Gets whether shared update work is currently running, independently of page refreshes.
    /// </summary>
    public bool IsUpdateInProgress => SoftwareUpdater.CurrentOperation is { IsActive: true };

    /// <summary>
    /// Shows a determinate fill only while the downloader reports measurable progress.
    /// </summary>
    public bool HasUpdateProgress => SoftwareUpdater.CurrentOperation is
        { Stage: SoftwareUpdateOperationStage.Downloading, IsIndeterminate: false };

    /// <summary>
    /// Gets normalized download progress for the button background.
    /// </summary>
    public double UpdateProgress
    {
        get
        {
            var progress = SoftwareUpdater.CurrentOperation?.Progress ?? 0d;
            return double.IsFinite(progress) ? Math.Clamp(progress, 0d, 1d) : 0d;
        }
    }

    private readonly IUpdateReleaseSource _releaseSource;
    private readonly ILogger<ChangeLogViewModel> _logger;
    private readonly SourceCache<ReleaseInfo, string> _releaseInfosSource = new(r => r.Tag ?? string.Empty);
    private UpdatePageAction _resolvedAction;
    private SoftwareUpdateMetadata? _resolvedTarget;

    public ChangeLogViewModel(ISoftwareUpdater softwareUpdater, IUpdateReleaseSource releaseSource, ILogger<ChangeLogViewModel> logger)
    {
        SoftwareUpdater = softwareUpdater;
        _releaseSource = releaseSource;
        _logger = logger;

        _releaseInfosSource.Connect()
            .ObserveOnAvaloniaDispatcher()
            .SortAndBind(
                out var releaseInfos,
                SortExpressionComparer<ReleaseInfo>
                    .Descending(r => SemanticVersion.TryParse(r.Tag?.TrimStart('v', 'V'), out var v) ? v : new SemanticVersion(0))
                    .ThenByDescending(r => r.PublishedDate)
            )
            .Subscribe()
            .AddTo(LifetimeDisposables);
        ReleaseInfos = releaseInfos.ToReadOnlyBindableList();
        LifetimeDisposables.Add(_releaseInfosSource);

        softwareUpdater.PropertyChanged += HandleSoftwareUpdaterPropertyChanged;
        LifetimeDisposables.Add(Disposable.Create(() => softwareUpdater.PropertyChanged -= HandleSoftwareUpdaterPropertyChanged));
    }

    protected internal override Task ViewLoaded(CancellationToken cancellationToken) => RefreshAsync(cancellationToken);

    protected override void OnIsBusyChanged() => UpdateProjectedAction();

    private Task RefreshAsync(CancellationToken cancellationToken) => ExecuteBusyTaskAsync(
        async token =>
        {
            var updateChannel = SoftwareUpdater.UpdateChannel;
            SetResolvedAction(UpdatePageAction.Hidden, null);
            _releaseInfosSource.Clear();
            SelectedReleaseInfo = null;

            if (updateChannel == UpdateChannel.Stable)
            {
                try
                {
                    var releases = await LoadLocalChangeLogAsync(token);
                    _releaseInfosSource.AddOrUpdate(releases);
                    SelectFirstReleaseInfo();
                }
                catch (Exception ex)
                {
                    ex = HandledSystemException.Handle(ex);
                    _logger.LogError(ex, "Failed to load local changelog.");
                    SetRefreshFailureAction();

                    // ReSharper disable once PossibleIntendedRethrow
                    throw ex;
                }
            }

            try
            {
                // Explicit navigation must expose the cached fallback even without startup recovery.
                await SoftwareUpdater.RecoverCachedPackageAsync(token);
                var releases = (await LoadRemoteVersionHistoryAsync(updateChannel, token)).ToArray();
                _releaseInfosSource.AddOrUpdate(releases);
                SelectFirstReleaseInfo();

                var newestRelease = releases
                    .AsValueEnumerable()
                    .Select(release => new
                    {
                        Release = release,
                        Version = SemanticVersion.TryParse(release.Tag?.TrimStart('v', 'V'), out var version) ? version : null
                    })
                    .Where(item => item.Version is not null && item.Version > RuntimeConstants.Version)
                    .OrderByDescending(item => item.Version)
                    .FirstOrDefault();
                if (newestRelease?.Release.Tag is not { } newestTag)
                {
                    SetResolvedAction(UpdatePageAction.Hidden, null);
                    return;
                }

                var resolvedUpdate = await _releaseSource.GetReleaseAsync(updateChannel, newestTag, token);
                var action = SoftwareUpdater.ReadyUpdate?.HasSamePackageIdentity(resolvedUpdate) == true
                    ? UpdatePageAction.Install
                    : UpdatePageAction.DownloadAndInstall;
                SetResolvedAction(action, resolvedUpdate);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (SoftwareUpdateConsistencyException ex)
            {
                _logger.LogError(ex, "Version history and fixed release details are inconsistent.");
                SetResolvedAction(UpdatePageAction.Retry, null);
                throw;
            }
            catch (TimeoutException ex)
            {
                var handledException = new HandledSystemException(
                    ex,
                    HandledSystemExceptionType.Timeout,
                    new DynamicLocaleKey(LocaleKey.FriendlyExceptionMessage_HttpRequest_RequestTimeout));
                _logger.LogError(handledException, "Failed to load version history.");
                SetRefreshFailureAction();
                throw handledException;
            }
            catch (Exception ex)
            {
                ex = HandledSystemException.Handle(ex);
                _logger.LogError(ex, "Failed to load version history.");
                SetRefreshFailureAction();
                // ReSharper disable once PossibleIntendedRethrow
                throw ex;
            }
        },
        ToastExceptionHandler,
        cancellationToken);

    private async static Task<List<ReleaseInfo>> LoadLocalChangeLogAsync(CancellationToken cancellationToken)
    {
        var releases = new List<ReleaseInfo>();
        await using var changeLogStream = AssetLoader.Open(new Uri("avares://Everywhere.Core/Assets/CHANGELOG.md", UriKind.Absolute));
        using var changeLogReader = new StreamReader(changeLogStream);

        ReleaseInfo? currentRelease = null;
        var currentNotes = new StringBuilder();

        while (await changeLogReader.ReadLineAsync(cancellationToken) is { } line)
        {
            var match = VersionHeaderRegex().Match(line);
            if (match.Success)
            {
                if (currentRelease != null)
                {
                    currentRelease.ReleaseNotes = currentNotes.ToString().Trim();
                    releases.Add(currentRelease);
                }

                var tag = match.Groups["tag"].Value; // e.g. v0.7.0
                currentRelease = new ReleaseInfo
                {
                    Tag = tag,
                    HtmlUrl = new Uri(match.Groups["url"].Value, UriKind.RelativeOrAbsolute),
                    PublishedDate = DateTimeOffset.Parse(match.Groups["date"].Value, CultureInfo.InvariantCulture),
                    IsCurrent = IsCurrentVersion(tag)
                };
                currentNotes.Clear();
            }
            else if (currentRelease != null)
            {
                currentNotes.AppendLine(line);
            }
        }

        if (currentRelease != null)
        {
            currentRelease.ReleaseNotes = currentNotes.ToString().Trim();
            releases.Add(currentRelease);
        }

        return releases;
    }

    private async Task<IEnumerable<ReleaseInfo>> LoadRemoteVersionHistoryAsync(UpdateChannel channel, CancellationToken cancellationToken)
    {
        var releases = await _releaseSource.GetHistoryAsync(channel, cancellationToken);
        return releases.Select(release => new ReleaseInfo
        {
            Tag = release.Tag,
            PublishedDate = release.PublishedAt,
            HtmlUrl = release.ReleaseUri,
            ReleaseNotes = release.Notes,
            IsCurrent = IsCurrentVersion(release.Tag)
        });
    }

    private static bool IsCurrentVersion(string? tag)
    {
        return SemanticVersion.TryParse(tag?.TrimStart('v', 'V'), out var version) && version == RuntimeConstants.Version;
    }

    private void SelectFirstReleaseInfo()
    {
        SelectedReleaseInfo = ReleaseInfos.Count > 0 ? ReleaseInfos[0] : null;
    }

    private void HandleSoftwareUpdaterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(ISoftwareUpdater.CurrentOperation) or nameof(ISoftwareUpdater.ReadyUpdate))) return;

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            OnPropertyChanged(nameof(IsUpdateInProgress));
            OnPropertyChanged(nameof(HasUpdateProgress));
            OnPropertyChanged(nameof(UpdateProgress));
            UpdateProjectedAction();
        });
    }

    private void SetRefreshFailureAction()
    {
        var readyUpdate = SoftwareUpdater.ReadyUpdate;
        SetResolvedAction(
            readyUpdate is not null && readyUpdate.Version > RuntimeConstants.Version ? UpdatePageAction.InstallFallback : UpdatePageAction.Retry,
            readyUpdate);
    }

    private void SetResolvedAction(UpdatePageAction action, SoftwareUpdateMetadata? target)
    {
        _resolvedAction = action;
        _resolvedTarget = target;
        UpdateProjectedAction();
    }

    private void UpdateProjectedAction()
    {
        OnPropertyChanged(nameof(UpdateAction));
        OnPropertyChanged(nameof(UpdateTarget));
        OnPropertyChanged(nameof(IsUpdateButtonVisible));
        OnPropertyChanged(nameof(IsUpdateButtonEnabled));
        OnPropertyChanged(nameof(CanCancelUpdate));
        OnPropertyChanged(nameof(UpdateButtonContentKey));
        OnPropertyChanged(nameof(UpdateButtonToolTipKey));
        OnPropertyChanged(nameof(UpdateButtonIcon));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PerformUpdateAsync(CancellationToken cancellationToken)
    {
        if (UpdateAction == UpdatePageAction.Cancel)
        {
            SoftwareUpdater.CancelCurrentOperation();
            return;
        }

        if (UpdateAction == UpdatePageAction.Retry)
        {
            await RefreshAsync(cancellationToken);
            return;
        }

        var target = UpdateTarget;
        if (!IsUpdateButtonEnabled || target is null || !SoftwareUpdater.CanInstallInApp)
        {
            return;
        }

        try
        {
            await SoftwareUpdater.PerformUpdateAsync(target, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to perform update.");
            ToastManager.Error(LocaleKey.Common_Error.I18N(), ex.GetFriendlyMessage());
        }
    }
}
