using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Rendering;

namespace Everywhere.Views;

/// <summary>
/// Describes part of an uncommitted preview. Keep its visual length stable while it is in
/// a composition; the editor requests fresh text runs whenever it formats the line.
/// </summary>
public abstract class CompositionRun
{
    /// <summary>
    /// Gets the positive number of visual columns occupied by this run.
    /// </summary>
    public abstract int VisualLength { get; }

    /// <summary>
    /// Creates a run starting at the requested column within this segment. The formatter can
    /// restart partway through a segment when wrapping. Return at least one position and no
    /// more than the remaining length. The properties are a private copy of the editor style.
    /// </summary>
    public abstract TextRun CreateTextRun(int relativeOffset, VisualLineElementTextRunProperties properties);
}

/// <summary>
/// Text styled against the editor's current font and brushes each time the line is formatted.
/// </summary>
public sealed class CompositionTextRun : CompositionRun
{
    /// <summary>
    /// Gets the original text. Hard line breaks are displayed as spaces within the document line.
    /// </summary>
    public string Text { get; }

    /// <inheritdoc />
    public override int VisualLength => Text.Length;

    internal bool IsPlainPreview => _configure == ConfigurePreview;

    private readonly string _displayText;
    private readonly Action<VisualLineElementTextRunProperties>? _configure;

    /// <summary>
    /// Creates a text segment with optional per-layout styling.
    /// </summary>
    public CompositionTextRun(string text, Action<VisualLineElementTextRunProperties>? configure = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        Text = text;
        _displayText = text.Replace('\r', ' ').Replace('\n', ' ');
        _configure = configure;
    }

    /// <inheritdoc />
    public override TextRun CreateTextRun(int relativeOffset, VisualLineElementTextRunProperties properties)
    {
        _configure?.Invoke(properties);
        return new TextCharacters(_displayText.AsMemory(relativeOffset), properties);
    }

    internal CompositionTextRun Slice(Range range) => new(Text[range], _configure);

    internal static CompositionTextRun CreatePreview(string text) => new(text, ConfigurePreview);

    private static void ConfigurePreview(VisualLineElementTextRunProperties properties)
    {
        properties.SetTextDecorations(TextDecorations.Underline);
        if (properties.ForegroundBrush is ISolidColorBrush solid)
        {
            properties.SetForegroundBrush(new ImmutableSolidColorBrush(solid.Color, solid.Opacity * 0.65));
        }
    }
}

/// <summary>
/// An embedded control centered on the surrounding text, just like the leading strategy badge.
/// </summary>
public sealed class CompositionControlRun(Control control) : CompositionRun
{
    /// <summary>
    /// Gets the control hosted by the editor for the lifetime of the visual line.
    /// </summary>
    public Control Control { get; } = control ?? throw new ArgumentNullException(nameof(control));

    /// <inheritdoc />
    public override int VisualLength => 1;

    /// <inheritdoc />
    public override TextRun CreateTextRun(int relativeOffset, VisualLineElementTextRunProperties properties)
    {
        // The control survives reflow, but each inline run belongs to one specific visual line.
        return new CenteredInlineObjectRun(1, properties, Control);
    }
}
