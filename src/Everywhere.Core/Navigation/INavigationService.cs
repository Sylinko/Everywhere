using Avalonia.Controls;

namespace Everywhere.Navigation;

/// <summary>
/// Provides unified navigation and window-activation operations across <see cref="Everywhere"/>.
/// </summary>
public interface INavigationService
{
    /// <summary>
    /// Navigates to a route path with optional query parameters, optionally ensuring the main window is shown first.
    /// </summary>
    void Navigate(string route, bool ensureMainWindow = true, bool preferGoBack = false);

    /// <summary>
    /// Navigates to the main-window page identified by <paramref name="pageType"/>.
    /// </summary>
    void Navigate(Type pageType, bool ensureMainWindow = true);

    /// <summary>
    /// Navigates to an ephemeral control instance without recording a route in string navigation history.
    /// </summary>
    void NavigateEphemeral(Control view, bool ensureMainWindow = false);

    /// <summary>
    /// Shows or activates the main application window.
    /// </summary>
    void ShowMainWindow();

    /// <summary>
    /// Shows or activates the chat overlay window.
    /// </summary>
    void ShowChatWindow();
}
