using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Modding;
using Everywhere.Modding.Packaging;
using Everywhere.Views.Modding;
using Microsoft.Extensions.DependencyInjection;
using ShadUI;
using Tabler.Avalonia;

namespace Everywhere.Views.Pages;

/// <summary>
/// Hosts the sectioned mod marketplace list, in-page <see cref="ModDetailPage"/> navigation,
/// card action flyouts, drag-and-drop local import, and first-visit introduction dialog.
/// </summary>
public sealed partial class ModPage : ReactiveUserControl<ModPageViewModel>, IMainViewNavigationTopLevelItem
{
    /// <summary>
    /// Defines the <see cref="ActiveDetailView"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModPage, Control?> ActiveDetailViewProperty =
        AvaloniaProperty.RegisterDirect<ModPage, Control?>(
            nameof(ActiveDetailView),
            owner => owner.ActiveDetailView);

    /// <inheritdoc />
    public int Index => 4;

    /// <inheritdoc />
    public TablerIconKind Icon => TablerIconKind.Puzzle;

    /// <inheritdoc />
    public IDynamicLocaleKey TitleKey { get; } = new DynamicLocaleKey(LocaleKey.ModPage_Title);

    /// <summary>
    /// Gets the currently active in-page detail view, or <see langword="null"/> when showing the mod list.
    /// </summary>
    public Control? ActiveDetailView
    {
        get;
        private set => SetAndRaise(ActiveDetailViewProperty, ref field, value);
    }

    private readonly PersistentState? _persistentState;
    private readonly ModPageDragDropHandler _dragDropHandler;
    private FlyoutBase? _activeModActionFlyout;
    private IDisposable? _dragDropRegistration;
    private bool _isShowingIntroduction;
    private bool _isShowingDeepLinkAddSource;

    /// <summary>
    /// Initializes a new <see cref="ModPage"/> bound to <see cref="ModPageViewModel"/>.
    /// </summary>
    public ModPage(IServiceProvider serviceProvider) : base(serviceProvider, disposeOnUnloaded: false)
    {
        _persistentState = serviceProvider.GetService<PersistentState>();
        _dragDropHandler = new ModPageDragDropHandler(this);
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        SyncDetailViewFromRoute();

        Interlocked.Exchange(ref _dragDropRegistration, null)?.Dispose();
        _dragDropRegistration = DragDropManager.RegisterHandler(this, _dragDropHandler);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Interlocked.Exchange(ref _dragDropRegistration, null)?.Dispose();
        ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        UnmountDetailView();
        _activeModActionFlyout = null;

        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        RunOnLoadedPromptsAsync().Detach(IExceptionHandler.DangerouslyIgnoreAllException);
    }

    /// <inheritdoc />
    protected override void OnUnloaded(RoutedEventArgs e)
    {
        UnmountDetailView();
        base.OnUnloaded(e);
    }

    private void HandleModActionFlyoutOpened(object? sender, EventArgs e)
    {
        _activeModActionFlyout = sender as FlyoutBase;
    }

    private void HandleModActionFlyoutClosed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(_activeModActionFlyout, sender))
        {
            _activeModActionFlyout = null;
        }
    }

    private void HandleModActionFlyoutActionClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(HideActiveModActionFlyout);
    }

    private void HideActiveModActionFlyout() => _activeModActionFlyout?.Hide();

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModPageViewModel.ActiveDetailMod))
        {
            SyncDetailViewFromRoute();
        }
        else if (e.PropertyName == nameof(ModPageViewModel.PendingAddSourceDeepLink) && IsLoaded)
        {
            ShowPendingDeepLinkAddSourceIfNeededAsync().Detach(IExceptionHandler.DangerouslyIgnoreAllException);
        }
    }

    private void SyncDetailViewFromRoute()
    {
        var item = ViewModel.ActiveDetailMod;
        if (item is null)
        {
            UnmountDetailView();
            return;
        }

        MountDetailView(item);
    }

    private void MountDetailView(ModPageViewModel.ModItemPresentation item)
    {
        HideActiveModActionFlyout();
        if (ActiveDetailView is ModDetailPage current && ReferenceEquals(current.Mod, item)) return;

        ActiveDetailView = new ModDetailPage(ViewModel, item);
    }

    private void UnmountDetailView()
    {
        HideActiveModActionFlyout();
        ActiveDetailView = null;
    }

    private async Task RunOnLoadedPromptsAsync()
    {
        await ShowIntroductionIfNeededAsync();
        await ShowPendingDeepLinkAddSourceIfNeededAsync();
    }

    private async Task ShowIntroductionIfNeededAsync()
    {
        if (_isShowingIntroduction || _persistentState is not { HasShownModdingIntroduction: false })
        {
            return;
        }

        if (DialogManager.ResolveHost(TopLevel.GetTopLevel(this)) is not { } dialogHost)
        {
            return;
        }

        _isShowingIntroduction = true;
        try
        {
            var result = await dialogHost
                .CreateDialog(new ModdingIntroduction(), LocaleKey.ModPage_IntroductionDialog_Title.I18N())
                .WithPrimaryButton(LocaleKey.ModPage_IntroductionDialog_Confirm.I18N())
                .ShowAsync();
            if (result == DialogResult.Primary)
            {
                _persistentState.HasShownModdingIntroduction = true;
            }
        }
        finally
        {
            _isShowingIntroduction = false;
        }
    }

    private async Task ShowPendingDeepLinkAddSourceIfNeededAsync()
    {
        if (_isShowingIntroduction || _isShowingDeepLinkAddSource || !IsLoaded || ViewModel.PendingAddSourceDeepLink is null)
        {
            return;
        }

        if (DialogManager.ResolveHost(TopLevel.GetTopLevel(this)) is not { } dialogHost)
        {
            return;
        }

        _isShowingDeepLinkAddSource = true;
        try
        {
            while (IsLoaded && ViewModel.ConsumePendingAddSourceDeepLink() is { } request)
            {
                var initialMirrors = request.Mirrors is { Length: > 0 }
                    ? string.Join(", ", request.Mirrors)
                    : null;
                var isAdded = await ModSourcesDialog.ShowAddSourceDialogAsync(
                    ViewModel.ModManager,
                    dialogHost,
                    request.Url,
                    request.CustomId,
                    initialMirrors);
                if (isAdded)
                {
                    await ViewModel.RefreshAfterSourceMutationAsync();
                }
            }
        }
        finally
        {
            _isShowingDeepLinkAddSource = false;
        }
    }

    private sealed class ModPageDragDropHandler(ModPage page) : IDragDropHandler
    {
        public DragDropPreview? Evaluate(DragEventArgs e)
        {
            if (!page.ViewModel.CanMutateMods)
            {
                return null;
            }

            var items = CollectImportItems(e, out var isOverLimit);
            if (isOverLimit)
            {
                return new DragDropPreview(
                    DragDropEffects.None,
                    TablerIconKind.AlertTriangle,
                    LocaleKey.ModPage_DragDrop_TooManyItems.I18N().Format(ModManager.MaxLocalBatchImportCount));
            }

            if (items.Count == 0)
            {
                return null;
            }

            var message = items.Count == 1
                ? LocaleKey.ModPage_DragDrop_Overlay_Single.I18N()
                : LocaleKey.ModPage_DragDrop_Overlay_Multiple.I18N().Format(items.Count);
            return new DragDropPreview(DragDropEffects.Copy, TablerIconKind.FileImport, message);
        }

        public Task HandleDropAsync(DragEventArgs e, CancellationToken cancellationToken)
        {
            if (!page.ViewModel.CanMutateMods)
            {
                return Task.CompletedTask;
            }

            var items = CollectImportItems(e, out var isOverLimit);
            if (isOverLimit || items.Count == 0)
            {
                return Task.CompletedTask;
            }

            return page.ViewModel.ImportLocalBatchInteractiveAsync(items, cancellationToken);
        }

        private static List<ModLocalImportItem> CollectImportItems(DragEventArgs e, out bool isOverLimit)
        {
            isOverLimit = false;
            var items = new List<ModLocalImportItem>();
            if (!e.DataTransfer.Contains(DataFormat.File) || e.DataTransfer.TryGetFiles() is not { } storageItems)
            {
                return items;
            }

            foreach (var storageItem in storageItems)
            {
                if (storageItem.TryGetLocalPath() is not { Length: > 0 } localPath)
                {
                    continue;
                }

                ModLocalImportItem? candidate = null;
                if (localPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(localPath))
                {
                    candidate = new ModLocalImportItem(localPath, ModLocalImportKind.Zip);
                }
                else if (Directory.Exists(localPath) && File.Exists(Path.Combine(localPath, ModManifestFile.FileName)))
                {
                    candidate = new ModLocalImportItem(localPath, ModLocalImportKind.Directory);
                }

                if (candidate is null)
                {
                    continue;
                }

                items.Add(candidate);
                if (items.Count > ModManager.MaxLocalBatchImportCount)
                {
                    isOverLimit = true;
                    return items;
                }
            }

            return items;
        }
    }
}
