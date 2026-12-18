using Everywhere.Views;

namespace Everywhere.Mods.Api;

/// <summary>
/// Exposes supported window-level morphology observation and drawer controls for <see cref="ChatWindow"/>
/// without direct visual-tree or detour hacks.
/// </summary>
public interface IChatWindowController
{
    /// <summary>
    /// Gets the active primary <see cref="ChatWindow"/> when attached and available.
    /// </summary>
    ChatWindow? ActiveWindow { get; }

    /// <summary>
    /// Gets the current responsive spatial morphology of <see cref="ActiveWindow"/>.
    /// </summary>
    ChatWindowMorphology Morphology { get; }

    /// <summary>
    /// Occurs on the UI thread when <see cref="Morphology"/> changes between Compact and Expanded layouts.
    /// </summary>
    event EventHandler<ChatWindowMorphology>? MorphologyChanged;

    /// <summary>
    /// Minimizes <see cref="ActiveWindow"/> to the OS taskbar without cloaking it.
    /// </summary>
    void MinimizeToTaskbar();

    /// <summary>
    /// Sets whether the left sidebar drawer is currently open.
    /// </summary>
    /// <param name="isOpened"><see langword="true"/> to open the drawer; <see langword="false"/> to close it.</param>
    void SetLeftSidebarOpened(bool isOpened);

    /// <summary>
    /// Sets whether the right sidebar drawer is currently open.
    /// </summary>
    /// <param name="isOpened"><see langword="true"/> to open the right sidebar drawer; <see langword="false"/> to close it.</param>
    void SetRightSidebarOpened(bool isOpened);
}
