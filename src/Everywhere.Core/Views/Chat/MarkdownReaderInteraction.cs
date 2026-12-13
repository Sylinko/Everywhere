using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using LiveMarkdown.Avalonia;
using Serilog;
using Tabler.Avalonia;

namespace Everywhere.Views;

/// <summary>
/// Connects inline Markdown expand/open actions and element-specific context menus in Everywhere chat surfaces to <see cref="ViewerWindow"/>.
/// </summary>
public static class MarkdownReaderInteraction
{
    private static readonly KeyGesture DefaultSelectAllGesture = new(Key.A, KeyModifiers.Control);

    /// <summary>
    /// Registers global class handlers on <see cref="MarkdownRenderer"/> once for the application lifetime.
    /// </summary>
    public static void Initialize()
    {
        MarkdownTable.ExpandRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleTableExpandRequested);
        MarkdownMermaid.ExpandRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleMermaidExpandRequested);
        MarkdownImage.ExpandRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleImageExpandRequested);
        MathPresenter.ExpandRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleMathExpandRequested);
        CodeBlock.SyntaxHighlightRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleCodeBlockSyntaxHighlightRequested);
        MarkdownMermaid.BuildRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleMermaidBuildRequested);
        Control.ContextRequestedEvent.AddClassHandler<MarkdownRenderer>(HandleContextRequested);
    }

    private static void HandleContextRequested(MarkdownRenderer sender, ContextRequestedEventArgs args)
    {
        if (args.Handled)
        {
            return;
        }

        var target = FindContextTarget(sender, args.Source as Visual);
        if (target is null)
        {
            return;
        }

        var flyout = CreateContextFlyout(sender, target);
        if (flyout is null)
        {
            return;
        }

        args.Handled = true;
        var showAtPointer = args.TryGetPosition(null, out _);
        flyout.ShowAt(target, showAtPointer);
    }

    internal static Control? FindContextTarget(MarkdownRenderer renderer, Visual? source)
    {
        for (var current = source; current is not null && !ReferenceEquals(current, renderer); current = current.GetVisualParent())
        {
            if (current is MarkdownImage or MathPresenter or MarkdownMermaid or MarkdownTable or CodeBlock)
            {
                return (Control)current;
            }
        }

        return null;
    }

    internal static MenuFlyout? CreateContextFlyout(MarkdownRenderer renderer, Control target)
    {
        var items = new List<object>();
        var topLevel = TopLevel.GetTopLevel(renderer);

        switch (target)
        {
            case MarkdownImage image:
                PopulateImageMenuItems(items, renderer, topLevel, image);
                break;
            case MathPresenter math:
                PopulateMathMenuItems(items, renderer, topLevel, math);
                break;
            case MarkdownMermaid mermaid:
                PopulateMermaidMenuItems(items, renderer, topLevel, mermaid);
                break;
            case MarkdownTable table:
                PopulateTableMenuItems(items, renderer, topLevel, table);
                break;
            case CodeBlock codeBlock:
                PopulateCodeBlockMenuItems(items, renderer, topLevel, codeBlock);
                break;
            default:
                return null;
        }

        if (items.Count == 0)
        {
            return null;
        }

        var flyout = new MenuFlyout
        {
            Placement = PlacementMode.Pointer
        };
        foreach (var item in items)
        {
            flyout.Items.Add(item);
        }

        return flyout;
    }

    private static void PopulateMathMenuItems(
        List<object> items,
        MarkdownRenderer renderer,
        TopLevel? topLevel,
        MathPresenter math)
    {
        AddSelectionCopyIfAvailable(items, renderer);

        var source = math.Source;
        if (!string.IsNullOrEmpty(source))
        {
            AddSeparatorIfNeeded(items);
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownMath_CopySource_Tip.I18N(),
                TablerIconKind.Copy,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, source))));

            if (math.IsRendered)
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownMath_Expand_Tip.I18N(),
                    TablerIconKind.ArrowsMaximize,
                    new RelayCommand(() => ViewerWindow.ShowMath(topLevel as Window, source))));
            }
        }

        AddSelectAll(items, renderer);
    }

    private static void PopulateMermaidMenuItems(
        List<object> items,
        MarkdownRenderer renderer,
        TopLevel? topLevel,
        MarkdownMermaid mermaid)
    {
        AddSelectionCopyIfAvailable(items, renderer);

        var addedPrimary = false;
        if (!mermaid.HasError)
        {
            AddSeparatorIfNeeded(items);
            addedPrimary = true;
            if (mermaid.IsSourceVisible)
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownMermaid_ViewDiagram.I18N(),
                    TablerIconKind.Sitemap,
                    new RelayCommand(() => mermaid.IsSourceVisible = false)));
            }
            else
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownMermaid_ViewSource.I18N(),
                    TablerIconKind.Code,
                    new RelayCommand(() => mermaid.IsSourceVisible = true)));
            }
        }

        var source = mermaid.Source;
        if (!string.IsNullOrEmpty(source))
        {
            if (!addedPrimary)
            {
                AddSeparatorIfNeeded(items);
            }

            items.Add(CreateMenuItem(
                LocaleKey.MarkdownMermaid_CopySource_Tip.I18N(),
                TablerIconKind.Copy,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, source))));

            if (mermaid.IsDiagramReady)
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownMermaid_Expand_Tip.I18N(),
                    TablerIconKind.ArrowsMaximize,
                    new RelayCommand(() => ViewerWindow.ShowMermaid(
                        topLevel as Window,
                        source,
                        mermaid.DiagramTypeName,
                        mermaid.Diagram.Document))));
            }
        }

        if (mermaid.IsSourceVisible || mermaid.HasError)
        {
            AddSelectAll(items, renderer);
        }
    }

    private static void PopulateTableMenuItems(
        List<object> items,
        MarkdownRenderer renderer,
        TopLevel? topLevel,
        MarkdownTable table)
    {
        var isReaderSurface = renderer.Classes.Contains("ReaderSurface");
        AddSelectionCopyIfAvailable(items, renderer);

        var addedSection = false;
        var source = table.Source;
        if (!string.IsNullOrEmpty(source))
        {
            AddSeparatorIfNeeded(items);
            addedSection = true;
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownTable_CopyMarkdown_Tip.I18N(),
                TablerIconKind.Copy,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, source))));
        }

        if (table.CanUseStackedLayout && !isReaderSurface)
        {
            if (!addedSection)
            {
                AddSeparatorIfNeeded(items);
                addedSection = true;
            }

            if (table.EffectiveLayoutMode == MarkdownTableLayoutMode.Table)
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownTable_ViewAsRows_Tip.I18N(),
                    TablerIconKind.LayoutList,
                    new RelayCommand(() => table.SetCurrentValue(MarkdownTable.LayoutModeProperty, MarkdownTableLayoutMode.Stacked))));
            }
            else
            {
                items.Add(CreateMenuItem(
                    LocaleKey.MarkdownTable_ViewAsMatrix_Tip.I18N(),
                    TablerIconKind.Table,
                    new RelayCommand(() => table.SetCurrentValue(MarkdownTable.LayoutModeProperty, MarkdownTableLayoutMode.Table))));
            }
        }

        if (!isReaderSurface && !string.IsNullOrEmpty(source))
        {
            if (!addedSection)
            {
                AddSeparatorIfNeeded(items);
            }

            items.Add(CreateMenuItem(
                LocaleKey.MarkdownTable_Expand_Tip.I18N(),
                TablerIconKind.ArrowsMaximize,
                new RelayCommand(() => ViewerWindow.ShowTable(topLevel as Window, source))));
        }

        AddSelectAll(items, renderer);
    }

    private static void PopulateImageMenuItems(
        List<object> items,
        MarkdownRenderer renderer,
        TopLevel? topLevel,
        MarkdownImage image)
    {
        var allowLocalFile = renderer is not BetterMarkdownRenderer { AllowLocalLinks: false };
        var localFilePath = allowLocalFile ? ViewerWindow.ResolveLocalFilePath(image.Source) : null;
        var bitmap = image.Image.Source as Bitmap;
        var isLoaded = image.LoadState == AsyncImageLoadState.Loaded;
        var hasCopyableAddress = !string.IsNullOrWhiteSpace(image.Source) &&
            !image.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        if (isLoaded)
        {
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownImage_Expand_Tip.I18N(),
                TablerIconKind.ArrowsMaximize,
                new RelayCommand(() => ViewerWindow.ShowImage(topLevel as Window, image.Image.Source, image.Source, image.AltText))));
        }

        if (isLoaded && bitmap is not null)
        {
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownImage_CopyImage.I18N(),
                TablerIconKind.Photo,
                new AsyncRelayCommand(() => ViewerWindow.CopyImageAsync(topLevel, bitmap))));
        }

        if (localFilePath is not null)
        {
            items.Add(CreateMenuItem(
                LocaleKey.ChatLink_CopyPath.I18N(),
                TablerIconKind.Copy,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, localFilePath))));
        }
        else if (hasCopyableAddress)
        {
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownImage_CopyAddress.I18N(),
                TablerIconKind.Link,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, image.Source))));
        }

        if (localFilePath is not null || (isLoaded && bitmap is not null))
        {
            AddSeparatorIfNeeded(items);
            if (localFilePath is not null)
            {
                items.Add(CreateMenuItem(
                    LocaleKey.ChatLink_Reveal.I18N(),
                    TablerIconKind.FolderOpen,
                    new RelayCommand(() => ViewerWindow.RevealFile(topLevel, localFilePath))));
            }

            items.Add(CreateMenuItem(
                LocaleKey.ChatLink_SaveAs.I18N(),
                TablerIconKind.DeviceFloppy,
                new AsyncRelayCommand(() => ViewerWindow.SaveImageAsAsync(
                    topLevel,
                    localFilePath,
                    bitmap,
                    ViewerWindow.ResolveImageDisplayName(image.Source, localFilePath, image.AltText)))));
        }

        if (!string.IsNullOrWhiteSpace(image.Source) && image.LoadState != AsyncImageLoadState.Loading)
        {
            AddSeparatorIfNeeded(items);
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownImage_Reload.I18N(),
                TablerIconKind.Refresh,
                new RelayCommand(() => ReloadImage(image))));
        }
    }

    private static void PopulateCodeBlockMenuItems(
        List<object> items,
        MarkdownRenderer renderer,
        TopLevel? topLevel,
        CodeBlock codeBlock)
    {
        AddSelectionCopyIfAvailable(items, renderer);

        var code = codeBlock.Code;
        if (!string.IsNullOrEmpty(code))
        {
            AddSeparatorIfNeeded(items);
            items.Add(CreateMenuItem(
                LocaleKey.MarkdownCodeBlock_CopyCode_Tip.I18N(),
                TablerIconKind.Copy,
                new AsyncRelayCommand(() => ViewerWindow.CopyTextAsync(topLevel, code))));
        }

        AddSelectAll(items, renderer);
    }

    private static void ReloadImage(MarkdownImage image)
    {
        // LiveMarkdown.Avalonia 3.1.0 does not expose MarkdownImage.Reload();
        // resetting AsyncImageLoader.Source restarts loading and can switch to image.Reload() once bumped to 3.2.0.
        var source = image.Source;
        AsyncImageLoader.SetSource(image.Image, null);
        AsyncImageLoader.SetSource(image.Image, source);
    }

    private static void AddSelectionCopyIfAvailable(List<object> items, MarkdownRenderer renderer)
    {
        if (!renderer.CanCopy)
        {
            return;
        }

        items.Add(CreateMenuItem(
            LocaleKey.Common_Copy.I18N(),
            TablerIconKind.Copy,
            new RelayCommand(renderer.Copy),
            renderer.CopyGesture));
    }

    private static void AddSelectAll(List<object> items, MarkdownRenderer renderer)
    {
        AddSeparatorIfNeeded(items);
        items.Add(CreateMenuItem(
            LocaleKey.Common_SelectAll.I18N(),
            TablerIconKind.TextScan2,
            new RelayCommand(renderer.SelectAll),
            GetSelectAllGesture(renderer)));
    }

    private static KeyGesture GetSelectAllGesture(MarkdownRenderer renderer) =>
        (renderer.GetPlatformSettings() ?? Application.Current?.PlatformSettings)?
        .HotkeyConfiguration.SelectAll.FirstOrDefault() ?? DefaultSelectAllGesture;

    private static void AddSeparatorIfNeeded(List<object> items)
    {
        if (items.Count > 0 && items[^1] is not Separator)
        {
            items.Add(new Separator());
        }
    }

    private static MenuItem CreateMenuItem(
        string header,
        TablerIconKind icon,
        ICommand command,
        KeyGesture? inputGesture = null) => new()
    {
        Header = header,
        Icon = new TablerIcon { Kind = icon, Size = 16 },
        Command = command,
        InputGesture = inputGesture
    };

    private static void HandleCodeBlockSyntaxHighlightRequested(MarkdownRenderer sender, SyntaxHighlightRequestedEventArgs args)
    {
        if (args.Handled || args.IsWarm)
        {
            return;
        }

        args.Handled = true;
        Task.Run(
                () =>
                {
                    args.Prepare();
                    args.Complete();
                },
                args.CancellationToken)
            .Detach(Log.Logger.ToExceptionHandler());
    }

    private static void HandleMermaidBuildRequested(MarkdownRenderer sender, MermaidBuildRequestedEventArgs args)
    {
        if (args.Handled)
        {
            return;
        }

        args.Handled = true;
        Task.Run(() => args.Complete(args.Build()), args.CancellationToken).Detach(Log.Logger.ToExceptionHandler());
    }

    private static void HandleTableExpandRequested(MarkdownRenderer sender, RoutedEventArgs args)
    {
        if (args.Handled || args.Source is not MarkdownTable { Source: { Length: > 0 } source })
        {
            return;
        }

        args.Handled = true;
        ViewerWindow.ShowTable(TopLevel.GetTopLevel(sender) as Window, source);
    }

    private static void HandleMermaidExpandRequested(MarkdownRenderer sender, RoutedEventArgs args)
    {
        if (args.Handled || args.Source is not MarkdownMermaid { IsDiagramReady: true, Source: { Length: > 0 } source } mermaid)
        {
            return;
        }

        args.Handled = true;
        ViewerWindow.ShowMermaid(
            TopLevel.GetTopLevel(sender) as Window,
            source,
            mermaid.DiagramTypeName,
            mermaid.Diagram.Document);
    }

    private static void HandleImageExpandRequested(MarkdownRenderer sender, RoutedEventArgs args)
    {
        if (args.Handled || args.Source is not MarkdownImage { IsLinked: false, LoadState: AsyncImageLoadState.Loaded } image)
        {
            return;
        }

        args.Handled = true;
        ViewerWindow.ShowImage(
            TopLevel.GetTopLevel(sender) as Window,
            image.Image.Source,
            image.Source,
            image.AltText);
    }

    private static void HandleMathExpandRequested(MarkdownRenderer sender, RoutedEventArgs args)
    {
        if (args.Handled || args.Source is not MathPresenter { IsRendered: true, Source: { Length: > 0 } source })
        {
            return;
        }

        args.Handled = true;
        ViewerWindow.ShowMath(TopLevel.GetTopLevel(sender) as Window, source);
    }
}