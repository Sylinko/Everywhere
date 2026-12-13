using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Everywhere.Core.I18N;
using Everywhere.I18N;
using Everywhere.Views;
using LiveMarkdown.Avalonia;
using RaTeX;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
public sealed class MarkdownReaderInteractionTests
{
    [AvaloniaTest]
    public void CreateContextFlyout_ForMathPresenter_IncludesCopyFormulaAndExpandWhenRendered()
    {
        var renderer = new BetterMarkdownRenderer();
        var math = new MathPresenter("MathBlock", RatexMode.Display);
        math.Update(@"\frac{a}{b}", isOpen: false);

        var flyout = MarkdownReaderInteraction.CreateContextFlyout(renderer, math);
        Assert.That(flyout, Is.Not.Null);
        if (flyout is null) return;

        var headers = GetMenuItemHeaders(flyout);
        Assert.That(headers, Does.Contain(LocaleKey.MarkdownMath_CopySource_Tip.I18N()));
        Assert.That(headers, Does.Contain(LocaleKey.MarkdownMath_Expand_Tip.I18N()));
        Assert.That(headers, Does.Contain(LocaleKey.Common_SelectAll.I18N()));
    }

    [AvaloniaTest]
    public void CreateContextFlyout_ForMarkdownMermaid_TogglesViewSourceAndViewDiagram()
    {
        var renderer = new BetterMarkdownRenderer();
        var mermaid = new MarkdownMermaid
        {
            Source = "flowchart LR\n  A --> B",
            IsOpen = false,
            IsSourceVisible = false
        };

        var diagramFlyout = MarkdownReaderInteraction.CreateContextFlyout(renderer, mermaid);
        Assert.That(diagramFlyout, Is.Not.Null);
        if (diagramFlyout is null) return;
        var diagramHeaders = GetMenuItemHeaders(diagramFlyout);
        Assert.That(diagramHeaders, Does.Contain(LocaleKey.MarkdownMermaid_ViewSource.I18N()));
        Assert.That(diagramHeaders, Does.Contain(LocaleKey.MarkdownMermaid_CopySource_Tip.I18N()));
        Assert.That(diagramHeaders, Does.Not.Contain(LocaleKey.Common_SelectAll.I18N()));

        mermaid.IsSourceVisible = true;
        var sourceFlyout = MarkdownReaderInteraction.CreateContextFlyout(renderer, mermaid);
        Assert.That(sourceFlyout, Is.Not.Null);
        if (sourceFlyout is null) return;
        var sourceHeaders = GetMenuItemHeaders(sourceFlyout);
        Assert.That(sourceHeaders, Does.Contain(LocaleKey.MarkdownMermaid_ViewDiagram.I18N()));
        Assert.That(sourceHeaders, Does.Contain(LocaleKey.MarkdownMermaid_CopySource_Tip.I18N()));
        Assert.That(sourceHeaders, Does.Contain(LocaleKey.Common_SelectAll.I18N()));
    }

    [AvaloniaTest]
    public void CreateContextFlyout_ForMarkdownTable_HidesExpandAndLayoutToggleOnReaderSurface()
    {
        var table = new MarkdownTable
        {
            LayoutMode = MarkdownTableLayoutMode.Table
        };
        table.UpdateMetadata(columnCount: 2, rowCount: 2, dataRowCount: 1, hasSpans: false, isNumericMatrix: false, source: "| A | B |\n| --- | --- |\n| 1 | 2 |");

        var chatRenderer = new BetterMarkdownRenderer();
        var chatFlyout = MarkdownReaderInteraction.CreateContextFlyout(chatRenderer, table);
        Assert.That(chatFlyout, Is.Not.Null);
        if (chatFlyout is null) return;
        var chatHeaders = GetMenuItemHeaders(chatFlyout);
        Assert.That(chatHeaders, Does.Contain(LocaleKey.MarkdownTable_CopyMarkdown_Tip.I18N()));
        Assert.That(chatHeaders, Does.Contain(LocaleKey.MarkdownTable_ViewAsRows_Tip.I18N()));
        Assert.That(chatHeaders, Does.Contain(LocaleKey.MarkdownTable_Expand_Tip.I18N()));

        var readerRenderer = new BetterMarkdownRenderer
        {
            Classes = { "ReaderSurface" }
        };
        var readerFlyout = MarkdownReaderInteraction.CreateContextFlyout(readerRenderer, table);
        Assert.That(readerFlyout, Is.Not.Null);
        if (readerFlyout is null) return;
        var readerHeaders = GetMenuItemHeaders(readerFlyout);
        Assert.That(readerHeaders, Does.Contain(LocaleKey.MarkdownTable_CopyMarkdown_Tip.I18N()));
        Assert.That(readerHeaders, Does.Not.Contain(LocaleKey.MarkdownTable_ViewAsRows_Tip.I18N()));
        Assert.That(readerHeaders, Does.Not.Contain(LocaleKey.MarkdownTable_Expand_Tip.I18N()));
    }

    [AvaloniaTest]
    public void CreateContextFlyout_ForMarkdownImage_RespectsAllowLocalLinksBoundary()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"ew-ctx-test-{Guid.NewGuid():N}.png");
        File.WriteAllBytes(tempFile, [1, 2, 3, 4]);
        MarkdownImage? image = null;
        try
        {
            image = new MarkdownImage
            {
                Source = tempFile
            };

            var localAllowedRenderer = new BetterMarkdownRenderer { AllowLocalLinks = true };
            var allowedFlyout = MarkdownReaderInteraction.CreateContextFlyout(localAllowedRenderer, image);
            Assert.That(allowedFlyout, Is.Not.Null);
            if (allowedFlyout is null) return;
            var allowedHeaders = GetMenuItemHeaders(allowedFlyout);
            Assert.That(allowedHeaders, Does.Contain(LocaleKey.ChatLink_CopyPath.I18N()));
            Assert.That(allowedHeaders, Does.Contain(LocaleKey.ChatLink_Reveal.I18N()));
            Assert.That(allowedHeaders, Does.Contain(LocaleKey.ChatLink_SaveAs.I18N()));

            var localDisallowedRenderer = new BetterMarkdownRenderer { AllowLocalLinks = false };
            var disallowedFlyout = MarkdownReaderInteraction.CreateContextFlyout(localDisallowedRenderer, image);
            Assert.That(disallowedFlyout, Is.Not.Null);
            if (disallowedFlyout is null) return;
            var disallowedHeaders = GetMenuItemHeaders(disallowedFlyout);
            Assert.That(disallowedHeaders, Does.Not.Contain(LocaleKey.ChatLink_Reveal.I18N()));
            Assert.That(disallowedHeaders, Does.Not.Contain(LocaleKey.ChatLink_SaveAs.I18N()));
            Assert.That(disallowedHeaders, Does.Contain(LocaleKey.MarkdownImage_CopyAddress.I18N()));
        }
        finally
        {
            if (image is not null)
            {
                image.Source = null;
            }

            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (IOException)
            {
                // AsyncImageLoader background read may still hold a transient handle on Windows.
            }
        }
    }

    [AvaloniaTest]
    public void CreateContextFlyout_ForCodeBlock_IncludesCopyCodeAndSelectAll()
    {
        var renderer = new BetterMarkdownRenderer();
        var codeBlock = new CodeBlock
        {
            Code = "Console.WriteLine(42);"
        };

        var flyout = MarkdownReaderInteraction.CreateContextFlyout(renderer, codeBlock);
        Assert.That(flyout, Is.Not.Null);
        if (flyout is null) return;

        var headers = GetMenuItemHeaders(flyout);
        Assert.That(headers, Does.Contain(LocaleKey.MarkdownCodeBlock_CopyCode_Tip.I18N()));
        Assert.That(headers, Does.Contain(LocaleKey.Common_SelectAll.I18N()));
    }

    private static List<string?> GetMenuItemHeaders(MenuFlyout flyout) =>
        flyout.Items.OfType<MenuItem>().Select(item => item.Header?.ToString()).ToList();
}
