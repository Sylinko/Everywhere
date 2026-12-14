using Avalonia.Controls;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Messages;

namespace Everywhere.Navigation;

/// <summary>
/// Dispatches navigation through the application's existing window-activation and
/// <see cref="ViewModels.MainViewModel"/> routing pipeline.
/// </summary>
public sealed class AppNavigationService : INavigationService
{
    /// <inheritdoc />
    public void Navigate(string route, bool ensureMainWindow = true, bool preferGoBack = false)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return;
        }

        if (ensureMainWindow)
        {
            WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.MainWindow, route));
        }
        else
        {
            WeakReferenceMessenger.Default.Send(new MainViewNavigateMessage(route, preferGoBack));
        }
    }

    /// <inheritdoc />
    public void Navigate(Type pageType, bool ensureMainWindow = true)
    {
        if (ensureMainWindow)
        {
            WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.MainWindow, pageType));
        }
        else
        {
            WeakReferenceMessenger.Default.Send(new MainViewNavigateMessage(pageType));
        }
    }

    /// <inheritdoc />
    public void NavigateEphemeral(Control view, bool ensureMainWindow = false)
    {
        if (ensureMainWindow)
        {
            WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.MainWindow, view));
        }
        else
        {
            WeakReferenceMessenger.Default.Send(new MainViewNavigateMessage(view));
        }
    }

    /// <inheritdoc />
    public void ShowMainWindow() =>
        WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.MainWindow));

    /// <inheritdoc />
    public void ShowChatWindow() =>
        WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.ChatWindow));
}
