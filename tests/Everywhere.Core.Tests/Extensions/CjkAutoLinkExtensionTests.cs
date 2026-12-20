using Everywhere.Extensions;
using Everywhere.Views;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Everywhere.Core.Tests.Extensions;

[TestFixture]
public sealed class CjkAutoLinkExtensionTests
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseCjkAutoLinks()
        .Build();

    [TestCase("见：https://github.com/Sylinko/Everywhere/issues/570", "https://github.com/Sylinko/Everywhere/issues/570")]
    [TestCase("前句。https://example.com/a", "https://example.com/a")]
    [TestCase("列表，https://example.com/a", "https://example.com/a")]
    [TestCase("并列、https://example.com/a", "https://example.com/a")]
    [TestCase("说明）https://example.com/a", "https://example.com/a")]
    [TestCase("《书名》https://example.com/a", "https://example.com/a")]
    [TestCase("引述」https://example.com/a", "https://example.com/a")]
    [TestCase("引述』https://example.com/a", "https://example.com/a")]
    [TestCase("见（https://example.com/a", "https://example.com/a")]
    [TestCase("见《https://example.com/a", "https://example.com/a")]
    [TestCase("见「https://example.com/a", "https://example.com/a")]
    [TestCase("见『https://example.com/a", "https://example.com/a")]
    [TestCase("见【https://example.com/a", "https://example.com/a")]
    [TestCase("见“https://example.com/a", "https://example.com/a")]
    [TestCase("见‘https://example.com/a", "https://example.com/a")]
    [TestCase("见；https://example.com/a", "https://example.com/a")]
    [TestCase("看！https://example.com/a", "https://example.com/a")]
    [TestCase("看？https://example.com/a", "https://example.com/a")]
    [TestCase("说明—https://example.com/a", "https://example.com/a")]
    [TestCase("更多…https://example.com/a", "https://example.com/a")]
    [TestCase("范围～https://example.com/a", "https://example.com/a")]
    public void LeadingChinesePunctuation_WhenParsed_RecognizesAutoLink(string markdown, string expectedUrl)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedUrl));
        });
    }

    [TestCase("见：https://github.com/Sylinko/Everywhere/issues/570。", "https://github.com/Sylinko/Everywhere/issues/570", "https://github.com/Sylinko/Everywhere/issues/570")]
    [TestCase("见（https://github.com/Sylinko/Everywhere/issues/570）", "https://github.com/Sylinko/Everywhere/issues/570", "https://github.com/Sylinko/Everywhere/issues/570")]
    [TestCase("参考：https://example.com/a，后续中文", "https://example.com/a", "https://example.com/a")]
    [TestCase("见：https://github.com/Sylinko/Everywhere/issues/570（需要登录）", "https://github.com/Sylinko/Everywhere/issues/570", "https://github.com/Sylinko/Everywhere/issues/570")]
    [TestCase("见：https://example.com。", "https://example.com", "https://example.com")]
    [TestCase("见（https://example.com）", "https://example.com", "https://example.com")]
    [TestCase("见：www.example.com。", "http://www.example.com", "www.example.com")]
    [TestCase("见（https://example.com/a!）", "https://example.com/a", "https://example.com/a")]
    [TestCase("见：https://example.com\u3000后面", "https://example.com", "https://example.com")]
    [TestCase("见：https://example.com/a；下一个", "https://example.com/a", "https://example.com/a")]
    [TestCase("见「https://example.com/a」", "https://example.com/a", "https://example.com/a")]
    [TestCase("见『https://example.com/a』", "https://example.com/a", "https://example.com/a")]
    [TestCase("见《https://example.com/a》", "https://example.com/a", "https://example.com/a")]
    [TestCase("见【https://example.com/a】", "https://example.com/a", "https://example.com/a")]
    public void TrailingCjkPunctuationAndSpace_WhenParsed_TrimsBoundaryCleanly(
        string markdown,
        string expectedUrl,
        string expectedLiteral)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedLiteral));
        });
    }

    [TestCase("见https://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("詳情請見https://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("詳細はhttps://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("サイトhttps://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("참고https://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("访问www.example.com", "http://www.example.com", "www.example.com")]
    [TestCase("🔗https://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("👉https://example.com/a", "https://example.com/a", "https://example.com/a")]
    [TestCase("𠀀https://example.com/a", "https://example.com/a", "https://example.com/a")]
    public void LeadingCjkTextOrEmoji_WhenParsed_RecognizesAutoLink(
        string markdown,
        string expectedUrl,
        string expectedLiteral)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedLiteral));
        });
    }

    [Test]
    public void MultipleUrlsInChineseSentence_WhenParsed_RecognizesAllLinksSeparately()
    {
        const string markdown = "见：https://example.com/a，另外https://example.org/b。";
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].Url, Is.EqualTo("https://example.com/a"));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo("https://example.com/a"));
            Assert.That(links[1].Url, Is.EqualTo("https://example.org/b"));
            Assert.That(SliceSpan(markdown, links[1].Span), Is.EqualTo("https://example.org/b"));
        });
    }

    [TestCase("请访问https://example.com查看详情", "https://example.com", "https://example.com")]
    [TestCase("https://example.comを見てください", "https://example.com", "https://example.com")]
    [TestCase("https://example.com에서 확인하세요", "https://example.com", "https://example.com")]
    [TestCase("https://example.com:8080查看", "https://example.com:8080", "https://example.com:8080")]
    [TestCase("mailto:test@example.com联系我", "mailto:test@example.com", "mailto:test@example.com")]
    [TestCase("见：https://例子.测试。", "https://例子.测试", "https://例子.测试")]
    [TestCase("见：https://中文.com查看", "https://中文.com", "https://中文.com")]
    [TestCase("见：https://sub.中文.com。", "https://sub.中文.com", "https://sub.中文.com")]
    public void TrailingCjkTextAfterAuthority_WhenParsed_TruncatesAsciiHostAndPreservesIdn(
        string markdown,
        string expectedUrl,
        string expectedLiteral)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedLiteral));
        });
    }

    [TestCase("见：https://zh.wikipedia.org/wiki/人工智能。", "https://zh.wikipedia.org/wiki/人工智能")]
    [TestCase("见：https://zh.wikipedia.org/wiki/阿尔伯特·爱因斯坦。", "https://zh.wikipedia.org/wiki/阿尔伯特·爱因斯坦")]
    [TestCase("见：https://ja.wikipedia.org/wiki/スティーブ・ジョブズ、参考", "https://ja.wikipedia.org/wiki/スティーブ・ジョブズ")]
    [TestCase("见：https://ja.wikipedia.org/wiki/佐々木。", "https://ja.wikipedia.org/wiki/佐々木")]
    [TestCase("见：https://zh.wikipedia.org/wiki/苹果_(消歧义)。", "https://zh.wikipedia.org/wiki/苹果_(消歧义)")]
    [TestCase("见：https://example.com/path?q=中文&a=1，详见下文", "https://example.com/path?q=中文&a=1")]
    public void CjkIriPathAndQuery_WhenParsed_PreservesValidCharactersAndStopsAtPunctuation(
        string markdown,
        string expectedUrl)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedUrl));
        });
    }

    [TestCase("`见：https://example.com`")]
    [TestCase("```\n见：https://example.com\n```")]
    [TestCase("view-source:https://example.com")]
    [TestCase("git+https://github.com/Sylinko/Everywhere.git")]
    public void CodeAndDisallowedAsciiPrefixes_WhenParsed_ProduceNoLinks(string markdown)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Is.Empty);
    }

    [TestCase("[文字](https://example.com)", "https://example.com")]
    [TestCase("[说明：https://example.com](https://other.com)", "https://other.com")]
    public void ExplicitMarkdownLink_WhenParsed_DoesNotCreateNestedAutoLink(string markdown, string expectedUrl)
    {
        var links = ParseLinks(markdown);

        Assert.That(links, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(links[0].IsAutoLink, Is.False);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
        });
    }

    [Test]
    public void RawHtmlAnchor_WhenParsed_DoesNotCreateNestedAutoLink()
    {
        const string markdown = "<a href=\"https://a.com\">见：https://b.com</a>";

        var links = ParseLinks(markdown);

        Assert.That(links, Is.Empty);
    }

    [TestCase("**见：https://example.com**", "https://example.com")]
    [TestCase("**见：https://example.com。**", "https://example.com")]
    public void EmphasisWrappedChineseUrl_WhenParsed_PreservesEmphasisAndCleanUrl(
        string markdown,
        string expectedUrl)
    {
        var document = Markdown.Parse(markdown, Pipeline);
        var emphasis = document.Descendants<EmphasisInline>().ToList();
        var links = document.Descendants<LinkInline>().ToList();

        Assert.Multiple(() =>
        {
            Assert.That(emphasis, Has.Count.EqualTo(1));
            Assert.That(emphasis[0].DelimiterChar, Is.EqualTo('*'));
            Assert.That(emphasis[0].DelimiterCount, Is.EqualTo(2));
            Assert.That(links, Has.Count.EqualTo(1));
            Assert.That(links[0].Parent, Is.SameAs(emphasis[0]));
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo(expectedUrl));
            Assert.That(SliceSpan(markdown, links[0].Span), Is.EqualTo(expectedUrl));
        });
    }

    [Test]
    public void RegistrationOrder_BeforeOrAfterAdvancedExtensions_ProducesIdenticalResults()
    {
        var beforePipeline = new MarkdownPipelineBuilder()
            .UseCjkAutoLinks()
            .UseAdvancedExtensions()
            .Build();
        var afterPipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .UseCjkAutoLinks()
            .Build();

        const string markdown = "见：https://example.com/a，另外https://example.org。";
        var beforeUrls = ParseLinks(markdown, beforePipeline).Select(static link => link.Url).ToArray();
        var afterUrls = ParseLinks(markdown, afterPipeline).Select(static link => link.Url).ToArray();

        Assert.That(beforeUrls, Is.EqualTo(new[] { "https://example.com/a", "https://example.org" }));
        Assert.That(afterUrls, Is.EqualTo(beforeUrls));
    }

    [Test]
    public void RemoteSafePipeline_WhenParsed_RecognizesCjkAutoLinkAndDisablesHtml()
    {
        var pipeline = NotificationMarkdownRenderer.CreateRemoteSafePipeline();
        const string markdown = "见：https://example.com。<div>raw</div>";

        var document = Markdown.Parse(markdown, pipeline);
        var links = document.Descendants<LinkInline>().ToList();
        var htmlInlines = document.Descendants<HtmlInline>().ToList();
        var htmlBlocks = document.Descendants<HtmlBlock>().ToList();

        Assert.Multiple(() =>
        {
            Assert.That(links, Has.Count.EqualTo(1));
            Assert.That(links[0].IsAutoLink, Is.True);
            Assert.That(links[0].Url, Is.EqualTo("https://example.com"));
            Assert.That(htmlInlines, Is.Empty);
            Assert.That(htmlBlocks, Is.Empty);
        });
    }

    private static List<LinkInline> ParseLinks(string markdown, MarkdownPipeline? pipeline = null) =>
        Markdown.Parse(markdown, pipeline ?? Pipeline).Descendants<LinkInline>().ToList();

    private static string SliceSpan(string markdown, SourceSpan span) =>
        markdown[span.Start..(span.End + 1)];
}