using Avalonia.Input;

namespace Everywhere.Views;

/// <summary>
/// Describes who owns input while a preview is displayed.
/// </summary>
public enum ChatTextCompositionMode
{
    /// <summary>
    /// Holds the selection for a producer such as dictation. The editor is read-only until disposal.
    /// </summary>
    Exclusive,

    /// <summary>
    /// Leaves the editor writable. An edit, a selection change, native preedit, or exclusive composition
    /// dismisses the preview. Committing the suggestion ends the session.
    /// </summary>
    DismissOnInput
}

/// <summary>
/// Explains why a composition ended. Only detachment leaves a suggestion eligible for redisplay.
/// </summary>
public enum ChatTextCompositionEndReason
{
    /// <summary>
    /// The suggestion was inserted into the document.
    /// </summary>
    Committed,

    /// <summary>
    /// Input, navigation, cancellation or an empty commit dismissed the suggestion.
    /// </summary>
    Dismissed,

    /// <summary>
    /// An exclusive composition took over the editor.
    /// </summary>
    Superseded,

    /// <summary>
    /// The editor was detached or its template was replaced without user input.
    /// </summary>
    Detached,

    /// <summary>
    /// The producer explicitly disposed the session.
    /// </summary>
    Disposed
}

/// <summary>
/// Describes the end of a composition session.
/// </summary>
public sealed class ChatTextCompositionEndedEventArgs(ChatTextCompositionEndReason reason) : EventArgs
{
    /// <summary>
    /// Gets the reason the session ended.
    /// </summary>
    public ChatTextCompositionEndReason Reason { get; } = reason;
}

/// <summary>
/// Options for a composition started by <see cref="ChatTextEditor"/>.
/// </summary>
public sealed class ChatTextCompositionOptions
{
    /// <summary>
    /// Gets the input ownership policy for the session.
    /// </summary>
    public ChatTextCompositionMode Mode { get; init; } = ChatTextCompositionMode.Exclusive;

    /// <summary>
    /// Trims recognized phrases and inserts spaces between words on commit. The original
    /// parameterless <see cref="ChatTextEditor.BeginComposition()"/> enables this for dictation.
    /// </summary>
    public bool ShouldFormatDictation { get; init; }
}

/// <summary>
/// Represents an active inline text composition session on <see cref="ChatTextEditor"/>.
/// All members must be called on the UI thread.
/// </summary>
public interface IChatTextCompositionSession : IDisposable
{
    /// <summary>
    /// Gets the input ownership policy selected when this session was created.
    /// </summary>
    ChatTextCompositionMode Mode { get; }

    /// <summary>
    /// Replaces the preview with a single underlined text run, or clears it for null or empty text.
    /// Returns the text of a single run, or null for an empty or mixed preview.
    /// </summary>
    string? PreviewText { get; set; }

    /// <summary>
    /// Raised for unhandled key presses in the editor while the preview is visible.
    /// Set <c>Handled</c> only when consuming the key.
    /// </summary>
    event EventHandler<KeyEventArgs>? KeyDown;

    /// <summary>
    /// Raised once after the editor detaches the preview controls, even in a hidden window.
    /// </summary>
    event EventHandler<ChatTextCompositionEndedEventArgs>? Ended;

    /// <summary>
    /// Replaces the whole preview in one layout update. Each embedded control must be unique
    /// and not parented elsewhere. An empty list clears the preview but preserves the selection.
    /// Preview content never enters the document, clipboard or undo history.
    /// </summary>
    void SetPreview(params ReadOnlySpan<CompositionRun> runs);

    /// <summary>
    /// Replaces the initial selection with the supplied text, applying dictation spacing only
    /// when requested. An empty commit leaves the document intact. Committing a dismissible
    /// suggestion always ends its session, while exclusive input can commit successive phrases.
    /// </summary>
    void Commit(string text);

    /// <summary>
    /// Clears all preview runs and marks any initial selection as consumed without inserting text.
    /// </summary>
    void Reset();
}
