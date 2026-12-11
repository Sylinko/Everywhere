namespace Everywhere.Views;

/// <summary>
/// Represents an active inline text composition session on <see cref="ChatTextEditor"/>.
/// All members must be called on the UI thread.
/// </summary>
public interface IChatTextCompositionSession : IDisposable
{
    /// <summary>
    /// Gets or sets the uncommitted inline preview text rendered at the composition anchor.
    /// </summary>
    string? PreviewText { get; set; }

    /// <summary>
    /// Commits recognized or composed text at the current anchor, replacing any initial selection
    /// and advancing the anchor past the committed text.
    /// </summary>
    void Commit(string text);

    /// <summary>
    /// Clears the current preview text and marks any initial selection as consumed without inserting text.
    /// </summary>
    void Reset();
}
