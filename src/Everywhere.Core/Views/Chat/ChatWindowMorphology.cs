namespace Everywhere.Views;

/// <summary>
/// Describes the spatial presentation morphology of <see cref="ChatWindow"/> driven by its viewport width.
/// </summary>
public enum ChatWindowMorphology
{
    /// <summary>
    /// Compact floating bubble layout with overlay drawers and a constrained reading width.
    /// </summary>
    Compact,

    /// <summary>
    /// Expanded workbench layout with inline docked left/right side rails.
    /// </summary>
    Expanded
}
