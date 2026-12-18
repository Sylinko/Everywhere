namespace Everywhere.Mods.Api;

/// <summary>
/// Aggregates the Chat UI registry, companion surface projector, and window controller exposed by <c>everywhere.api</c>.
/// </summary>
public interface IChatApi
{
    /// <summary>
    /// Gets the UI-thread-affine registry for TitleBar zones, Composer slots, Transcript footers,
    /// built-in popups, slot overrides/decorators, and left sidebar navigation panels.
    /// </summary>
    IChatUIRegistry UI { get; }

    /// <summary>
    /// Gets the multi-tab workbench manager for the full-height right sidebar drawer.
    /// </summary>
    IChatRightSidebar RightSidebar { get; }

    /// <summary>
    /// Gets the companion surface projector allowing floating or capsule shells to mount managed zones.
    /// </summary>
    IChatSurfaceProjector Projector { get; }

    /// <summary>
    /// Gets the controller for <see cref="Everywhere.Views.ChatWindow"/> morphology
    /// and drawer presentation state.
    /// </summary>
    IChatWindowController Window { get; }
}
