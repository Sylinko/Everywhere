using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using AvaloniaEdit;
using Everywhere.Views;

namespace Everywhere.Core.Tests.Views;

[TestFixture]
[NonParallelizable]
public sealed class ChatTextEditorCompositionTests
{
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
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(editor.IsVisuallyEmpty(), Is.False);
                    Assert.That(editor.TryGetCompositionPreview(out var offset, out var preview), Is.True);
                    Assert.That(offset, Is.Zero);
                    Assert.That(preview, Is.EqualTo("listening"));
                }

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

    private static (Window Window, ChatTextEditor Editor, TextEditor InnerEditor) CreateAttachedEditor(string? initialText)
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
