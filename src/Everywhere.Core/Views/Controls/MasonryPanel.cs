using Avalonia.Controls;

namespace Everywhere.Views;

/// <summary>
/// A responsive multi-column waterfall (masonry) panel that keeps each item assigned to a fixed
/// column (<c>visibleIndex % columnCount</c>) so height changes inside one card (such as validation
/// messages or warnings) never shift other cards across columns.
/// </summary>
public sealed class MasonryPanel : Panel
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(MinColumnWidth), 360d);

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<MasonryPanel, int>(nameof(MaxColumns), 2);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(ColumnSpacing), 12d);

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(RowSpacing), 12d);

    public double MinColumnWidth
    {
        get => GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    static MasonryPanel()
    {
        AffectsMeasure<MasonryPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (columnCount, columnWidth, columnSpacing) = ResolveColumns(availableSize.Width);
        var columnHeights = new double[columnCount];
        var columnCounts = new int[columnCount];
        var childConstraint = new Size(columnWidth, double.PositiveInfinity);
        var rowSpacing = RowSpacing;
        var visibleIndex = 0;

        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;

            child.Measure(childConstraint);
            var col = visibleIndex % columnCount;
            visibleIndex++;

            if (columnCounts[col] > 0)
            {
                columnHeights[col] += rowSpacing;
            }

            columnHeights[col] += child.DesiredSize.Height;
            columnCounts[col]++;
        }

        var maxHeight = 0d;
        foreach (var height in columnHeights)
        {
            if (height > maxHeight) maxHeight = height;
        }

        var desiredWidth = double.IsInfinity(availableSize.Width)
            ? columnCount * columnWidth + Math.Max(0, columnCount - 1) * columnSpacing
            : availableSize.Width;

        return new Size(desiredWidth, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columnCount, columnWidth, columnSpacing) = ResolveColumns(finalSize.Width);
        var columnOffsets = new double[columnCount];
        var columnCounts = new int[columnCount];
        var rowSpacing = RowSpacing;
        var visibleIndex = 0;

        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;

            var col = visibleIndex % columnCount;
            visibleIndex++;

            if (columnCounts[col] > 0)
            {
                columnOffsets[col] += rowSpacing;
            }

            var x = col * (columnWidth + columnSpacing);
            var y = columnOffsets[col];
            var height = child.DesiredSize.Height;
            child.Arrange(new Rect(x, y, columnWidth, height));

            columnOffsets[col] += height;
            columnCounts[col]++;
        }

        return finalSize;
    }

    private (int ColumnCount, double ColumnWidth, double ColumnSpacing) ResolveColumns(double availableWidth)
    {
        var minColumnWidth = Math.Max(1d, MinColumnWidth);
        var maxColumns = Math.Max(1, MaxColumns);
        var columnSpacing = Math.Max(0d, ColumnSpacing);

        int columnCount;
        double columnWidth;
        if (double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            columnCount = maxColumns;
            columnWidth = minColumnWidth;
        }
        else
        {
            var rawColumns = (int)Math.Floor((availableWidth + columnSpacing) / (minColumnWidth + columnSpacing));
            columnCount = Math.Clamp(rawColumns, 1, maxColumns);
            columnWidth = Math.Max(0d, (availableWidth - Math.Max(0, columnCount - 1) * columnSpacing) / columnCount);
        }

        return (columnCount, columnWidth, columnSpacing);
    }
}
