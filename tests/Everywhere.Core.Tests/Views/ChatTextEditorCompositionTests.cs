using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Rendering;
using Everywhere.Patches.Contracts.Views;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
[NonParallelizable]
public sealed class ChatTextEditorCompositionTests
{
    private static readonly ChatTextCompositionOptions SuggestionOptions = new()
    {
        Mode = ChatTextCompositionMode.DismissOnInput
    };

    [Test]
    public void BeginComposition_ForPreviouslyCompiledMods_PreservesTheParameterlessSignature()
    {
        // An optional options parameter would compile at every source call site but break existing binaries.
        var method = typeof(ChatTextEditor).GetMethod(nameof(ChatTextEditor.BeginComposition), Type.EmptyTypes);
        Assert.That(method?.ReturnType, Is.EqualTo(typeof(IChatTextCompositionSession)));
    }

    [AvaloniaTest]
    public void BeginComposition_CommitAndDispose_InsertsWithSpacingAndRestoresReadOnly()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("Hello");
        try
        {
            innerEditor.SelectionStart = 5;
            innerEditor.SelectionLength = 0;

            using (var session = editor.BeginComposition())
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(editor.IsComposing, Is.True);
                    Assert.That(session.Mode, Is.EqualTo(ChatTextCompositionMode.Exclusive));
                    Assert.That(innerEditor.IsReadOnly, Is.True);
                }

                session.PreviewText = "world";
                session.Commit("world");

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(editor.Text, Is.EqualTo("Hello world"));
                    Assert.That(session.PreviewText, Is.Null);
                    Assert.That(innerEditor.SelectionStart, Is.EqualTo("Hello world".Length));
                }

                session.Commit("again!");
                Assert.That(editor.Text, Is.EqualTo("Hello world again!"));
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.IsComposing, Is.False);
                Assert.That(innerEditor.IsReadOnly, Is.False);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void BeginComposition_WhenExclusiveWithoutDictation_PreservesTheSuppliedText()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("ab");
        try
        {
            innerEditor.Select(1, 0);
            using var session = editor.BeginComposition(new ChatTextCompositionOptions());
            session.Commit("  x");
            session.Commit("y");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.Text, Is.EqualTo("a  xyb"));
                Assert.That(innerEditor.IsReadOnly, Is.True);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void BeginComposition_WithLeadingContent_PreservesObjectReplacementCharacter()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("target");
        try
        {
            editor.LeadingContent = "Tag";
            editor.LeadingContentTemplate = new FuncDataTemplate<string>((_, _) => new Border());
            window.UpdateLayout();

            innerEditor.SelectionStart = 0;
            innerEditor.SelectionLength = innerEditor.Document.TextLength;

            using (var session = editor.BeginComposition())
            {
                session.Commit("replaced");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(innerEditor.Document.GetCharAt(0), Is.EqualTo(ChatTextEditor.ObjectReplacementCharacter));
                Assert.That(editor.Text, Is.EqualTo("replaced"));
                Assert.That(editor.LeadingContent, Is.EqualTo("Tag"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void LeadingContent_WhenStrategyIsInserted_CentersBadgeWithTextAndAlignsPlaceholder()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("Translate this");
        try
        {
            editor.FontSize = 18;
            editor.LeadingContentTemplate = new FuncDataTemplate<string>((_, _) => new Border
            {
                Width = 60,
                Height = 26
            });
            editor.LeadingContent = "Translate";
            window.UpdateLayout();

            var view = innerEditor.TextArea.TextView;
            var line = view.VisualLines.Single();
            var runs = line.TextLines.Single().TextRuns;
            var run = runs.OfType<CenteredInlineObjectRun>().Single();
            var text = runs.OfType<ShapedTextRun>().First();
            var center = run.Element.TranslatePoint(new Point(0, run.Element.Bounds.Height / 2), view)
                ?? throw new AssertionException("The strategy was not attached to the editor.");
            var textBaseline = line.GetVisualPosition(1, VisualYPosition.Baseline);
            var textCenter = textBaseline.Y - text.Baseline + text.Size.Height / 2;
            Assert.That(center.Y, Is.EqualTo(textCenter).Within(0.5));

            editor.Text = string.Empty;
            editor.PlaceholderText = "要翻译的内容";
            window.UpdateLayout();

            var placeholder = PlaceholderTextRenderer.GetLayout(editor, innerEditor, editor.PlaceholderText)
                ?? throw new AssertionException("The strategy hint was not displayed.");
            var baseline = view.VisualLines.Single().GetVisualPosition(1, VisualYPosition.Baseline);
            Assert.That(placeholder.Origin.Y + placeholder.Text.Baseline, Is.EqualTo(baseline.Y).Within(0.1));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void BeginComposition_PreviewAndReset_UpdatesIsComposingAndPlaceholderState()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            editor.PlaceholderText = "Speak...";
            Assert.That(editor.IsVisuallyEmpty(), Is.True);

            using (var session = editor.BeginComposition())
            {
                Assert.That(editor.IsComposing, Is.True);

                session.PreviewText = "listening";
                window.UpdateLayout();
                var preview = innerEditor.TextArea.TextView.VisualLines.Single().Elements.OfType<CompositionVisualLineElement>().Single();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(editor.IsVisuallyEmpty(), Is.False);
                    Assert.That(preview.RelativeTextOffset, Is.Zero);
                    Assert.That(preview.CanSplit, Is.True);
                    Assert.That(preview.DocumentLength, Is.Zero);
                    Assert.That(session.PreviewText, Is.EqualTo("listening"));
                }

                session.PreviewText = "listening";
                Assert.That(innerEditor.TextArea.TextView.VisualLinesValid, Is.True);

                session.Reset();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(session.PreviewText, Is.Null);
                    Assert.That(editor.IsVisuallyEmpty(), Is.True);
                    Assert.That(editor.IsComposing, Is.True);
                    Assert.That(innerEditor.Text, Is.Empty);
                }
            }

            Assert.That(editor.IsComposing, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void SetPreview_WhenControlIsAnEditorLayer_RejectsItBeforeReplacingThePreview()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            session.PreviewText = "keep";
            var view = innerEditor.TextArea.TextView;
            var layer = new Border();
            view.Layers.Add(layer);
            Assert.That(layer.Parent, Is.Null);
            Assert.That(layer.GetVisualParent(), Is.SameAs(view));

            // ReSharper disable once AccessToDisposedClosure -- Assert.Throws invokes the delegate synchronously.
            Assert.Throws<ArgumentException>(() => session.SetPreview(new CompositionControlRun(layer)));
            window.UpdateLayout();
            Assert.That(session.PreviewText, Is.EqualTo("keep"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void SetPreview_WhenResetBeforeTheNextLayout_ReusesTheSessionsOwnControl()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            var badge = new Border { Width = 28, Height = 12 };
            session.SetPreview(new CompositionControlRun(badge));
            window.UpdateLayout();

            // AvaloniaEdit defers detachment until measure, so the old line still owns the badge.
            session.Reset();
            Assert.That(badge.GetVisualParent(), Is.SameAs(innerEditor.TextArea.TextView));
            session.SetPreview(new CompositionTextRun("next"), new CompositionControlRun(badge));
            window.UpdateLayout();
            Assert.That(badge.GetVisualParent(), Is.SameAs(innerEditor.TextArea.TextView));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void BeginComposition_WhenAlreadyActive_ThrowsInvalidOperationException()
    {
        var (window, editor, _) = CreateAttachedEditor(null);
        try
        {
            using var session = editor.BeginComposition();
            Assert.Throws<InvalidOperationException>(() => editor.BeginComposition());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenCommitIsEmpty_ReleasesTheSessionWithoutReplacingTheSelection()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("keep");
        try
        {
            innerEditor.Select(0, 4);
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            var reasons = new List<ChatTextCompositionEndReason>();
            suggestion.Ended += (_, e) => reasons.Add(e.Reason);
            suggestion.PreviewText = "replace";
            suggestion.Commit(string.Empty);

            using var replacement = editor.BeginComposition(SuggestionOptions);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reasons, Is.EqualTo(new[] { ChatTextCompositionEndReason.Dismissed }));
                Assert.That(innerEditor.SelectedText, Is.EqualTo("keep"));
                Assert.That(editor.Text, Is.EqualTo("keep"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenTheGeneratorIsSkipped_DoesNotInterceptTabOrEscape()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            Dispatcher.UIThread.RunJobs();
            editor.Focus();

            // AvaloniaEdit skips generators on long lines and inside generated hyperlinks.
            foreach (var text in new[] { new string('a', VisualLine.LENGTH_LIMIT + 1), "https://example.com" })
            {
                editor.Text = text;
                innerEditor.Select(10, 0);
                using var suggestion = editor.BeginComposition(SuggestionOptions);
                suggestion.PreviewText = "hidden";
                suggestion.KeyDown += (_, _) => Assert.Fail("An invisible preview intercepted input.");
                window.UpdateLayout();

                var view = innerEditor.TextArea.TextView;
                var elements = view.VisualLines.SelectMany(line => line.Elements);
                Assert.That(elements.OfType<CompositionVisualLineElement>(), Is.Empty);

                var tab = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab };
                innerEditor.TextArea.RaiseEvent(tab);
                Assert.That(editor.TryDismissFocusedSuggestion(), Is.False);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenTabIsAccepted_InsertsOnlyCommittedTextAsOneUndoStep()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            editor.Focus();
            var suggestion = editor.BeginComposition(SuggestionOptions);
            const string text = "Show me an example";
            var badge = new TextBlock { Text = "Press Tab to accept" };
            suggestion.SetPreview(new CompositionTextRun(text), new CompositionControlRun(badge));
            var reasons = new List<ChatTextCompositionEndReason>();
            suggestion.Ended += (_, e) => reasons.Add(e.Reason);
            suggestion.KeyDown += (sender, e) =>
            {
                if (sender is IChatTextCompositionSession session && e is { Key: Key.Tab, KeyModifiers: KeyModifiers.None })
                {
                    session.Commit(text);
                    e.Handled = true;
                }
            };
            window.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(innerEditor.Text, Is.Empty);
                Assert.That(suggestion.Mode, Is.EqualTo(ChatTextCompositionMode.DismissOnInput));
                Assert.That(innerEditor.IsReadOnly, Is.False);
                Assert.That(innerEditor.CanUndo, Is.False);
                Assert.That(editor.IsComposing, Is.False);
                Assert.That(editor.IsVisuallyEmpty(), Is.False);
                Assert.That(badge.IsAttachedToVisualTree(), Is.True);
            }

            // A draft observer can dispose its suggestion synchronously when the edit lands.
            void OnDraftChanged(object? sender, EventArgs e) => suggestion.Dispose();

            var tab = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Tab };
            innerEditor.TextChanged += OnDraftChanged;
            innerEditor.TextArea.RaiseEvent(tab);
            innerEditor.TextChanged -= OnDraftChanged;
            window.UpdateLayout();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(tab.Handled, Is.True);
                Assert.That(editor.Text, Is.EqualTo(text));
                Assert.That(innerEditor.SelectionStart, Is.EqualTo(text.Length));
                Assert.That(reasons, Is.EqualTo(new[] { ChatTextCompositionEndReason.Committed }));
                Assert.That(badge.IsAttachedToVisualTree(), Is.False);
            }

            innerEditor.Undo();
            Assert.That(innerEditor.Text, Is.Empty);
            Assert.That(editor.IsVisuallyEmpty(), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenRichPreviewWraps_KeepsBadgeVisibleAndCaretAtStart()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            editor.Focus();
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            var view = innerEditor.TextArea.TextView;
            var badge = new Border { Width = 60, Height = 16 };
            const string text = "Can you go through the example again and show me how the other option works?";
            suggestion.SetPreview(
                new CompositionTextRun(text),
                new CompositionControlRun(badge),
                new CompositionTextRun(" again"));

            // Reflow the same control across several visual rows without creating any document characters.
            foreach (var width in new[] { 240, 320, 200 })
            {
                editor.Width = width;
                window.UpdateLayout();
                var line = view.VisualLines.Single();
                var caret = innerEditor.TextArea.Caret.CalculateCaretRectangle();
                var badgePosition = badge.TranslatePoint(default, view)
                    ?? throw new AssertionException("The badge was not attached to the editor.");
                var runs = line.TextLines.SelectMany(row => row.TextRuns).ToArray();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(line.TextLines, Has.Count.GreaterThan(1));
                    Assert.That(line.Elements.Single(), Is.TypeOf<CompositionVisualLineElement>());
                    Assert.That(runs.OfType<CenteredInlineObjectRun>().Single().Element, Is.SameAs(badge));
                    Assert.That(string.Concat(runs.OfType<ShapedTextRun>().Select(run => run.Text.ToString())), Is.EqualTo(text + " again"));
                    Assert.That(innerEditor.Document.TextLength, Is.Zero);
                    Assert.That(badgePosition.Y, Is.GreaterThanOrEqualTo(view.DefaultLineHeight - 1));
                    Assert.That(badgePosition.X, Is.GreaterThanOrEqualTo(-1));
                    Assert.That(badgePosition.X + badge.Bounds.Width, Is.LessThanOrEqualTo(view.Bounds.Width + 1));
                    Assert.That(caret.X, Is.Zero.Within(1));
                    Assert.That(caret.Height, Is.LessThanOrEqualTo(view.DefaultLineHeight + 1));
                }
            }

            suggestion.Reset();
            window.UpdateLayout();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(badge.IsAttachedToVisualTree(), Is.False);
                Assert.That(badge.Parent, Is.Null);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenDeletingAtAnInteriorAnchor_DeletesTheRealCharacterOnTheFirstKeyPress()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("abc");
        try
        {
            // Let OnLoaded place the caret at the end before choosing the interior anchor.
            Dispatcher.UIThread.RunJobs();
            editor.Focus();
            innerEditor.Select(1, 0);
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            suggestion.SetPreview(
                new CompositionTextRun("example"),
                new CompositionControlRun(new Border { Width = 35, Height = 14 }));
            window.UpdateLayout();

            var line = innerEditor.TextArea.TextView.VisualLines.Single();
            var preview = line.Elements.OfType<CompositionVisualLineElement>().Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(preview.RelativeTextOffset, Is.EqualTo(1));
                Assert.That(line.GetRelativeOffset(preview.VisualColumn + 3), Is.EqualTo(1));
                Assert.That(innerEditor.Text, Is.EqualTo("abc"));
            }

            window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
            window.UpdateLayout();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(editor.Text, Is.EqualTo("ac"));
                Assert.Throws<ObjectDisposedException>(() => suggestion.Commit("stale"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenEscapeIsPressed_DismissesWithoutChangingTheDocument()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor("Keep this");
        try
        {
            editor.Focus();
            innerEditor.Select(0, 4);
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            suggestion.SetPreview(
                new CompositionTextRun("Replace"),
                new CompositionControlRun(new TextBlock { Text = "Tab" }));
            window.UpdateLayout();
            var escape = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape };
            innerEditor.TextArea.RaiseEvent(escape);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(escape.Handled, Is.True);
                Assert.That(innerEditor.Text, Is.EqualTo("Keep this"));
                Assert.That(innerEditor.SelectedText, Is.EqualTo("Keep"));
                Assert.Throws<ObjectDisposedException>(() => suggestion.Commit("stale"));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenTypingOrMovingTheSelection_DiscardsTheStaleAnchor()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            suggestion.PreviewText = "ignored";
            var reasons = new List<ChatTextCompositionEndReason>();
            suggestion.Ended += (_, e) => reasons.Add(e.Reason);
            innerEditor.TextArea.PerformTextInput("typed");
            Assert.That(editor.Text, Is.EqualTo("typed"));
            Assert.That(reasons, Is.EqualTo(new[] { ChatTextCompositionEndReason.Dismissed }));
            Assert.Throws<ObjectDisposedException>(() => suggestion.Commit("stale"));

            using var replacement = editor.BeginComposition(SuggestionOptions);
            replacement.PreviewText = "another suggestion";
            innerEditor.Select(0, 2);
            Assert.Throws<ObjectDisposedException>(() => replacement.Commit("stale"));
            Assert.That(innerEditor.SelectedText, Is.EqualTo("ty"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenExclusiveCompositionStarts_YieldsWithoutReleasingTheNewOwner()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            suggestion.PreviewText = "suggestion";
            var reasons = new List<ChatTextCompositionEndReason>();
            suggestion.Ended += (_, e) => reasons.Add(e.Reason);
            using var voice = editor.BeginComposition();
            suggestion.Dispose();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reasons, Is.EqualTo(new[] { ChatTextCompositionEndReason.Superseded }));
                Assert.That(editor.IsComposing, Is.True);
                Assert.That(innerEditor.IsReadOnly, Is.True);
                Assert.That(editor.TryBeginComposition(SuggestionOptions, out var other), Is.False);
                Assert.That(other, Is.Null);
            }

            voice.Commit("spoken");
            Assert.That(editor.Text, Is.EqualTo("spoken"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void DismissOnInput_WhenNativePreeditStarts_YieldsEvenBeforeTheFirstMarkedCharacter()
    {
        var (window, editor, innerEditor) = CreateAttachedEditor(null);
        try
        {
            using var suggestion = editor.BeginComposition(SuggestionOptions);
            editor.Focus();
            suggestion.PreviewText = "suggestion";
            var preedit = PreeditChangedEventRegistry.PreeditChangedEvent;
            innerEditor.TextArea.RaiseEvent(new PreeditChangedEventArgs(preedit, null, default));
            Assert.That(editor.IsVisuallyEmpty(), Is.True);
            Assert.Throws<ObjectDisposedException>(() => suggestion.Commit("stale"));

            innerEditor.TextArea.RaiseEvent(new PreeditChangedEventArgs(preedit, "ni", default));
            Assert.That(editor.IsComposing, Is.True);
            Assert.That(editor.TryBeginComposition(SuggestionOptions, out _), Is.False);
            innerEditor.TextArea.RaiseEvent(new PreeditChangedEventArgs(preedit, null, default));
            Assert.That(editor.IsComposing, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    internal static (Window Window, ChatTextEditor Editor, TextEditor InnerEditor) CreateAttachedEditor(string? initialText)
    {
        var chatEditorResources = (ResourceDictionary)AvaloniaXamlLoader.Load(
            new Uri("avares://Everywhere.Core/Views/Chat/ChatTextEditor.axaml"));
        var editor = new ChatTextEditor
        {
            Text = initialText,
            Theme = (ControlTheme)chatEditorResources[typeof(ChatTextEditor)]!
        };
        var window = new Window
        {
            Width = 400,
            Height = 200
        };

        window.Resources.MergedDictionaries.Add(
            (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Assets/Resources.axaml")));
        window.Resources.MergedDictionaries.Add(chatEditorResources);
        window.Styles.Add((IStyle)AvaloniaXamlLoader.Load(new Uri("avares://Everywhere.Core/Assets/AvaloniaEditStyles.axaml")));
        window.Content = editor;
        window.Show();
        editor.ApplyTemplate();
        window.UpdateLayout();

        var innerEditor = editor.GetTemplateDescendants().OfType<TextEditor>().SingleOrDefault()
            ?? throw new AssertionException("ChatTextEditor template did not instantiate TextEditor.");
        innerEditor.ApplyTemplate();
        window.UpdateLayout();
        return (window, editor, innerEditor);
    }
}
