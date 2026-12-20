using System.Buffers;
using System.Globalization;
using System.Text;
using Markdig;
using Markdig.Extensions.AutoLinks;
using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax.Inlines;

namespace Everywhere.Extensions;

/// <summary>
/// Pipeline extension helpers for CJK-aware bare URL autolinking.
/// </summary>
public static class CjkAutoLinkPipelineExtensions
{
    /// <summary>
    /// Replaces Markdig's default <see cref="AutoLinkParser"/> with a parser that accepts
    /// CJK and fullwidth punctuation, CJK text, and supplementary CJK or emoji boundaries
    /// while preserving valid CJK IRI path segments.
    /// </summary>
    public static MarkdownPipelineBuilder UseCjkAutoLinks(
        this MarkdownPipelineBuilder pipeline,
        AutoLinkOptions? options = null)
    {
        pipeline.Extensions.ReplaceOrAdd<CjkAutoLinkExtension>(new CjkAutoLinkExtension(options));
        return pipeline;
    }
}

/// <summary>
/// Markdig extension that installs <see cref="CjkAutoLinkParser"/> in place of
/// the default <see cref="AutoLinkParser"/>.
/// </summary>
public sealed class CjkAutoLinkExtension(AutoLinkOptions? options = null) : IMarkdownExtension
{
    /// <summary>
    /// Gets the autolink options applied by the installed parser.
    /// </summary>
    public AutoLinkOptions Options { get; } = options ?? new AutoLinkOptions();

    /// <inheritdoc />
    public void Setup(MarkdownPipelineBuilder pipeline)
    {
        var index = pipeline.InlineParsers.FindIndex(static parser => parser is AutoLinkParser);
        var cjkParser = new CjkAutoLinkParser(Options);
        if (index >= 0)
        {
            pipeline.InlineParsers[index] = cjkParser;
        }
        else
        {
            pipeline.InlineParsers.Insert(0, cjkParser);
        }
    }

    /// <inheritdoc />
    public void Setup(MarkdownPipeline pipeline, IMarkdownRenderer renderer)
    {
    }
}

/// <summary>
/// Inline parser for bare URLs that supports CJK and fullwidth leading/trailing boundaries
/// without enumerating tens of thousands of characters in <see cref="AutoLinkOptions.ValidPreviousCharacters"/>.
/// </summary>
/// <remarks>
/// Inherits from <see cref="AutoLinkParser"/> so Markdig's <c>Contains&lt;AutoLinkParser&gt;()</c>
/// recognizes it regardless of whether <c>UseCjkAutoLinks()</c> is registered before or after
/// <c>UseAdvancedExtensions()</c>.
/// </remarks>
public sealed class CjkAutoLinkParser : AutoLinkParser
{
    private readonly SearchValues<char> _validPreviousCharacters;

    /// <summary>
    /// Initializes a new instance of the <see cref="CjkAutoLinkParser"/> class.
    /// </summary>
    public CjkAutoLinkParser(AutoLinkOptions options) : base(options)
    {
        _validPreviousCharacters = SearchValues.Create(options.ValidPreviousCharacters);
    }

    /// <inheritdoc />
    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        var span = slice.AsSpan();
        if (!HasSupportedSchemePrefix(span))
        {
            return false;
        }

        if (!IsValidPreviousCharacter(slice))
        {
            return false;
        }

        Span<char> pendingEmphasis = stackalloc char[32];
        var pendingEmphasisLength = 0;
        if (!IsAutoLinkValidInCurrentContext(processor, pendingEmphasis, ref pendingEmphasisLength))
        {
            return false;
        }

        var openingChar = slice.CurrentChar;
        var stopOffset = FindAutoLinkStopOffset(span, openingChar);
        if (stopOffset == 0)
        {
            return false;
        }

        var startPosition = slice.Start;
        var parseSlice = stopOffset > 0
            ? new StringSlice(slice.Text, startPosition, startPosition + stopOffset - 1)
            : slice;

        if (!LinkHelper.TryParseUrl(ref parseSlice, out var link, out _, isAutoLink: true))
        {
            return false;
        }

        // Remove trailing characters that match currently open emphasis delimiters.
        if (pendingEmphasisLength > 0)
        {
            var activeDelimiters = pendingEmphasis[..pendingEmphasisLength];
            for (var i = link.Length - 1; i >= 0; i--)
            {
                if (activeDelimiters.Contains(link[i]))
                {
                    parseSlice.Start--;
                }
                else
                {
                    if (i < link.Length - 1)
                    {
                        link = link[..(i + 1)];
                    }

                    break;
                }

                if (i == 0)
                {
                    link = string.Empty;
                }
            }
        }

        if (link.Length == 0)
        {
            return false;
        }

        var domainOffset = 0;
        switch (openingChar)
        {
            case 'h':
                if (string.Equals(link, "http://", StringComparison.Ordinal) ||
                    string.Equals(link, "https://", StringComparison.Ordinal))
                {
                    return false;
                }

                domainOffset = link.Length > 4 && link[4] == 's' ? 8 : 7;
                break;

            case 'w':
                domainOffset = 4;
                break;

            case 'f':
                if (string.Equals(link, "ftp://", StringComparison.Ordinal))
                {
                    return false;
                }

                domainOffset = 6;
                break;

            case 't':
                if (link.Length <= 4)
                {
                    return false;
                }

                break;

            case 'm':
                var atIndex = link.IndexOf('@');
                if (atIndex == -1 || atIndex == 7)
                {
                    return false;
                }

                domainOffset = atIndex + 1;
                break;
        }

        if (openingChar != 't' && !LinkHelper.IsValidDomain(link, domainOffset, Options.AllowDomainWithoutPeriod))
        {
            return false;
        }

        var inline = new LinkInline
        {
            Span =
            {
                Start = processor.GetSourcePosition(startPosition, out var line, out var column),
            },
            Line = line,
            Column = column,
            Url = openingChar == 'w' ? (Options.UseHttpsForWWWLinks ? "https://" : "http://") + link : link,
            IsClosed = true,
            IsAutoLink = true,
        };

        var skipFromBeginning = openingChar switch
        {
            'm' => 7,
            't' => 4,
            _ => 0
        };

        inline.Span.End = inline.Span.Start + link.Length - 1;
        inline.UrlSpan = inline.Span;
        inline.AppendChild(
            new LiteralInline
            {
                Span = inline.Span,
                Line = line,
                Column = column,
                Content = new StringSlice(slice.Text, startPosition + skipFromBeginning, startPosition + link.Length - 1),
                IsClosed = true
            });

        if (Options.OpenInNewWindow)
        {
            inline.GetAttributes().AddPropertyIfNotExist("target", "_blank");
        }

        slice.Start = parseSlice.Start;
        processor.Inline = inline;
        return true;
    }

    private static bool HasSupportedSchemePrefix(ReadOnlySpan<char> span) =>
        span.StartsWith("https://", StringComparison.Ordinal) ||
        span.StartsWith("http://", StringComparison.Ordinal) ||
        span.StartsWith("www.", StringComparison.Ordinal) ||
        span.StartsWith("ftp://", StringComparison.Ordinal) ||
        span.StartsWith("mailto:", StringComparison.Ordinal) ||
        span.StartsWith("tel:", StringComparison.Ordinal);

    private bool IsValidPreviousCharacter(in StringSlice slice)
    {
        var previousChar = slice.PeekCharExtra(-1);
        if (previousChar.IsWhiteSpaceOrZero() || _validPreviousCharacters.Contains(previousChar))
        {
            return true;
        }

        if (IsLeadingNonAsciiBoundary(previousChar))
        {
            return true;
        }

        if (char.IsLowSurrogate(previousChar))
        {
            var highSurrogate = slice.PeekCharExtra(-2);
            if (Rune.TryCreate(highSurrogate, previousChar, out var rune))
            {
                return IsCjkSupplementaryRune(rune) || rune.Value >= 0x1F000;
            }
        }

        return false;
    }

    private static bool IsAutoLinkValidInCurrentContext(
        InlineProcessor processor,
        Span<char> pendingEmphasis,
        ref int pendingEmphasisLength)
    {
        var currentInline = processor.Inline;
        var countBrackets = 0;
        while (currentInline is not null)
        {
            if (currentInline is LinkDelimiterInline { IsActive: true } linkDelimiterInline)
            {
                if (linkDelimiterInline.Type == DelimiterType.Open)
                {
                    countBrackets++;
                }
                else if (linkDelimiterInline.Type == DelimiterType.Close)
                {
                    countBrackets--;
                }
            }
            else if (currentInline is EmphasisDelimiterInline emphasisDelimiter)
            {
                if (pendingEmphasisLength < pendingEmphasis.Length &&
                    !pendingEmphasis[..pendingEmphasisLength].Contains(emphasisDelimiter.DelimiterChar))
                {
                    pendingEmphasis[pendingEmphasisLength++] = emphasisDelimiter.DelimiterChar;
                }
            }

            currentInline = currentInline.Parent;
        }

        return countBrackets <= 0 && !IsInsideHtmlLink(processor);
    }

    private static bool IsInsideHtmlLink(InlineProcessor processor)
    {
        var currentInline = processor.Inline;
        while (currentInline is not null)
        {
            if (currentInline is HtmlInline htmlInline)
            {
                if (htmlInline.Tag.StartsWith("</a", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (htmlInline.Tag.StartsWith("<a", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            currentInline = currentInline.PreviousSibling ?? currentInline.Parent;
        }

        return false;
    }

    private static int FindAutoLinkStopOffset(ReadOnlySpan<char> span, char openingChar)
    {
        var authorityStart = openingChar switch
        {
            'h' => span[4] == 's' ? 8 : 7,
            'w' => 4,
            'f' => 6,
            'm' => 7,
            't' => 4,
            _ => 0
        };

        var isInAuthority = openingChar != 't';
        var hasAsciiInCurrentHostLabel = false;

        for (var i = authorityStart; i < span.Length; i++)
        {
            var c = span[i];
            if (c == '\0' || c.IsSpaceOrTab() || c.IsControl() || c == '<')
            {
                return -1;
            }

            if (char.IsWhiteSpace(c) || IsTrailingNonAsciiBoundaryPunctuation(c))
            {
                return i;
            }

            if (openingChar == 't')
            {
                if (IsCjkLetter(c))
                {
                    return i;
                }

                if (char.IsHighSurrogate(c) && i + 1 < span.Length && Rune.TryCreate(c, span[i + 1], out var telRune))
                {
                    if (IsCjkSupplementaryRune(telRune) || telRune.Value >= 0x1F000)
                    {
                        return i;
                    }

                    i++;
                }

                continue;
            }

            if (isInAuthority)
            {
                if (c is '/' or '?' or '#')
                {
                    isInAuthority = false;
                    continue;
                }

                if (c == '.')
                {
                    hasAsciiInCurrentHostLabel = false;
                    continue;
                }

                if (char.IsAsciiLetterOrDigit(c))
                {
                    hasAsciiInCurrentHostLabel = true;
                    continue;
                }

                if (hasAsciiInCurrentHostLabel && IsCjkLetter(c))
                {
                    return i;
                }

                if (char.IsHighSurrogate(c) && i + 1 < span.Length && Rune.TryCreate(c, span[i + 1], out var rune))
                {
                    if (hasAsciiInCurrentHostLabel && (IsCjkSupplementaryRune(rune) || rune.Value >= 0x1F000))
                    {
                        return i;
                    }

                    i++;
                }

                continue;
            }

            // Inside path, query, or fragment (P1 policy): keep valid CJK IRI letters intact
            // and stop only on whitespace or trailing non-ASCII boundary punctuation above.
            if (char.IsHighSurrogate(c) && i + 1 < span.Length)
            {
                i++;
            }
        }

        return -1;
    }

    private static bool IsLeadingNonAsciiBoundary(char c) =>
        c >= '\u0080' &&
        (char.IsPunctuation(c) ||
            IsFullwidthBoundarySymbol(c) ||
            IsCjkLetter(c) ||
            CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.OtherSymbol);

    private static bool IsTrailingNonAsciiBoundaryPunctuation(char c) =>
        c >= '\u0080' &&
        c is not ('\u00B7' or '\u30FB') &&
        (char.IsPunctuation(c) || IsFullwidthBoundarySymbol(c));

    private static bool IsFullwidthBoundarySymbol(char c) =>
        c is '\uFF5E' or '\uFF1C' or '\uFF1E' or '\uFF0B' or '\uFF1D' or '\uFF3C' or '\uFF5C' or '\uFF40' or '\uFF3E';

    private static bool IsCjkLetter(char c) =>
        c is
            // CJK Unified Ideographs Extension A, Unified Ideographs, and Compatibility Ideographs
            (>= '\u3400' and <= '\u4DBF') or
            (>= '\u4E00' and <= '\u9FFF') or
            (>= '\uF900' and <= '\uFAFF') or
            // Ideographic iteration/closing/zero marks (々, 〆, 〇)
            '\u3005' or '\u3006' or '\u3007' or
            // Japanese Hiragana, Katakana (excluding middle dot ・ U+30FB), Katakana Phonetic Extensions, Halfwidth Katakana
            (>= '\u3040' and <= '\u309F') or
            (>= '\u30A0' and <= '\u30FA') or
            (>= '\u30FC' and <= '\u30FF') or
            (>= '\u31F0' and <= '\u31FF') or
            (>= '\uFF66' and <= '\uFF9F') or
            // Korean Hangul Jamo, Compatibility Jamo, Jamo Extended-A/B, and Syllables
            (>= '\u1100' and <= '\u11FF') or
            (>= '\u3130' and <= '\u318F') or
            (>= '\uA960' and <= '\uA97F') or
            (>= '\uAC00' and <= '\uD7AF') or
            (>= '\uD7B0' and <= '\uD7FF') or
            // Bopomofo and Bopomofo Extended
            (>= '\u3100' and <= '\u312F') or
            (>= '\u31A0' and <= '\u31BF');

    private static bool IsCjkSupplementaryRune(Rune rune) =>
        rune.Value is (>= 0x20000 and <= 0x3FFFF) or (>= 0x2F800 and <= 0x2FA1F);
}