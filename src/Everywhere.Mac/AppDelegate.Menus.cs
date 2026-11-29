using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Common;
using Everywhere.Interop;
using Everywhere.Messages;
using ZLinq;

namespace Everywhere.Mac;

public partial class AppDelegate : IDesktopIntegration
{
    private App? _app;
    private RelayCommand? _settingsCommand;
    private (NSMenu Menu, NSMenuItem StartChat, NSMenuItem ShowMainWindow)? _dockMenu;
    private bool _isReady;

    /// <inheritdoc />
    public void Initialize(App app)
    {
        Dispatcher.UIThread.VerifyAccess();
        _app = app;

        _settingsCommand = new RelayCommand(
            () =>
            {
                if (CanExecuteReadyCommand()) app.ShowSettings();
            },
            CanExecuteReadyCommand);

        var servicesMenu = new NativeMenu();
        servicesMenu.SetValue(GetIsServicesSubmenuProperty(null), true);
        var servicesItem = CreateMenuItem(LocaleKey.MacOS_AppMenu_Services);
        servicesItem.Menu = servicesMenu;

        var applicationMenu = new NativeMenu
        {
            CreateMenuItem(LocaleKey.MacOS_AppMenu_About, new RelayCommand(ShowAboutPanel)),
            new NativeMenuItemSeparator(),
            CreateMenuItem(CoreLocaleKey.Common_SettingsMenu, _settingsCommand, new KeyGesture(Key.OemComma, KeyModifiers.Meta)),
            new NativeMenuItemSeparator(),
            servicesItem,
            new NativeMenuItemSeparator(),
            CreateMenuItem(
                LocaleKey.MacOS_AppMenu_Hide,
                new RelayCommand(() => NSApplication.SharedApplication.Hide(null)),
                new KeyGesture(Key.H, KeyModifiers.Meta)),
            CreateMenuItem(
                LocaleKey.MacOS_AppMenu_HideOthers,
                new RelayCommand(() => NSApplication.SharedApplication.HideOtherApplications(null)),
                new KeyGesture(Key.H, KeyModifiers.Meta | KeyModifiers.Alt)),
            CreateMenuItem(
                LocaleKey.MacOS_AppMenu_ShowAll,
                new RelayCommand(() => NSApplication.SharedApplication.UnhideAllApplications(null))),
            new NativeMenuItemSeparator(),
            CreateMenuItem(
                CoreLocaleKey.Common_QuitEverywhere,
                new RelayCommand(() =>
                {
                    if (app.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.TryShutdown();
                }),
                new KeyGesture(Key.Q, KeyModifiers.Meta))
        };
        NativeMenu.SetMenu(app, applicationMenu);
    }

    /// <inheritdoc />
    public void EnableCommands()
    {
        Dispatcher.UIThread.VerifyAccess();
        _isReady = true;
        _settingsCommand?.NotifyCanExecuteChanged();
    }

    /// <inheritdoc />
    public override NSMenu ApplicationDockMenu(NSApplication sender)
    {
        if (_app is null) return base.ApplicationDockMenu(sender);

        var dock = _dockMenu ??= CreateDockMenu();
        var isEnabled = CanExecuteReadyCommand();
        dock.StartChat.Title = CoreLocaleKey.Common_StartChat.I18N();
        dock.StartChat.Enabled = isEnabled;
        dock.ShowMainWindow.Title = CoreLocaleKey.Common_ShowMainWindow.I18N();
        dock.ShowMainWindow.Enabled = isEnabled;
        return dock.Menu;
    }

    /// <inheritdoc />
    public override bool ApplicationShouldHandleReopen(NSApplication sender, bool hasVisibleWindows)
    {
        if (!_isReady ||
            _app is not { IsShuttingDown: false, ApplicationLifetime: IClassicDesktopStyleApplicationLifetime desktop } ||
            sender.ModalWindow is not null)
        {
            return true;
        }

        // Hiding the application or switching Spaces can remove its main window from the
        // on-screen list without hiding the Avalonia window. Let AppKit bring it forward.
        if (desktop.Windows.AsValueEnumerable()
            .Any(window => window is { IsVisible: true, ShowInTaskbar: true, Focusable: true } && window.WindowState != WindowState.Minimized))
        {
            return true;
        }

        // Include native panels (e.g. About) and sheets, but exclude passive overlays.
        if (hasVisibleWindows && HasVisibleWorkWindow(sender)) return true;

        // AppKit counts miniaturized windows as visible in the delegate argument.
        if (desktop.Windows.FirstOrDefault(window => window.WindowState == WindowState.Minimized) is { } minimized)
        {
            minimized.WindowState = WindowState.Normal;
            minimized.Activate();
            return false;
        }

        // A plain Dock click resumes the current chat without applying the new-chat preference.
        WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.ChatWindow));
        return false;
    }

    private bool CanExecuteReadyCommand() => _isReady && _app is { IsShuttingDown: false };

    private static NativeMenuItem CreateMenuItem(string localeKey, ICommand? command = null, KeyGesture? gesture = null)
    {
        return new NativeMenuItem
        {
            [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(localeKey).ToBinding(),
            Command = command,
            Gesture = gesture
        };
    }

    private (NSMenu Menu, NSMenuItem StartChat, NSMenuItem ShowMainWindow) CreateDockMenu()
    {
        var startChatItem = new NSMenuItem();
        startChatItem.Activated += (_, _) =>
        {
            if (CanExecuteReadyCommand()) WeakReferenceMessenger.Default.Send(new ActivateChatSessionMessage());
        };

        var showMainWindowItem = new NSMenuItem();
        showMainWindowItem.Activated += (_, _) =>
        {
            if (CanExecuteReadyCommand()) _app?.ShowMainWindow();
        };

        var menu = new NSMenu { AutoEnablesItems = false };
        menu.AddItem(startChatItem);
        menu.AddItem(showMainWindowItem);
        return (menu, startChatItem, showMainWindowItem);
    }

    private static void ShowAboutPanel()
    {
        using var releasesUrl = new NSUrl(LinkConstants.GitHubReleasesUri.AbsoluteUri);
        using var licensesUrl = new NSUrl(LinkConstants.GitHubOpenSourceLicensesUri.AbsoluteUri);
        using var releases = new NSAttributedString(
            CoreLocaleKey.AboutPage_WhatsNew.I18N(),
            new NSStringAttributes { LinkUrl = releasesUrl });
        using var licenses = new NSAttributedString(
            CoreLocaleKey.AboutPage_OpenSourceLicenses.I18N(),
            new NSStringAttributes { LinkUrl = licensesUrl });
        using var spacing = new NSAttributedString("   ");
        using var credits = new NSMutableAttributedString(releases);
        credits.Append(spacing);
        credits.Append(licenses);

        // Debug bundles can carry placeholder version strings.
        using var version = new NSString(App.Version);
        using var options = new NSMutableDictionary();
        options[NSAboutPanelOption.ApplicationVersion] = version;
        options[NSAboutPanelOption.Version] = NSString.Empty;
        options[NSAboutPanelOption.Credits] = credits;
        NSApplication.SharedApplication.OrderFrontStandardAboutPanelWithOptions(options);
    }

    private static bool HasVisibleWorkWindow(NSApplication app)
    {
        var hasWorkWindow = false;
        app.EnumerateWindows(
            NSWindowListOptions.OrderedFrontToBack,
            (window, ref stop) =>
            {
                if (!window.CanBecomeKeyWindow ||
                    window.StyleMask.HasFlag(NSWindowStyle.NonactivatingPanel) ||
                    window.CollectionBehavior.HasFlag(NSWindowCollectionBehavior.IgnoresCycle))
                {
                    return;
                }

                hasWorkWindow = true;
                stop = true;
            });
        return hasWorkWindow;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "IsServicesSubmenuProperty")]
    private static extern ref AttachedProperty<bool> GetIsServicesSubmenuProperty(
        [UnsafeAccessorType("Avalonia.Native.MacOSNativeMenuCommands, Avalonia.Native")] object? declaringType);
}
