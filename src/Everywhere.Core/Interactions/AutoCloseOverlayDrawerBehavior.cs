using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Avalonia.Xaml.Interactivity;
using ShadUI;

namespace Everywhere.Interactions;

/// <summary>
/// Automatically closes a <see cref="Drawer"/> when it is open in <see cref="DrawerDisplayMode.Overlay"/>
/// mode and the user clicks a marked action button.
/// </summary>
public sealed class AutoCloseOverlayDrawerBehavior : Behavior<Drawer>
{
    /// <summary>
    /// Defines the <see cref="CloseOnMarkedButtonClick"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> CloseOnMarkedButtonClickProperty =
        AvaloniaProperty.Register<AutoCloseOverlayDrawerBehavior, bool>(nameof(CloseOnMarkedButtonClick), true);

    /// <summary>
    /// Identifies the <c>ClosesDrawerOnClick</c> attached property used to opt a <see cref="Button"/>
    /// into closing an enclosing overlay drawer when clicked.
    /// </summary>
    public static readonly AttachedProperty<bool> ClosesDrawerOnClickProperty =
        AvaloniaProperty.RegisterAttached<AutoCloseOverlayDrawerBehavior, Button, bool>("ClosesDrawerOnClick");

    /// <summary>
    /// Gets or sets a value indicating whether clicking a descendant <see cref="Button"/>
    /// marked with <see cref="ClosesDrawerOnClickProperty"/> closes the overlay drawer.
    /// </summary>
    public bool CloseOnMarkedButtonClick
    {
        get => GetValue(CloseOnMarkedButtonClickProperty);
        set => SetValue(CloseOnMarkedButtonClickProperty, value);
    }

    /// <summary>
    /// Gets whether clicking <paramref name="button"/> closes an enclosing overlay drawer.
    /// </summary>
    public static bool GetClosesDrawerOnClick(Button button) => button.GetValue(ClosesDrawerOnClickProperty);

    /// <summary>
    /// Sets whether clicking <paramref name="button"/> closes an enclosing overlay drawer.
    /// </summary>
    public static void SetClosesDrawerOnClick(Button button, bool value) =>
        button.SetValue(ClosesDrawerOnClickProperty, value);

    /// <inheritdoc />
    protected override void OnAttached()
    {
        base.OnAttached();

        if (AssociatedObject is not { } drawer)
        {
            return;
        }

        drawer.AddHandler(Button.ClickEvent, HandleButtonClick, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <inheritdoc />
    protected override void OnDetaching()
    {
        if (AssociatedObject is { } drawer)
        {
            drawer.RemoveHandler(Button.ClickEvent, HandleButtonClick);
        }

        base.OnDetaching();
    }

    private void HandleButtonClick(object? sender, RoutedEventArgs e)
    {
        if (!CloseOnMarkedButtonClick ||
            e.Source is not Visual source ||
            source.FindAncestorOfType<Button>(includeSelf: true) is not { } button ||
            !GetClosesDrawerOnClick(button))
        {
            return;
        }

        CloseOverlayDrawerIfNeeded();
    }

    private void CloseOverlayDrawerIfNeeded()
    {
        if (!IsEnabled ||
            AssociatedObject is not { DisplayMode: DrawerDisplayMode.Overlay, IsOpened: true } drawer)
        {
            return;
        }

        drawer.SetCurrentValue(Drawer.IsOpenedProperty, false);
    }
}
