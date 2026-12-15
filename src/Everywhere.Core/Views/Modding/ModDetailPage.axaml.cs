using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Everywhere.Views.Modding;

/// <summary>
/// Displays the unified in-page mod detail shell across loading, failed, and loaded detail states,
/// including lifecycle actions and lazily mounted mod settings.
/// </summary>
public sealed partial class ModDetailPage : UserControl
{
    /// <summary>
    /// Defines the <see cref="ActiveSettingsControl"/> direct property.
    /// </summary>
    public static readonly DirectProperty<ModDetailPage, Control?> ActiveSettingsControlProperty =
        AvaloniaProperty.RegisterDirect<ModDetailPage, Control?>(
            nameof(ActiveSettingsControl),
            owner => owner.ActiveSettingsControl);

    /// <summary>
    /// Gets the backing page ViewModel coordinating lifecycle commands, detail states, and repository navigation.
    /// </summary>
    public ModPageViewModel ViewModel { get; }

    /// <summary>
    /// Gets the lazily created settings control mounted while the Settings tab is active.
    /// </summary>
    public Control? ActiveSettingsControl
    {
        get;
        private set => SetAndRaise(ActiveSettingsControlProperty, ref field, value);
    }

    private ModPageViewModel.LoadedModDetailState? _attachedLoadedState;
    private ModPageViewModel.ModItemPresentation? _attachedMod;
    private bool _isAttached;

    /// <summary>
    /// Initializes a new <see cref="ModDetailPage"/> bound to <paramref name="viewModel"/>.
    /// </summary>
    public ModDetailPage(ModPageViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _isAttached = true;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        AttachDetailSubscriptions();
        SyncSettingsControl();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        DetachDetailSubscriptions();
        ActiveSettingsControl = null;

        base.OnDetachedFromVisualTree(e);
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ModPageViewModel.ActiveDetail)) return;

        AttachDetailSubscriptions();
        SyncSettingsControl();
    }

    private void HandleSourceOptionButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Visual visual && visual.FindAncestorOfType<Popup>() is { } popup)
        {
            popup.Close();
        }
    }

    private void AttachDetailSubscriptions()
    {
        var nextState = ViewModel.ActiveDetail as ModPageViewModel.LoadedModDetailState;
        if (!ReferenceEquals(_attachedLoadedState, nextState))
        {
            if (_attachedLoadedState is not null)
            {
                _attachedLoadedState.PropertyChanged -= HandleStatePropertyChanged;
            }

            _attachedLoadedState = nextState;
            if (_attachedLoadedState is not null)
            {
                _attachedLoadedState.PropertyChanged += HandleStatePropertyChanged;
            }
        }

        AttachModSubscription(_attachedLoadedState?.Mod);
    }

    private void AttachModSubscription(ModPageViewModel.ModItemPresentation? nextMod)
    {
        if (ReferenceEquals(_attachedMod, nextMod)) return;

        if (_attachedMod is not null)
        {
            _attachedMod.PropertyChanged -= HandleModPropertyChanged;
        }

        _attachedMod = nextMod;
        if (_attachedMod is not null)
        {
            _attachedMod.PropertyChanged += HandleModPropertyChanged;
        }
    }

    private void DetachDetailSubscriptions()
    {
        if (_attachedLoadedState is not null)
        {
            _attachedLoadedState.PropertyChanged -= HandleStatePropertyChanged;
            _attachedLoadedState = null;
        }

        AttachModSubscription(null);
    }

    private void HandleStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ModPageViewModel.LoadedModDetailState.SelectedTabIndex):
                SyncSettingsControl();
                return;
            case nameof(ModPageViewModel.LoadedModDetailState.Mod):
            {
                AttachModSubscription(_attachedLoadedState?.Mod);
                if (_attachedLoadedState is { Mod.HasSettings: false, SelectedTabIndex: not 0 })
                {
                    _attachedLoadedState.SelectedTabIndex = 0;
                }

                SyncSettingsControl();
                break;
            }
        }
    }

    private void HandleModPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModPageViewModel.ModItemPresentation.HasSettings) or nameof(ModPageViewModel.ModItemPresentation.IsInstalled))
        {
            if (_attachedLoadedState is { Mod.HasSettings: false, SelectedTabIndex: not 0 })
            {
                _attachedLoadedState.SelectedTabIndex = 0;
            }

            SyncSettingsControl();
        }
    }

    private void SyncSettingsControl()
    {
        Dispatcher.UIThread.VerifyAccess();

        Control? nextControl = null;
        if (_isAttached && _attachedLoadedState is { SelectedTabIndex: 1, Mod: { IsInstalled: true, HasSettings: true } mod })
        {
            nextControl = ViewModel.SettingsRegistry.CreateView(mod.Id);
        }

        if (ReferenceEquals(ActiveSettingsControl, nextControl)) return;

        // Clear any previous control first so Avalonia detaches it cleanly before mounting the replacement.
        if (ActiveSettingsControl is not null)
        {
            ActiveSettingsControl = null;
        }

        ActiveSettingsControl = nextControl;
    }
}
