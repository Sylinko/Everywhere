using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Xaml.Interactivity;

namespace Everywhere.Interactions;

/// <summary>
/// Fades the trailing edge of a single-line <see cref="TextBlock"/> when its text overflows the available width,
/// clearing the opacity mask whenever the text fits to avoid unnecessary offscreen render layers.
/// </summary>
public sealed class TextEdgeFadeBehavior : Behavior<TextBlock>
{
    /// <summary>
    /// Defines the <see cref="FadeWidth"/> property.
    /// </summary>
    public static readonly StyledProperty<double> FadeWidthProperty =
        AvaloniaProperty.Register<TextEdgeFadeBehavior, double>(
            nameof(FadeWidth),
            24d,
            validate: value => double.IsFinite(value) && value >= 0d);

    /// <summary>
    /// Defines the <see cref="IsOverflowToolTipEnabled"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsOverflowToolTipEnabledProperty =
        AvaloniaProperty.Register<TextEdgeFadeBehavior, bool>(nameof(IsOverflowToolTipEnabled));

    /// <summary>
    /// Gets or sets the width, in device-independent pixels, of the trailing fade ramp.
    /// </summary>
    public double FadeWidth
    {
        get => GetValue(FadeWidthProperty);
        set => SetValue(FadeWidthProperty, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the full text is shown as a tooltip while overflowing.
    /// </summary>
    public bool IsOverflowToolTipEnabled
    {
        get => GetValue(IsOverflowToolTipEnabledProperty);
        set => SetValue(IsOverflowToolTipEnabledProperty, value);
    }

    private const double OverflowTolerance = 0.5d;
    private const double FadeFractionTolerance = 0.005d;

    private TextBlock? _attachedTextBlock;
    private bool _isAttachedToVisualTree;
    private bool _isMaskApplied;
    private bool _hasAppliedBackground;
    private bool _hasAppliedToolTip;
    private double _lastFadeFraction;
    private FlowDirection _lastFlowDirection;

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree()
    {
        base.OnAttachedToVisualTree();
        _isAttachedToVisualTree = true;
        Reconnect();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree()
    {
        _isAttachedToVisualTree = false;
        Disconnect();
        base.OnDetachedFromVisualTree();
    }

    /// <inheritdoc />
    protected override void OnDetaching()
    {
        _isAttachedToVisualTree = false;
        Disconnect();
        base.OnDetaching();
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsEnabledProperty)
        {
            Reconnect();
        }
        else if (change.Property == FadeWidthProperty || change.Property == IsOverflowToolTipEnabledProperty)
        {
            UpdateFade();
        }
    }

    private void Reconnect()
    {
        Disconnect();
        if (!_isAttachedToVisualTree || !IsEnabled || AssociatedObject is not { } textBlock)
        {
            return;
        }

        _attachedTextBlock = textBlock;
        textBlock.LayoutUpdated += HandleLayoutUpdated;
        textBlock.PropertyChanged += HandleTextBlockPropertyChanged;
        UpdateFade();
    }

    private void Disconnect()
    {
        if (_attachedTextBlock is not { } textBlock)
        {
            return;
        }

        textBlock.LayoutUpdated -= HandleLayoutUpdated;
        textBlock.PropertyChanged -= HandleTextBlockPropertyChanged;
        ClearFade(textBlock);
        _attachedTextBlock = null;
    }

    private void HandleLayoutUpdated(object? sender, EventArgs e)
    {
        UpdateFade();
    }

    private void HandleTextBlockPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == TextBlock.TextProperty ||
            change.Property == Visual.BoundsProperty ||
            change.Property == Visual.FlowDirectionProperty ||
            change.Property == TextBlock.PaddingProperty)
        {
            UpdateFade();
        }
    }

    private void UpdateFade()
    {
        if (_attachedTextBlock is not { } textBlock)
        {
            return;
        }

        var viewportWidth = textBlock.Bounds.Width - textBlock.Padding.Left - textBlock.Padding.Right;
        if (viewportWidth <= 0d || string.IsNullOrEmpty(textBlock.Text) || FadeWidth <= 0d)
        {
            ClearFade(textBlock);
            return;
        }

        var isOverflowing = textBlock.TextLayout.WidthIncludingTrailingWhitespace > viewportWidth + OverflowTolerance;
        if (!isOverflowing)
        {
            ClearFade(textBlock);
            return;
        }

        // Avalonia's ServerCompositionVisual passes _subTreeBounds to PushOpacityMask / SKCanvas.SaveLayer.
        // Without a background fill, _subTreeBounds shrinks to GlyphRunImpl.Bounds, which can clip the tops of
        // CJK glyphs and skew the horizontal fade gradient mapping.
        if (textBlock.Background is null)
        {
            textBlock.Background = Brushes.Transparent;
            _hasAppliedBackground = true;
        }

        var fadeFraction = Math.Clamp(FadeWidth / viewportWidth, 0d, 0.5d);
        var flowDirection = textBlock.FlowDirection;
        if (!_isMaskApplied ||
            Math.Abs(fadeFraction - _lastFadeFraction) >= FadeFractionTolerance ||
            flowDirection != _lastFlowDirection)
        {
            var isRightToLeft = flowDirection == FlowDirection.RightToLeft;
            textBlock.OpacityMask = CreateFadeMask(fadeFraction, isRightToLeft);
            _isMaskApplied = true;
            _lastFadeFraction = fadeFraction;
            _lastFlowDirection = flowDirection;
        }

        if (IsOverflowToolTipEnabled)
        {
            ToolTip.SetTip(textBlock, textBlock.Text);
            _hasAppliedToolTip = true;
        }
        else if (_hasAppliedToolTip)
        {
            ToolTip.SetTip(textBlock, null);
            _hasAppliedToolTip = false;
        }
    }

    private void ClearFade(TextBlock textBlock)
    {
        if (_isMaskApplied)
        {
            textBlock.ClearValue(Visual.OpacityMaskProperty);
            _isMaskApplied = false;
            _lastFadeFraction = 0d;
        }

        if (_hasAppliedBackground)
        {
            textBlock.ClearValue(TextBlock.BackgroundProperty);
            _hasAppliedBackground = false;
        }

        if (_hasAppliedToolTip)
        {
            ToolTip.SetTip(textBlock, null);
            _hasAppliedToolTip = false;
        }
    }

    private static IBrush CreateFadeMask(double fadeFraction, bool isRightToLeft)
    {
        GradientStops stops = isRightToLeft
            ?
            [
                new GradientStop(Colors.Transparent, 0d),
                new GradientStop(Colors.Black, fadeFraction),
                new GradientStop(Colors.Black, 1d)
            ]
            :
            [
                new GradientStop(Colors.Black, 0d),
                new GradientStop(Colors.Black, 1d - fadeFraction),
                new GradientStop(Colors.Transparent, 1d)
            ];

        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0d, 0.5d, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1d, 0.5d, RelativeUnit.Relative),
            GradientStops = stops
        }.ToImmutable();
    }
}
