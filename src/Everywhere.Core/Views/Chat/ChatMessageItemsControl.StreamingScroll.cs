using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using AvaloniaEdit;
using LiveMarkdown.Avalonia;
using ShadUI;

namespace Everywhere.Views;

public sealed partial class ChatMessageItemsControl
{
    /// <summary>
    /// Enables anchor-constrained layout transitions for natural changes while following the tail.
    /// Explicit navigation and surfaces that do not opt in retain immediate positioning.
    /// </summary>
    public static readonly StyledProperty<bool> IsStreamingScrollAnimationEnabledProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, bool>(nameof(IsStreamingScrollAnimationEnabled));

    /// <summary>
    /// Gets or sets whether realized chat rows animate their layout displacement at the tail.
    /// </summary>
    public bool IsStreamingScrollAnimationEnabled
    {
        get => GetValue(IsStreamingScrollAnimationEnabledProperty);
        set => SetValue(IsStreamingScrollAnimationEnabledProperty, value);
    }

    private bool CanAnimateStreamingLayout => IsStreamingScrollAnimationEnabled && !MotionAssist.GetIsReducedMotion(this) &&
        _isTailPinned && _navigationTarget is null && CanUseViewport && ChatContext?.Presentation.IsAtLatest == true;

    private readonly Dictionary<ChatPresentationRow, StreamingRowLayout> _streamingRowLayouts = new(ReferenceEqualityComparer.Instance);
    private Size? _streamingScrollViewport;
    private double _streamingScrollSoftLimit = 240;
    private long _streamingScrollFrameTime;
    private int _streamingScrollGeneration;
    private bool _isStreamingScrollFramePending;

    private void ClearStreamingScrollVisual(ChatPresentationRowPresenter container)
    {
        if (container.Content is ChatPresentationRow row && _streamingRowLayouts.Remove(row, out var layout))
        {
            layout.Translation.Y = 0;
        }
        container.ClearStreamingScroll();
    }

    private void UpdateStreamingScroll()
    {
        if (!CanAnimateStreamingLayout || _observedScrollViewer is not { } scrollViewer)
        {
            StopStreamingScroll(0);
            return;
        }

        if (_streamingScrollViewport != scrollViewer.Viewport)
        {
            StopStreamingScroll(0);
            _streamingScrollViewport = scrollViewer.Viewport;
        }

        // Compare only realized, identity-stable rows after real layout and anchor correction.
        // No Markdown version or row type participates: messages, skeletons, tools and footers
        // obey the same geometry rule. A footer fixed by the bottom anchor has zero displacement.
        var layouts = new List<StreamingRowLayout>();
        var activeRows = _streamingRowLayouts.Count > 0 ? new HashSet<ChatPresentationRow>(ReferenceEqualityComparer.Instance) : null;
        var hasLayoutChange = false;
        var softLimit = Math.Clamp(scrollViewer.Viewport.Height * 0.40, 160, 360);
        var hardLimit = Math.Clamp(scrollViewer.Viewport.Height * 0.85, 240, 640);
        _streamingScrollSoftLimit = softLimit;
        foreach (var container in GetRealizedContainers().OfType<ChatPresentationRowPresenter>())
        {
            if (container.Content is not ChatPresentationRow row)
            {
                continue;
            }

            activeRows?.Add(row);
            var screenTop = container.Bounds.Top - scrollViewer.Offset.Y;
            if (!_streamingRowLayouts.TryGetValue(row, out var layout))
            {
                // New identities use the existing one-shot insertion transition. Recycled rows
                // start at their real position instead of inheriting another row's translation.
                layout = new StreamingRowLayout(container, screenTop, container.Bounds.Height);
                _streamingRowLayouts.Add(row, layout);
                hasLayoutChange = true;
            }
            else
            {
                var displacement = layout.ScreenTop - screenTop;
                if (Math.Abs(displacement) > ScrollStateTolerance ||
                    Math.Abs(layout.Height - container.Bounds.Height) > ScrollStateTolerance)
                {
                    var compensation = layout.Translation.Y + displacement;
                    layout.Translation.Y = Math.Clamp(compensation, -hardLimit, hardLimit);
                    hasLayoutChange = true;
                }
                layout.ScreenTop = screenTop;
                layout.Height = container.Bounds.Height;
            }
            layouts.Add(layout);
        }

        if (activeRows is not null && activeRows.Count < _streamingRowLayouts.Count)
        {
            List<ChatPresentationRow>? staleRows = null;
            foreach (var (row, layout) in _streamingRowLayouts)
            {
                if (activeRows.Contains(row))
                {
                    continue;
                }

                layout.Translation.Y = 0;
                layout.Container.ClearStreamingScroll();
                staleRows ??= [];
                staleRows.Add(row);
            }

            if (staleRows is not null)
            {
                foreach (var staleRow in staleRows)
                {
                    _streamingRowLayouts.Remove(staleRow);
                }
            }
        }

        if (!hasLayoutChange)
        {
            return;
        }

        UpdateStreamingClips(layouts, scrollViewer);
        if (_isStreamingScrollFramePending || !layouts.Any(layout => Math.Abs(layout.Translation.Y) > 0.25))
        {
            return;
        }

        _streamingScrollFrameTime = Stopwatch.GetTimestamp();
        RequestStreamingScrollFrame();
    }

    private void UpdateStreamingClips(List<StreamingRowLayout> layouts, ScrollViewer scrollViewer)
    {
        if (ItemsPanelRoot is not { } panel)
        {
            return;
        }

        layouts.Sort(static (left, right) => left.Container.Bounds.Top.CompareTo(right.Container.Bounds.Top));
        var viewportLeft = scrollViewer.TranslatePoint(default, panel)?.X ?? 0;
        for (var start = 0; start < layouts.Count;)
        {
            var end = start + 1;
            var displacement = layouts[start].Translation.Y;
            while (end < layouts.Count && Math.Abs(layouts[end].Translation.Y - displacement) <= ScrollStateTolerance)
            {
                end++;
            }

            // Contiguous rows travelling together share a stationary paint region. In particular,
            // growing text cannot paint over a stationary footer. Clip geometry changes only on
            // layout, never on animation frames; UI-visible transforms also keep hit testing exact.
            var top = layouts[start].Container.Bounds.Top;
            var bottom = layouts[end - 1].Container.Bounds.Bottom;
            for (var index = start; index < end; index++)
            {
                var layout = layouts[index];
                if (Math.Abs(layout.Translation.Y) <= 0.25)
                {
                    layout.Translation.Y = 0;
                    layout.Container.ClearStreamingScroll();
                    continue;
                }

                var bounds = layout.Container.Bounds;
                layout.Container.SetStreamingScroll(layout.Translation,
                    new Rect(viewportLeft - bounds.Left, top - bounds.Top, scrollViewer.Viewport.Width, bottom - top));
            }
            start = end;
        }
    }

    private void RequestStreamingScrollFrame()
    {
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            StopStreamingScroll(0);
            return;
        }

        _isStreamingScrollFramePending = true;
        var generation = _streamingScrollGeneration;
        topLevel.RequestAnimationFrame(_ =>
        {
            if (generation != _streamingScrollGeneration)
            {
                return;
            }

            _isStreamingScrollFramePending = false;
            if (!CanAnimateStreamingLayout)
            {
                StopStreamingScroll(0);
                return;
            }

            var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_streamingScrollFrameTime).TotalSeconds, 0d, 0.1d);
            _streamingScrollFrameTime = Stopwatch.GetTimestamp();
            var hasMovement = false;
            foreach (var layout in _streamingRowLayouts.Values)
            {
                var distance = Math.Abs(layout.Translation.Y);
                var excessRatio = _streamingScrollSoftLimit > 0
                    ? Math.Max(0d, (distance - _streamingScrollSoftLimit) / _streamingScrollSoftLimit)
                    : 0d;
                // Converge gently inside the soft threshold and accelerate catch-up cleanly above it.
                var tau = Math.Max(0.018d, 0.055d / (1d + 2.5d * excessRatio));
                var remaining = layout.Translation.Y * Math.Exp(-elapsed / tau);
                if (Math.Abs(remaining) < 0.35)
                {
                    layout.Translation.Y = 0;
                    layout.Container.ClearStreamingScroll();
                }
                else
                {
                    layout.Translation.Y = remaining;
                    hasMovement = true;
                }
            }
            if (hasMovement)
            {
                RequestStreamingScrollFrame();
            }
        });
    }

    private double GetLeadingStreamingCompensation()
    {
        return _streamingRowLayouts.Values
            .Where(layout => layout.ScreenTop + layout.Height > 0)
            .OrderBy(layout => layout.ScreenTop)
            .FirstOrDefault()?.Translation.Y ?? 0;
    }

    private void StopStreamingScroll(double compensation)
    {
        _streamingScrollGeneration++;
        _isStreamingScrollFramePending = false;
        _streamingScrollViewport = null;
        foreach (var layout in _streamingRowLayouts.Values)
        {
            layout.Translation.Y = 0;
            layout.Container.ClearStreamingScroll();
        }
        _streamingRowLayouts.Clear();
        if (Math.Abs(compensation) <= 0.25 || _observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        // Transfer the pressed row's displayed position into the real viewport before descendants
        // receive the event. Other rows settle; explicit interaction takes precedence over motion.
        _isTailPinned = false;
        scrollViewer.Offset = scrollViewer.Offset.WithY(Math.Max(0, scrollViewer.Offset.Y - compensation));
        scrollViewer.UpdateLayout();
    }

    private void HandleStreamingScrollPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // A button, activity toggle or blank-space click does not express reading intent.
        // Only text interaction needs its displayed coordinates transferred into real Offset.
        if (e.Source is not Visual target || !IsTextSelectionTarget(target))
        {
            StopStreamingScroll(0);
            return;
        }

        var shouldTakeOver = CanAnimateStreamingLayout;
        var compensation = 0d;
        if (e.Source is Visual source)
        {
            var pressed = _streamingRowLayouts.Values.FirstOrDefault(layout =>
                ReferenceEquals(layout.Container, source) || layout.Container.IsVisualAncestorOf(source));
            compensation = pressed?.Translation.Y ?? 0;
        }
        StopStreamingScroll(compensation);
        if (!shouldTakeOver || _observedScrollViewer is not { } scrollViewer)
        {
            return;
        }

        _isTailPinned = false;
        // ScrollToEnd stores +Infinity beneath the coerced Offset. Replace that base value even
        // between bursts, so subsequent growth cannot resume following after selection takes over.
        scrollViewer.SetCurrentValue(ScrollViewer.OffsetProperty, scrollViewer.Offset);
        CaptureReadingAnchor();
    }

    private bool IsTextSelectionTarget(Visual target)
    {
        var isTextTarget = false;
        for (var current = target; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (current is Button or Avalonia.Controls.Primitives.ScrollBar)
            {
                return false;
            }
            if (current is MarkdownTextBlock or MarkdownRenderer or SelectableTextBlock or TextBox or TextEditor)
            {
                isTextTarget = true;
            }
        }
        return isTextTarget;
    }

    private sealed class StreamingRowLayout(ChatPresentationRowPresenter container, double screenTop, double height)
    {
        public ChatPresentationRowPresenter Container { get; } = container;
        public TranslateTransform Translation { get; } = new();
        public double ScreenTop { get; set; } = screenTop;
        public double Height { get; set; } = height;
    }
}