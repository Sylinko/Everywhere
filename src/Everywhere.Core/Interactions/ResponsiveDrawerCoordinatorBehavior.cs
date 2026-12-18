using Avalonia.Controls;
using Avalonia.Xaml.Interactivity;
using ShadUI;

namespace Everywhere.Interactions;

/// <summary>
/// Coordinates two responsive <see cref="Drawer"/> instances inside a shared host container:
/// enforces mutual exclusion when both are in <see cref="DrawerDisplayMode.Overlay"/> mode,
/// deconflicts dual-open state when narrowing into compact overlay mode, and allocates shared
/// <see cref="Drawer.DrawerMaxWidth"/> budgets in <see cref="DrawerDisplayMode.Inline"/> mode
/// so the center content area always retains at least <see cref="MinContentWidth"/>.
/// </summary>
public sealed class ResponsiveDrawerCoordinatorBehavior : Behavior<Control>
{
    /// <summary>
    /// Defines the <see cref="PrimaryDrawer"/> property.
    /// </summary>
    public static readonly StyledProperty<Drawer?> PrimaryDrawerProperty =
        AvaloniaProperty.Register<ResponsiveDrawerCoordinatorBehavior, Drawer?>(nameof(PrimaryDrawer));

    /// <summary>
    /// Defines the <see cref="SecondaryDrawer"/> property.
    /// </summary>
    public static readonly StyledProperty<Drawer?> SecondaryDrawerProperty =
        AvaloniaProperty.Register<ResponsiveDrawerCoordinatorBehavior, Drawer?>(nameof(SecondaryDrawer));

    /// <summary>
    /// Defines the <see cref="MinContentWidth"/> property.
    /// </summary>
    public static readonly StyledProperty<double> MinContentWidthProperty =
        AvaloniaProperty.Register<ResponsiveDrawerCoordinatorBehavior, double>(nameof(MinContentWidth), 400d);

    /// <summary>
    /// Defines the <see cref="PrimaryHardMaxWidth"/> property.
    /// </summary>
    public static readonly StyledProperty<double> PrimaryHardMaxWidthProperty =
        AvaloniaProperty.Register<ResponsiveDrawerCoordinatorBehavior, double>(nameof(PrimaryHardMaxWidth), 450d);

    /// <summary>
    /// Defines the <see cref="SecondaryHardMaxWidth"/> property.
    /// </summary>
    public static readonly StyledProperty<double> SecondaryHardMaxWidthProperty =
        AvaloniaProperty.Register<ResponsiveDrawerCoordinatorBehavior, double>(nameof(SecondaryHardMaxWidth), 560d);

    private Control? _hookedHost;
    private Drawer? _hookedPrimary;
    private Drawer? _hookedSecondary;
    private bool _isReconciling;

    /// <summary>
    /// Gets or sets the primary drawer (kept open if both drawers enter <see cref="DrawerDisplayMode.Overlay"/> together).
    /// </summary>
    public Drawer? PrimaryDrawer
    {
        get => GetValue(PrimaryDrawerProperty);
        set => SetValue(PrimaryDrawerProperty, value);
    }

    /// <summary>
    /// Gets or sets the secondary drawer.
    /// </summary>
    public Drawer? SecondaryDrawer
    {
        get => GetValue(SecondaryDrawerProperty);
        set => SetValue(SecondaryDrawerProperty, value);
    }

    /// <summary>
    /// Gets or sets the minimum protected width (in device-independent pixels) reserved for center content.
    /// </summary>
    public double MinContentWidth
    {
        get => GetValue(MinContentWidthProperty);
        set => SetValue(MinContentWidthProperty, value);
    }

    /// <summary>
    /// Gets or sets the upper bound (in device-independent pixels) for <see cref="PrimaryDrawer"/>.
    /// </summary>
    public double PrimaryHardMaxWidth
    {
        get => GetValue(PrimaryHardMaxWidthProperty);
        set => SetValue(PrimaryHardMaxWidthProperty, value);
    }

    /// <summary>
    /// Gets or sets the upper bound (in device-independent pixels) for <see cref="SecondaryDrawer"/>.
    /// </summary>
    public double SecondaryHardMaxWidth
    {
        get => GetValue(SecondaryHardMaxWidthProperty);
        set => SetValue(SecondaryHardMaxWidthProperty, value);
    }

    /// <inheritdoc />
    protected override void OnAttached()
    {
        base.OnAttached();
        SyncHooks();
        Reconcile(changedDrawer: null, changedProperty: null);
    }

    /// <inheritdoc />
    protected override void OnDetaching()
    {
        DetachHooks();
        base.OnDetaching();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == PrimaryDrawerProperty || change.Property == SecondaryDrawerProperty)
        {
            if (AssociatedObject is not null)
            {
                SyncHooks();
                Reconcile(changedDrawer: null, changedProperty: null);
            }
        }
        else if (change.Property == MinContentWidthProperty ||
                 change.Property == PrimaryHardMaxWidthProperty ||
                 change.Property == SecondaryHardMaxWidthProperty ||
                 change.Property == IsEnabledProperty)
        {
            if (AssociatedObject is not null)
            {
                Reconcile(changedDrawer: null, changedProperty: null);
            }
        }
    }

    private void SyncHooks()
    {
        var host = AssociatedObject;
        if (!ReferenceEquals(_hookedHost, host))
        {
            if (_hookedHost is not null)
            {
                _hookedHost.PropertyChanged -= HandleHostPropertyChanged;
            }

            _hookedHost = host;
            if (_hookedHost is not null)
            {
                _hookedHost.PropertyChanged += HandleHostPropertyChanged;
            }
        }

        if (!ReferenceEquals(_hookedPrimary, PrimaryDrawer))
        {
            if (_hookedPrimary is not null)
            {
                _hookedPrimary.PropertyChanged -= HandleDrawerPropertyChanged;
            }

            _hookedPrimary = PrimaryDrawer;
            if (_hookedPrimary is not null)
            {
                _hookedPrimary.PropertyChanged += HandleDrawerPropertyChanged;
            }
        }

        if (!ReferenceEquals(_hookedSecondary, SecondaryDrawer))
        {
            if (_hookedSecondary is not null)
            {
                _hookedSecondary.PropertyChanged -= HandleDrawerPropertyChanged;
            }

            _hookedSecondary = SecondaryDrawer;
            if (_hookedSecondary is not null)
            {
                _hookedSecondary.PropertyChanged += HandleDrawerPropertyChanged;
            }
        }
    }

    private void DetachHooks()
    {
        if (_hookedHost is not null)
        {
            _hookedHost.PropertyChanged -= HandleHostPropertyChanged;
            _hookedHost = null;
        }

        if (_hookedPrimary is not null)
        {
            _hookedPrimary.PropertyChanged -= HandleDrawerPropertyChanged;
            _hookedPrimary = null;
        }

        if (_hookedSecondary is not null)
        {
            _hookedSecondary.PropertyChanged -= HandleDrawerPropertyChanged;
            _hookedSecondary = null;
        }
    }

    private void HandleHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty ||
            (sender is Window && e.Property == TopLevel.ClientSizeProperty))
        {
            Reconcile(changedDrawer: null, changedProperty: null);
        }
    }

    private void HandleDrawerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Drawer.IsOpenedProperty &&
            e.Property != Drawer.DisplayModeProperty &&
            e.Property != Drawer.DrawerWidthProperty &&
            e.Property != Drawer.DrawerMinWidthProperty)
        {
            return;
        }

        Reconcile(sender as Drawer, e.Property);
    }

    private void Reconcile(Drawer? changedDrawer, AvaloniaProperty? changedProperty)
    {
        if (!IsEnabled || AssociatedObject is not { } host || _isReconciling)
        {
            return;
        }

        _isReconciling = true;
        try
        {
            ReconcileOverlayExclusivity(changedDrawer, changedProperty);
            ReconcileInlineWidthBudgets(host);
        }
        finally
        {
            _isReconciling = false;
        }
    }

    private void ReconcileOverlayExclusivity(Drawer? changedDrawer, AvaloniaProperty? changedProperty)
    {
        if (PrimaryDrawer is not { } primary || SecondaryDrawer is not { } secondary)
        {
            return;
        }

        if (primary is not { IsOpened: true, DisplayMode: DrawerDisplayMode.Overlay } ||
            secondary is not { IsOpened: true, DisplayMode: DrawerDisplayMode.Overlay })
        {
            return;
        }

        // Opening one overlay closes the other; simultaneous transition into Overlay preserves PrimaryDrawer.
        if (changedProperty == Drawer.IsOpenedProperty && ReferenceEquals(changedDrawer, secondary))
        {
            primary.SetCurrentValue(Drawer.IsOpenedProperty, false);
        }
        else
        {
            secondary.SetCurrentValue(Drawer.IsOpenedProperty, false);
        }
    }

    private void ReconcileInlineWidthBudgets(Control host)
    {
        var hostWidth = GetHostWidth(host);
        if (!double.IsFinite(hostWidth) || hostWidth <= 0d)
        {
            return;
        }

        var primaryInlineSpan = GetInlineSpan(PrimaryDrawer, PrimaryHardMaxWidth);
        var secondaryInlineSpan = GetInlineSpan(SecondaryDrawer, SecondaryHardMaxWidth);

        if (PrimaryDrawer is { } primary)
        {
            var hardMax = Math.Max(primary.DrawerMinWidth, PrimaryHardMaxWidth);
            var targetMax = primary.DisplayMode == DrawerDisplayMode.Inline
                ? Math.Clamp(hostWidth - MinContentWidth - secondaryInlineSpan, primary.DrawerMinWidth, hardMax)
                : hardMax;

            if (Math.Abs(primary.DrawerMaxWidth - targetMax) > 0.1d)
            {
                primary.SetCurrentValue(Drawer.DrawerMaxWidthProperty, targetMax);
            }
        }

        if (SecondaryDrawer is { } secondary)
        {
            var hardMax = Math.Max(secondary.DrawerMinWidth, SecondaryHardMaxWidth);
            var targetMax = secondary.DisplayMode == DrawerDisplayMode.Inline
                ? Math.Clamp(hostWidth - MinContentWidth - primaryInlineSpan, secondary.DrawerMinWidth, hardMax)
                : hardMax;

            if (Math.Abs(secondary.DrawerMaxWidth - targetMax) > 0.1d)
            {
                secondary.SetCurrentValue(Drawer.DrawerMaxWidthProperty, targetMax);
            }
        }
    }

    private static double GetInlineSpan(Drawer? drawer, double hardMaxWidth)
    {
        if (drawer is not { DisplayMode: DrawerDisplayMode.Inline, IsOpened: true })
        {
            return 0d;
        }

        var max = Math.Max(drawer.DrawerMinWidth, hardMaxWidth);
        return Math.Clamp(drawer.DrawerWidth, drawer.DrawerMinWidth, max);
    }

    private static double GetHostWidth(Control host)
    {
        if (double.IsFinite(host.Bounds.Width) && host.Bounds.Width > 0d)
        {
            return host.Bounds.Width;
        }

        if (host is Window window)
        {
            if (double.IsFinite(window.ClientSize.Width) && window.ClientSize.Width > 0d)
            {
                return window.ClientSize.Width;
            }

            if (double.IsFinite(window.Width) && window.Width > 0d)
            {
                return window.Width;
            }
        }

        return host.Width;
    }
}
