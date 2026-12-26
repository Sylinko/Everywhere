using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.LogicalTree;
using Avalonia.Media.TextFormatting;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
[NonParallelizable]
public sealed class ChatTextEditorInlineLayoutTests
{
    [AvaloniaTest]
    public void SetPreview_WhenFontOrSiblingIsTaller_CentersControlsOnTheFormattedRow()
    {
        var (window, editor, innerEditor) = ChatTextEditorCompositionTests.CreateAttachedEditor(null);
        try
        {
            editor.FontSize = 16;
            using var session = editor.BeginComposition();
            var view = innerEditor.TextArea.TextView;
            var text = new CompositionTextRun("A");
            session.SetPreview(text);
            window.UpdateLayout();
            var normalHeight = view.VisualLines.Single().Height;

            var badge = new Border { Width = 24, Height = 14 };
            var badgeRun = new CompositionControlRun(badge);
            session.SetPreview(text, badgeRun);
            window.UpdateLayout();
            Assert.That(view.VisualLines.Single().Height, Is.EqualTo(normalHeight).Within(0.01));
            Assert.That(badge.Bounds.Center.Y, Is.EqualTo(normalHeight / 2).Within(0.5));

            session.SetPreview(new CompositionTextRun("A", properties => properties.SetFontRenderingEmSize(36)), badgeRun);
            window.UpdateLayout();
            var largeTextHeight = view.VisualLines.Single().Height;
            Assert.That(largeTextHeight, Is.GreaterThan(normalHeight));
            Assert.That(badge.Bounds.Center.Y, Is.EqualTo(largeTextHeight / 2).Within(0.5));

            var tallBadge = new Border { Width = 24, Height = 48 };
            session.SetPreview(new CompositionControlRun(tallBadge), badgeRun);
            window.UpdateLayout();
            var rowHeight = view.VisualLines.Single().Height;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rowHeight, Is.GreaterThanOrEqualTo(tallBadge.Height));
                Assert.That(tallBadge.Bounds.Center.Y, Is.EqualTo(rowHeight / 2).Within(0.5));
                Assert.That(badge.Bounds.Center.Y, Is.EqualTo(rowHeight / 2).Within(0.5));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase("שלום")]
    [TestCase("مرحبا")]
    public void SetPreview_WhenTextIsRightToLeft_PlacesTrailingBadgeInTheFirstVisualSlot(string text)
    {
        var (window, editor, innerEditor) = ChatTextEditorCompositionTests.CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            var view = innerEditor.TextArea.TextView;
            var badge = new Border { Width = 28, Height = 12 };
            session.SetPreview(new CompositionTextRun(text), new CompositionControlRun(badge));
            window.UpdateLayout();

            // The badge follows the text in source order but precedes it in drawing order.
            var row = view.VisualLines.Single().TextLines.Single();
            var origin = badge.TranslatePoint(default, view)
                ?? throw new AssertionException("The badge was not attached to the editor.");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(row.TextRuns.OfType<DrawableTextRun>().First(), Is.InstanceOf<CenteredInlineObjectRun>());
                Assert.That(badge.Bounds.Width, Is.EqualTo(28));
                Assert.That(row.Width, Is.GreaterThan(badge.Bounds.Width));
                Assert.That(origin.X, Is.EqualTo(row.Start - view.HorizontalOffset).Within(0.5));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Arrange_WhenBadgeUsesStretch_ReportsOnlyItsFinalSize()
    {
        var (window, editor, innerEditor) = ChatTextEditorCompositionTests.CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            var view = innerEditor.TextArea.TextView;
            var badge = new Border
            {
                Child = new Border { Width = 28, Height = 12 }
            };
            var sizes = new List<Size>();
            badge.SizeChanged += (_, e) => sizes.Add(e.NewSize);
            session.SetPreview(new CompositionTextRun("A"), new CompositionControlRun(badge));
            window.UpdateLayout();

            // Arranging at full line height before centering would notify the control twice per pass.
            Assert.That(view.DefaultLineHeight, Is.GreaterThan(badge.DesiredSize.Height));
            for (var i = 0; i < 2; i++)
            {
                view.InvalidateArrange();
                window.UpdateLayout();
            }

            var expected = new Size(28, 12);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(badge.Bounds.Size, Is.EqualTo(expected));
                Assert.That(sizes, Is.EqualTo(new[] { expected }));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void Dispose_WhenWindowIsHidden_DetachesPreviewControlsBeforeEnded()
    {
        var (window, editor, innerEditor) = ChatTextEditorCompositionTests.CreateAttachedEditor(null);
        try
        {
            var badge = new Border { Width = 24, Height = 14 };
            var view = innerEditor.TextArea.TextView;
            var hasEnded = false;
            using (var session = editor.BeginComposition())
            {
                session.SetPreview(new CompositionTextRun("preview"), new CompositionControlRun(badge));
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var viewVisual = ElementComposition.GetElementVisual(view) as CompositionContainerVisual
                    ?? throw new AssertionException("The editor has no compositor visual.");
                var badgeVisual = ElementComposition.GetElementVisual(badge)
                    ?? throw new AssertionException("The preview badge is not attached.");
                Assert.That(viewVisual.Children, Does.Contain(badgeVisual));
                window.Hide();

                // No measure pass can be required before an unloading mod releases its bindings.
                session.Ended += (_, _) =>
                {
                    hasEnded = true;
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(badge.Parent, Is.Null);
                        Assert.That(badge.GetVisualParent(), Is.Null);
                        Assert.That(view.GetLogicalChildren(), Does.Not.Contain(badge));
                        Assert.That(viewVisual.Children, Does.Not.Contain(badgeVisual));
                    }
                };
            }

            Assert.That(hasEnded, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ApplyTemplate_DuringExclusivePreview_TransfersTheControlToTheNewView()
    {
        var (window, editor, innerEditor) = ChatTextEditorCompositionTests.CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            var badge = new Border { Width = 24, Height = 14 };
            session.SetPreview(new CompositionControlRun(badge));
            window.UpdateLayout();
            var oldView = innerEditor.TextArea.TextView;
            Assert.That(badge.GetVisualParent(), Is.SameAs(oldView));

            var replacement = new TextEditor { Name = "PART_TextEditor" };
            editor.Template = new FuncControlTemplate<ChatTextEditor>((_, scope) => replacement.RegisterInNameScope(scope));
            window.UpdateLayout();

            var newView = replacement.TextArea.TextView;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(oldView.GetLogicalChildren(), Does.Not.Contain(badge));
                Assert.That(badge.GetVisualParent(), Is.SameAs(newView));
                Assert.That(badge.Parent, Is.SameAs(newView));
                Assert.That(newView.GetLogicalChildren(), Does.Contain(badge));
                Assert.That(replacement.IsReadOnly, Is.True);
            }
        }
        finally
        {
            window.Close();
        }
    }
}
