using Everywhere.Views;

namespace Everywhere.Mods.Api;

/// <summary>
/// Identifies the kind of host or companion shell surface realizing a Chat contribution.
/// </summary>
public enum ChatSurfaceKind
{
    /// <summary>
    /// The primary <see cref="ChatWindow"/> shell (either Compact or Expanded morphology).
    /// </summary>
    PrimaryWindow,

    /// <summary>
    /// The TitleBar Extensions popover drawer (<c>🧩</c>) or toolbar overflow menu.
    /// </summary>
    OverflowMenu,

    /// <summary>
    /// A compact companion capsule or mini floating bar hosted by an external shell mod.
    /// </summary>
    Capsule,

    /// <summary>
    /// Any other custom projection surface registered via <see cref="IChatSurfaceProjector"/>.
    /// </summary>
    Custom
}

/// <summary>
/// Describes the target surface context supplied to per-surface factories and slot decorators.
/// </summary>
/// <param name="SurfaceId">Unique identifier of the host or projected surface instance.</param>
/// <param name="Kind">Classification of the realizing surface.</param>
/// <param name="Window">Associated <see cref="ChatWindow"/> when hosted in or linked to a primary window.</param>
/// <param name="Morphology">Current spatial morphology of the window.</param>
/// <param name="DataItem">Optional row or item model associated with the surface (for example, <see cref="TurnFooterPresentationRow"/>).</param>
public sealed record ChatSurfaceContext(
    string SurfaceId,
    ChatSurfaceKind Kind,
    ChatWindow? Window,
    ChatWindowMorphology Morphology,
    object? DataItem = null);
