using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Hosts one stable flat presentation row with independent insertion and layout translations.
/// </summary>
public sealed class ChatPresentationRowPresenter : ContentControl
{
    private ContentPresenter? _rowContentPresenter;
    private Decorator? _streamingContent;
    private bool _animateInsertionPending;

    /// <summary>
    /// Assigns a projected row to this recyclable container. Only rows not previously presented by
    /// the owning surface receive the inexpensive transform/opacity insertion animation.
    /// </summary>
    public void SetRow(ChatPresentationRow row, bool animateInsertion)
    {
        Content = row;
        _animateInsertionPending = animateInsertion;
        ApplyInsertionAnimationState();
    }

    public void ClearRow()
    {
        ClearStreamingScroll();
        _animateInsertionPending = false;
        Content = null;
        ResetPresenter();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearStreamingScroll();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _streamingContent = e.NameScope.Find<Decorator>("PART_StreamingContent");
        _rowContentPresenter = e.NameScope.Find<ContentPresenter>("PART_RowContentPresenter");
        ApplyInsertionAnimationState();
    }

    /// <summary>
    /// Moves row content inside a stationary clip expressed in this row's coordinates.
    /// The inner insertion animation retains its own transform and lifetime.
    /// </summary>
    public void SetStreamingScroll(TranslateTransform translation, Rect clip)
    {
        if (_streamingContent is not { } content)
        {
            return;
        }

        Clip = new RectangleGeometry(clip);
        content.RenderTransform = translation;
    }

    /// <summary>
    /// Releases view-owned streaming visuals on settling, cancellation or container recycling.
    /// </summary>
    public void ClearStreamingScroll()
    {
        ClearValue(ClipProperty);
        _streamingContent?.ClearValue(RenderTransformProperty);
    }

    private void ApplyInsertionAnimationState()
    {
        if (_rowContentPresenter is not { } presenter) return;
        if (!_animateInsertionPending)
        {
            ResetPresenter();
            return;
        }

        _animateInsertionPending = false;
        if (MotionAssist.GetIsReducedMotion(this))
        {
            ResetPresenter();
            return;
        }

        var transitions = presenter.Transitions;
        presenter.Transitions = null;
        presenter.Opacity = 0;
        presenter.RenderTransform = TransformOperations.Parse("translateY(5px)");
        presenter.Transitions = transitions;
        presenter.Opacity = 1;
        presenter.RenderTransform = TransformOperations.Identity;
    }

    private void ResetPresenter()
    {
        if (_rowContentPresenter is not { } presenter) return;
        var transitions = presenter.Transitions;
        presenter.Transitions = null;
        presenter.Opacity = 1;
        presenter.RenderTransform = TransformOperations.Identity;
        presenter.Transitions = transitions;
    }
}
