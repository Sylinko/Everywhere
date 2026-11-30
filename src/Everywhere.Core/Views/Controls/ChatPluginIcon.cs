using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Everywhere.Chat.Plugins;
using KubaiIcons.Avalonia;
using LiveMarkdown.Avalonia;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Renders a chat plugin icon using its <see cref="BeautifulIcon"/> specification (image URI/source or
/// <see cref="KubaiLayeredIconKind"/>) with fallback to a <see cref="TablerIconKind"/>.
/// </summary>
public sealed class ChatPluginIcon : ContentControl
{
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
            case Image image:
                image.Width = size;
                image.Height = size;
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

    private void RebuildContent()
    {
        var size = Size;
        Content = BeautifulIcon switch
        {
            ChatPluginBeautifulIcon.Image { Source: { Length: > 0 } source } when !string.IsNullOrWhiteSpace(source) => CreateImage(source, size),
            ChatPluginBeautifulIcon.BadgedImage { Source: { Length: > 0 } source } when !string.IsNullOrWhiteSpace(source) =>
                CreateBadgedIcon(Icon ?? TablerIconKind.Mcp, source, size),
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

    private static Panel CreateBadgedIcon(TablerIconKind baseIcon, string badgeSource, double size)
    {
        var baseVisual = new TablerIcon
        {
            Kind = baseIcon,
            Size = Math.Max(14d, Math.Round(size * 0.88)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badgeOuterSize = Math.Max(13d, Math.Round(size * 0.5));
        var badgeImageSize = Math.Max(10d, badgeOuterSize - 2d);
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
            Child = CreateImage(badgeSource, badgeImageSize)
        };

        return new Panel
        {
            Width = size,
            Height = size,
            Children = { baseVisual, badgeBorder }
        };
    }

    private static Image CreateImage(string source, double size)
    {
        var image = new Image
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        AsyncImageLoader.SetHandlers(image, PluginIconImageLoader.Handlers);
        AsyncImageLoader.SetDecoders(image, PluginIconImageLoader.Decoders);
        AsyncImageLoader.SetSizeToContent(image, SizeToContent.Manual);
        AsyncImageLoader.SetSource(image, source);
        return image;
    }
}
