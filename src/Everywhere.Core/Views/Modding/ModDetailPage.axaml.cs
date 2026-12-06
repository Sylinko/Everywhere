using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Everywhere.Views.Modding;

/// <summary>
/// Displays full mod lifecycle actions, runtime notices, README documentation,
/// metadata/dependencies/resources, and lazily mounted mod settings inside an in-page detail view.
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
    /// Gets the backing page ViewModel coordinating lifecycle commands, README loading, and settings lookup.
    /// </summary>
    public ModPageViewModel ViewModel { get; }

    /// <summary>
    /// Gets the presentation model of the mod inspected by this view.
    /// </summary>
    public ModPageViewModel.ModItemPresentation Mod { get; }

    /// <summary>
    /// Gets the lazily created settings control mounted while the Settings tab is active.
    /// </summary>
    public Control? ActiveSettingsControl
    {
        get;
        private set => SetAndRaise(ActiveSettingsControlProperty, ref field, value);
    }

    private bool _isAttached;

    /// <summary>
    /// Initializes a new <see cref="ModDetailPage"/> for <paramref name="mod"/>.
    /// </summary>
    public ModDetailPage(ModPageViewModel viewModel, ModPageViewModel.ModItemPresentation mod)
    {
        ViewModel = viewModel;
        Mod = mod;
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        _isAttached = true;
        ViewModel.SelectedDetailTabIndex = 0;
        ViewModel.PropertyChanged += HandleViewModelPropertyChanged;
        Mod.PropertyChanged += HandleModPropertyChanged;
        SyncSettingsControl();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        ViewModel.PropertyChanged -= HandleViewModelPropertyChanged;
        Mod.PropertyChanged -= HandleModPropertyChanged;
        ActiveSettingsControl = null;

        base.OnDetachedFromVisualTree(e);
    }

    private void HandleViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModPageViewModel.SelectedDetailTabIndex))
        {
            SyncSettingsControl();
        }
    }

    private void HandleModPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ModPageViewModel.ModItemPresentation.HasSettings)
            or nameof(ModPageViewModel.ModItemPresentation.IsInstalled))
        {
            if (!Mod.HasSettings && ViewModel.SelectedDetailTabIndex != 0)
            {
                ViewModel.SelectedDetailTabIndex = 0;
            }

            SyncSettingsControl();
        }
    }

    private void SyncSettingsControl()
    {
        Dispatcher.UIThread.VerifyAccess();

        Control? nextControl = null;
        if (_isAttached && Mod is { IsInstalled: true, HasSettings: true } && ViewModel.SelectedDetailTabIndex == 1)
        {
            nextControl = ViewModel.SettingsRegistry.CreateView(Mod.Id);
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
