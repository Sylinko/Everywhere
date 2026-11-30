using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Xaml.Interactivity;

namespace Everywhere.Interactions;

/// <summary>
/// Stops pointer press/release and button click events from bubbling past the attached control
/// so interactive controls nested inside a clickable card do not trigger the enclosing action.
/// </summary>
public sealed class StopInteractionBubblingBehavior : Behavior<Control>
{
    public static readonly StyledProperty<bool> StopOnSelfProperty =
        AvaloniaProperty.Register<StopInteractionBubblingBehavior, bool>(nameof(StopOnSelf), true);

    public bool StopOnSelf
    {
        get => GetValue(StopOnSelfProperty);
        set => SetValue(StopOnSelfProperty, value);
    }

    private IDisposable? _subscription;

    /// <summary>
    /// Attaches bubbling guards on <paramref name="control"/> and returns a disposable that removes them.
    /// </summary>
    public static IDisposable Attach(Control control, bool stopOnSelf = true)
    {
        EventHandler<PointerPressedEventArgs> onPressed = (_, e) => StopIfEligible(control, e, stopOnSelf);
        EventHandler<PointerReleasedEventArgs> onReleased = (_, e) => StopIfEligible(control, e, stopOnSelf);
        EventHandler<RoutedEventArgs> onClick = (_, e) => StopIfEligible(control, e, stopOnSelf);

        control.AddHandler(InputElement.PointerPressedEvent, onPressed, RoutingStrategies.Bubble, handledEventsToo: false);
        control.AddHandler(InputElement.PointerReleasedEvent, onReleased, RoutingStrategies.Bubble, handledEventsToo: false);
        control.AddHandler(Button.ClickEvent, onClick, RoutingStrategies.Bubble, handledEventsToo: false);

        return new DisposableAction(() =>
        {
            control.RemoveHandler(InputElement.PointerPressedEvent, onPressed);
            control.RemoveHandler(InputElement.PointerReleasedEvent, onReleased);
            control.RemoveHandler(Button.ClickEvent, onClick);
        });
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        if (AssociatedObject is { } control)
        {
            _subscription = Attach(control, StopOnSelf);
        }
    }

    protected override void OnDetaching()
    {
        _subscription?.Dispose();
        _subscription = null;
        base.OnDetaching();
    }

    private static void StopIfEligible(Control host, RoutedEventArgs e, bool stopOnSelf)
    {
        if (stopOnSelf || !ReferenceEquals(e.Source, host))
        {
            e.Handled = true;
        }
    }

    private sealed class DisposableAction(System.Action dispose) : IDisposable
    {
        private System.Action? _dispose = dispose;

        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
