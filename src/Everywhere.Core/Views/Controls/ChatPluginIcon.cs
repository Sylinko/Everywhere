using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Everywhere.Chat.Plugins;
using KubaiIcons.Avalonia;
using LiveMarkdown.Avalonia;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Renders a chat plugin icon using its <see cref="BeautifulIcon"/> specification (encoded in-memory image payload,
/// asynchronous image URI/data URL, or <see cref="KubaiLayeredIconKind"/>) with fallback to a <see cref="TablerIconKind"/>.
/// Low-resolution raster bitmaps are automatically rendered as a bottom-right corner badge over the fallback icon.
/// </summary>
public sealed class ChatPluginIcon : ContentControl
{
    internal const int HighResolutionRasterIconThreshold = 48;
    public static readonly StyledProperty<TablerIconKind?> IconProperty =
        AvaloniaProperty.Register<ChatPluginIcon, TablerIconKind?>(nameof(Icon));

    public static readonly StyledProperty<ChatPluginBeautifulIcon?> BeautifulIconProperty =
        AvaloniaProperty.Register<ChatPluginIcon, ChatPluginBeautifulIcon?>(nameof(BeautifulIcon));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<ChatPluginIcon, double>(nameof(Size), 24d);

    public static readonly StyledProperty<bool> IsEngagedProperty =
        AvaloniaProperty.Register<ChatPluginIcon, bool>(nameof(IsEngaged));

    public TablerIconKind? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public ChatPluginBeautifulIcon? BeautifulIcon
    {
        get => GetValue(BeautifulIconProperty);
        set => SetValue(BeautifulIconProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public bool IsEngaged
    {
        get => GetValue(IsEngagedProperty);
        set => SetValue(IsEngagedProperty, value);
    }

    private IDisposable? _ownedDecodedResource;
    private bool _isDecodedResourceDetached;

    static ChatPluginIcon()
    {
        IconProperty.Changed.AddClassHandler<ChatPluginIcon>(static (sender, _) => sender.RebuildContent());
        BeautifulIconProperty.Changed.AddClassHandler<ChatPluginIcon>(static (sender, _) => sender.RebuildContent());
        SizeProperty.Changed.AddClassHandler<ChatPluginIcon>(static (sender, _) => sender.UpdateSize());
        IsEngagedProperty.Changed.AddClassHandler<ChatPluginIcon>(static (sender, e) => sender.UpdateEngaged(e.GetNewValue<bool>()));
    }

    public ChatPluginIcon()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        UpdateSize();
        RebuildContent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (!_isDecodedResourceDetached)
        {
            return;
        }

        _isDecodedResourceDetached = false;
        RebuildContent();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        if (_ownedDecodedResource is not { } ownedResource)
        {
            return;
        }

        _ownedDecodedResource = null;
        _isDecodedResourceDetached = true;
        // Detach visual image references before disposing the underlying native Skia/Bitmap resource.
        Content = null;
        ownedResource.Dispose();
    }

    private void UpdateSize()
    {
        var size = Size;
        Width = size;
        Height = size;

        switch (Content)
        {
            case Panel:
                RebuildContent();
                break;
            case KubaiLayeredIcon layeredIcon:
                layeredIcon.Size = size;
                break;
            case TablerIcon tablerIcon:
                tablerIcon.Size = size;
                break;
        }
    }

    private void UpdateEngaged(bool isEngaged)
    {
        if (Content is KubaiLayeredIcon layeredIcon)
        {
            layeredIcon.IsEngaged = isEngaged;
        }
    }

    private static bool IsLowResolutionRasterImage(IImage? image) =>
        image is Bitmap bitmap &&
        Math.Min(bitmap.PixelSize.Width, bitmap.PixelSize.Height) < HighResolutionRasterIconThreshold;

    private void RebuildContent()
    {
        var previousOwnedResource = _ownedDecodedResource;
        _ownedDecodedResource = null;
        _isDecodedResourceDetached = false;
        if (previousOwnedResource is not null)
        {
            // Detach visual image references before disposing the underlying native Skia/Bitmap resource.
            Content = null;
            previousOwnedResource.Dispose();
        }

        var size = Size;
        Content = BeautifulIcon switch
        {
            ChatPluginBeautifulIcon.EncodedImage { Data.IsEmpty: false } encoded =>
                CreateEncodedImageHost(encoded, size),
            ChatPluginBeautifulIcon.AsyncImageSource { Source: { Length: > 0 } source } when !string.IsNullOrWhiteSpace(source) =>
                CreateImageHost(Icon ?? TablerIconKind.Hammer, size, initialImage: null, asyncSource: source),
            ChatPluginBeautifulIcon.KubaiLayered layered => new KubaiLayeredIcon
            {
                Kind = layered.Kind,
                AccentColor = layered.AccentColor,
                ColorVariant = layered.ColorVariant,
                Size = size,
                IsEngaged = IsEngaged,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            _ => new TablerIcon
            {
                Kind = Icon ?? TablerIconKind.Hammer,
                Size = size,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private Panel CreateEncodedImageHost(ChatPluginBeautifulIcon.EncodedImage encoded, double size)
    {
        if (!PluginIconImageLoader.TryDecodeEncodedImage(encoded.Data, encoded.Format, out var image, out var ownedResource))
        {
            return CreateImageHost(Icon ?? TablerIconKind.Hammer, size, initialImage: null, asyncSource: null);
        }

        _ownedDecodedResource = ownedResource;
        return CreateImageHost(Icon ?? TablerIconKind.Hammer, size, initialImage: image, asyncSource: null);
    }

    private static Panel CreateImageHost(TablerIconKind fallbackKind, double size, IImage? initialImage, string? asyncSource)
    {
        var fallbackIcon = new TablerIcon
        {
            Kind = fallbackKind,
            Size = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var fullImage = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badgeOuterSize = Math.Max(13d, Math.Round(size * 0.5));
        var badgeImageSize = Math.Max(10d, badgeOuterSize - 2d);
        var badgeImage = new Image
        {
            Width = badgeImageSize,
            Height = badgeImageSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var badgeBorder = new Border
        {
            Width = badgeOuterSize,
            Height = badgeOuterSize,
            Padding = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(Math.Max(3d, Math.Round(badgeOuterSize * 0.25))),
            ClipToBounds = true,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("CardBackgroundColor"),
            Child = badgeImage
        };

        void ApplyResolvedImage(IImage? resolved)
        {
            if (resolved is null)
            {
                fallbackIcon.Size = size;
                fallbackIcon.IsVisible = true;
                fullImage.IsVisible = false;
                badgeBorder.IsVisible = false;
                badgeImage.Source = null;
                return;
            }

            if (IsLowResolutionRasterImage(resolved))
            {
                fallbackIcon.Size = Math.Max(14d, Math.Round(size * 0.88));
                fallbackIcon.IsVisible = true;
                fullImage.IsVisible = false;
                badgeImage.Source = resolved;
                badgeBorder.IsVisible = true;
                return;
            }

            fallbackIcon.IsVisible = false;
            badgeBorder.IsVisible = false;
            badgeImage.Source = null;
            fullImage.IsVisible = true;
        }

        if (initialImage is not null)
        {
            fullImage.Source = initialImage;
            ApplyResolvedImage(initialImage);
        }
        else if (asyncSource is not null)
        {
            AsyncImageLoader.SetHandlers(fullImage, PluginIconImageLoader.Handlers);
            AsyncImageLoader.SetDecoders(fullImage, PluginIconImageLoader.Decoders);
            AsyncImageLoader.SetSizeToContent(fullImage, SizeToContent.Manual);
            AsyncImageLoader.SetSource(fullImage, asyncSource);
            fullImage.PropertyChanged += (_, e) =>
            {
                if (e.Property == Image.SourceProperty)
                {
                    ApplyResolvedImage(fullImage.Source);
                }
            };
            ApplyResolvedImage(fullImage.Source);
        }
        else
        {
            ApplyResolvedImage(null);
        }

        return new Panel
        {
            Width = size,
            Height = size,
            Children = { fallbackIcon, fullImage, badgeBorder }
        };
    }
}
