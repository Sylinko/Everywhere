namespace Everywhere.StrategyEngine;

/// <summary>
/// Provides controlled host capabilities to <see cref="IStrategyHook"/> implementations
/// while handling a strategy activation request from the chat UI.
/// </summary>
public interface IStrategyActivationContext
{
    /// <summary>
    /// Gets or sets a value indicating whether this activation has been handled.
    /// Setting this to <see langword="true"/> stops propagation to subsequent normal hooks
    /// and suppresses the host's default attach-to-draft behavior.
    /// </summary>
    bool IsHandled { get; set; }

    /// <summary>
    /// Launches interactive visual element selection to attach screen context to the active draft.
    /// </summary>
    Task PickVisualElementAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures a screenshot and attaches it to the active draft.
    /// </summary>
    Task TakeScreenshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the currently selected strategy on the active draft.
    /// </summary>
    void SelectStrategy(Strategy? strategy);

    /// <summary>
    /// Sets the text in the active draft input box.
    /// </summary>
    void SetInputText(string? text);

    /// <summary>
    /// Requests keyboard focus for the chat input box.
    /// </summary>
    void FocusInput();

    /// <summary>
    /// Submits the current draft message through the host chat flow.
    /// </summary>
    Task SubmitAsync(CancellationToken cancellationToken = default);
}
