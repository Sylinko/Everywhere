using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.TextFormatting;
using AvaloniaEdit.Rendering;
using Everywhere.Patches.Contracts.Views;
using MonoMod;

namespace Everywhere.Patches.AvaloniaEdit;

/// <summary>
/// Keeps oversized bring-into-view requests stable and handles inline control layout and lifetime.
/// </summary>
[MonoModPatch("AvaloniaEdit.Rendering.TextView")]
internal class patch_TextView : Control
{
    [MonoModIgnore]
    private Size _scrollViewport;

    [MonoModIgnore]
    private Vector _scrollOffset;

    // ReSharper disable once InconsistentNaming -- MonoMod requires the original field name.
    [MonoModIgnore]
    private readonly TextLayer? TextLayer;

    [MonoModIgnore]
    private VisualLineElement? _currentHoveredElement;

    [MonoModIgnore]
    private Size _scrollExtent;

    // ReSharper disable once CollectionNeverUpdated.Local -- Populated by AvaloniaEdit's AddInlineObject.
    [MonoModIgnore]
    private readonly List<InlineObjectRun>? _inlineObjects;

    private extern void orig_DisposeVisualLine(VisualLine visualLine);

    // ReSharper disable once UnusedMember.Local -- MonoMod replaces TextView's private method.
    private void DisposeVisualLine(VisualLine visualLine)
    {
        orig_DisposeVisualLine(visualLine);

        // The pointer may never move again in this view. A stale hit can retain an entire
        // composition, including its mod's styling delegates, after the line is gone.
        if (_currentHoveredElement is { } hovered && visualLine.Elements.Contains(hovered))
        {
            _currentHoveredElement = null;
            Cursor = Parent?.GetValue(CursorProperty);
        }
    }

    [MonoModIgnore]
    private extern void RemoveInlineObjectsNow();

    // ReSharper disable once UnusedMember.Local -- Bound by ChatTextEditor after Redraw, never during measure.
    private void ReleaseDisposedLines()
    {
        // Redraw disposes lines but leaves the controls and their drawings in the tree
        // until measure. A detached template may never get another layout pass.
        RemoveInlineObjectsNow();
        if (TextLayer is not null)
        {
            TextLayer.SetVisualLines(Array.Empty<VisualLine>());
            SynchronizeCompositionChildVisuals(TextLayer);
        }

        // Hidden windows stop rendering. The compositor's previous child list would
        // otherwise retain removed controls and their defining mod assemblies.
        SynchronizeCompositionChildVisuals(this);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SynchronizeCompositionChildVisuals")]
    private static extern void SynchronizeCompositionChildVisuals(Visual visual);

    private extern void orig_AddInlineObject(InlineObjectRun run);

    internal void AddInlineObject(InlineObjectRun run)
    {
        orig_AddInlineObject(run);

        // AvaloniaEdit 12.0.0 sets the logical parent without registering the child.
        // Without this entry the control misses resource changes, including font scaling.
        if (!LogicalChildren.Contains(run.Element))
        {
            LogicalChildren.Add(run.Element);
        }
    }

    private extern void orig_RemoveInlineObjectRun(InlineObjectRun run, bool keepElement);

    // ReSharper disable once UnusedMember.Local -- MonoMod replaces TextView's private method.
    private void RemoveInlineObjectRun(InlineObjectRun run, bool keepElement)
    {
        orig_RemoveInlineObjectRun(run, keepElement);

        // On reflow the next run reuses this control. Only detach it on final removal.
        if (!keepElement)
        {
            LogicalChildren.Remove(run.Element);
        }
    }

    [MonoModIgnore]
    private extern bool SetScrollData(Size viewport, Size extent, Vector offset);

    private extern Size orig_ArrangeOverride(Size finalSize);

    protected override Size ArrangeOverride(Size finalSize)
    {
        // ReSharper disable once SuspiciousTypeConversion.Global -- MonoMod injects this method into TextView.
        var view = (TextView)(object)this;
        if (!view.VisualLinesValid)
        {
            view.EnsureVisualLines();
        }

        if (_inlineObjects?.Exists(IsCentered) != true)
        {
            return orig_ArrangeOverride(finalSize);
        }

        // AvaloniaEdit 12.0.0 arranges the layers, clamps scrolling, then lays out inlines
        // in the same method. Calling the original here would arrange each control twice.
        foreach (var layer in view.Layers)
        {
            layer.Arrange(new Rect(finalSize));
        }

        var offset = new Vector(
            Math.Min(_scrollOffset.X, Math.Max(0, _scrollExtent.Width - finalSize.Width)),
            Math.Min(_scrollOffset.Y, Math.Max(0, _scrollExtent.Height - finalSize.Height)));
        if (SetScrollData(_scrollViewport, _scrollExtent, offset))
        {
            InvalidateMeasure();
        }

        if (view.VisualLinesValid)
        {
            foreach (var line in view.VisualLines)
            {
                if (line.HasInlineObjects)
                {
                    ArrangeInlineObjects(line, view.DefaultLineHeight);
                }
            }
        }

        view.InvalidateCursorIfPointerWithinTextView();
        return finalSize;
    }

    private static bool IsCentered(InlineObjectRun inline) => inline is IInlineObjectLayout { IsCentered: true };

    private void ArrangeInlineObjects(VisualLine line, double defaultLineHeight)
    {
        var top = line.VisualTop - _scrollOffset.Y;
        foreach (var row in line.TextLines)
        {
            var height = Math.Max(row.Height, defaultLineHeight);

            // Match TextLine.Draw: runs are in visual order, not source order. A running
            // character index would position a trailing control on the wrong side of RTL text.
            var x = row.Start - _scrollOffset.X;
            foreach (var run in row.TextRuns)
            {
                if (run is not DrawableTextRun drawable)
                {
                    continue;
                }

                if (run is InlineObjectRun { VisualLine: not null } inline)
                {
                    var size = inline.Element.DesiredSize;
                    var bounds = IsCentered(inline)
                        ? new Rect(x, top + (height - size.Height) / 2, size.Width, size.Height)
                        : new Rect(x, top, size.Width, Math.Max(defaultLineHeight, size.Height));
                    inline.Element.Arrange(bounds);
                }

                x += drawable.Size.Width;
            }

            top += height;
        }
    }

    private extern void orig_MakeVisible(Rect rectangle);

    public virtual void MakeVisible(Rect rectangle)
    {
        // SelectionMouseHandler asks to reveal the caret with a five-pixel margin. In a
        // single-line editor this rectangle can be taller than the entire viewport. The
        // original MakeVisible then alternates between centering it and aligning its top.
        // Each ScrollOffsetChanged synchronously extends the mouse selection and requests
        // visibility again, overflowing the stack before the pointer release can finish.
        //
        // An oversized target cannot be fully visible. Request its centered, viewport-sized
        // slice instead. The caret remains at the center of its requested margin rather than
        // being clipped to preserve an impossible margin. Repeated requests are idempotent,
        // including when the original method clamps a negative offset at the document start.
        // Delegate normal-sized requests and all scroll notifications to the original method.
        if (rectangle.Width > _scrollViewport.Width)
        {
            var x = rectangle.X + (rectangle.Width - _scrollViewport.Width) / 2;
            rectangle = new Rect(x, rectangle.Y, _scrollViewport.Width, rectangle.Height);
        }

        if (rectangle.Height > _scrollViewport.Height)
        {
            var y = rectangle.Y + (rectangle.Height - _scrollViewport.Height) / 2;
            rectangle = new Rect(rectangle.X, y, rectangle.Width, _scrollViewport.Height);
        }

        orig_MakeVisible(rectangle);
    }
}
