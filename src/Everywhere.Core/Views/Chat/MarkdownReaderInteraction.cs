using Avalonia.Controls;
using Avalonia.Interactivity;
using LiveMarkdown.Avalonia;
using Serilog;

namespace Everywhere.Views;

/// <summary>
/// Connects inline Markdown expand/open actions in Everywhere chat surfaces to <see cref="ViewerWindow"/>.
/// </summary>
public static class MarkdownReaderInteraction
{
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
    }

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