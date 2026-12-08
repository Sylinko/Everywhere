using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Xaml.Interactivity;
using Everywhere.Views;

namespace Everywhere.Interactions;

/// <summary>
/// A behavior that opens an image in a <see cref="ViewerWindow"/> when the associated button is clicked.
/// </summary>
public sealed class OpenImageViewerBehavior : Behavior<Button>
{
    public static readonly StyledProperty<IImage?> ImageProperty =
        AvaloniaProperty.Register<OpenImageViewerBehavior, IImage?>(nameof(Image));

    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<OpenImageViewerBehavior, string?>(nameof(Source));

    public static readonly StyledProperty<string?> AltTextProperty =
        AvaloniaProperty.Register<OpenImageViewerBehavior, string?>(nameof(AltText));

    public IImage? Image
    {
        get => GetValue(ImageProperty);
        set => SetValue(ImageProperty, value);
    }

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public string? AltText
    {
        get => GetValue(AltTextProperty);
        set => SetValue(AltTextProperty, value);
    }

    protected override void OnAttached()
    {
        base.OnAttached();
        AssociatedObject?.Click += OnClick;
    }

    protected override void OnDetaching()
    {
        base.OnDetaching();
        AssociatedObject?.Click -= OnClick;
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (AssociatedObject is not { } button) return;
        if (Image is null && string.IsNullOrWhiteSpace(Source)) return;

        // Re-load existing local files at full resolution rather than passing a thumbnail bitmap.
        var hasLocalFile = !string.IsNullOrWhiteSpace(Source) && File.Exists(Source);
        ViewerWindow.ShowImage(
            TopLevel.GetTopLevel(button) as Window,
            hasLocalFile ? null : Image,
            Source,
            AltText);
    }
}
