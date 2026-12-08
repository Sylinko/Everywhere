using Avalonia.Controls;
using LiveMarkdown.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Preserves the viewport center point when the host resizes after the user has manually panned or zoomed.
/// </summary>
public sealed class CenteredPanAndZoom : PanAndZoom
{
    private Size _lastViewportSize;

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ContentProperty || change.Property == FitToViewportProperty)
        {
            _lastViewportSize = default;
        }
    }

    /// <inheritdoc />
    protected override Size ArrangeOverride(Size finalSize)
    {
        var previousScale = Scale;
        var previousOffset = Offset;
        var arranged = base.ArrangeOverride(finalSize);

        // When the base class preserved a user-controlled view across a resize, keep the
        // content point at the viewport center stationary instead of anchored to the top-left.
        if (_lastViewportSize is { Width: > 0, Height: > 0 } oldSize &&
            finalSize is { Width: > 0, Height: > 0 } &&
            oldSize != finalSize &&
            Content is Control { DesiredSize: { Width: > 0, Height: > 0 } } &&
            Scale.Equals(previousScale) &&
            Offset == previousOffset)
        {
            var delta = new Vector((finalSize.Width - oldSize.Width) / 2, (finalSize.Height - oldSize.Height) / 2);
            SetView(Scale, Offset + delta, markUserView: false);
        }

        _lastViewportSize = finalSize;
        return arranged;
    }
}
