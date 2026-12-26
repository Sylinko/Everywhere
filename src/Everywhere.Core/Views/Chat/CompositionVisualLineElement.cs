using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using LogicalDirection = AvaloniaEdit.Document.LogicalDirection;

namespace Everywhere.Views;

/// <summary>
/// Maps all runs at one composition anchor to a single zero-document-length element.
/// AvaloniaEdit does not ask the same generator for a second element at that offset.
/// </summary>
public class CompositionVisualLineElement : VisualLineElement
{
    /// <inheritdoc />
    public override bool HandlesLineBorders => true;

    /// <summary>
    /// Line transformers may split a single text preview. Ordinary wrapping works for all
    /// previews through partial requests to <see cref="CreateTextRun"/>.
    /// </summary>
    public override bool CanSplit => VisualLength > 1 && _runs is [CompositionTextRun];

    private readonly CompositionRun[] _runs;

    /// <summary>
    /// Creates a plain, underlined preview using the same style as dictation.
    /// </summary>
    public CompositionVisualLineElement(string text) : this([CompositionTextRun.CreatePreview(text)])
    {
    }

    internal CompositionVisualLineElement(CompositionRun[] runs) : base(runs.Sum(run => run.VisualLength), 0)
    {
        _runs = runs;
    }

    /// <inheritdoc />
    public override TextRun CreateTextRun(int startVisualColumn, ITextRunConstructionContext context)
    {
        var offset = startVisualColumn - VisualColumn;
        foreach (var run in _runs)
        {
            if (offset < run.VisualLength)
            {
                var result = run.CreateTextRun(offset, TextRunProperties.Clone());
                if (result.Length <= 0 || result.Length > run.VisualLength - offset)
                {
                    throw new InvalidOperationException("A composition run returned an invalid length for its segment.");
                }

                return result;
            }

            offset -= run.VisualLength;
        }

        throw new ArgumentOutOfRangeException(nameof(startVisualColumn));
    }

    /// <inheritdoc />
    public override int GetVisualColumn(int relativeTextOffset) => VisualColumn;

    /// <inheritdoc />
    public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction, CaretPositioningMode mode)
    {
        // All preview columns correspond to one insertion point, even across wrapped rows.
        if (direction == LogicalDirection.Forward)
        {
            return visualColumn < VisualColumn ? VisualColumn : -1;
        }

        return visualColumn > VisualColumn ? VisualColumn : -1;
    }

    /// <inheritdoc />
    public override void Split(int splitVisualColumn, IList<VisualLineElement> elements, int elementIndex)
    {
        if (_runs is not [CompositionTextRun text])
        {
            throw new NotSupportedException("Only a single text segment can be split by a line transformer.");
        }

        var splitIndex = splitVisualColumn - VisualColumn;
        if (splitIndex <= 0 || splitIndex >= VisualLength)
        {
            throw new ArgumentOutOfRangeException(nameof(splitVisualColumn));
        }

        var first = new CompositionVisualLineElement([text.Slice(..splitIndex)]);
        var second = new CompositionVisualLineElement([text.Slice(splitIndex..)]);
        SplitHelper(first, second, splitVisualColumn, RelativeTextOffset);
        elements[elementIndex] = first;
        elements.Insert(elementIndex + 1, second);
    }
}
