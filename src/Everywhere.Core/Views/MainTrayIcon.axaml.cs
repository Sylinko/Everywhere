using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Messages;
using Everywhere.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Views;

public sealed partial class MainTrayIcon : TrayIcon
{
    private readonly App _app;
    private readonly ShortcutSettings _shortcutSettings;
    private readonly DebounceExecutor<MainTrayIcon, DispatcherTimerImpl> _trayIconClickedDebounce;
    private int _trayIconClickCount;

    public MainTrayIcon(App app, IServiceProvider serviceProvider)
    {
        _app = app;
        _shortcutSettings = serviceProvider.GetRequiredService<Settings>().Shortcut;

        _trayIconClickedDebounce = new DebounceExecutor<MainTrayIcon, DispatcherTimerImpl>(
            () => this,
            static sender =>
            {
                if (sender._trayIconClickCount >= 2) sender.ShowMainWindow();
                else RevealChatWindow();

                sender._trayIconClickCount = 0;
            },
            TimeSpan.FromMilliseconds(300)
        );

        AvaloniaXamlLoader.Load(this);
        InitializeMenuItems();
    }

    private void InitializeMenuItems()
    {
        Menu =
        [
            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(LocaleKey.Common_StartChat).ToBinding(),
                Command = StartChatCommand
            },

            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(LocaleKey.Common_ShowMainWindow).ToBinding(),
                Command = ShowMainWindowCommand
            },
        ];

#if DEBUG
        Menu.Items.Add(
            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(LocaleKey.MainTrayIcon_Menu_OpenDebugWindow).ToBinding(),
                Command = ShowDebugWindowCommand
            });
#endif

        Menu.Items.Add(new NativeMenuItemSeparator());
        Menu.Items.Add(
            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(LocaleKey.MainTrayIcon_UseChatShortcut).ToBinding(),
                [!NativeMenuItem.IsCheckedProperty] = CompiledBinding.Create(
                    (CompositeKeyboardShortcut shortcut) => shortcut.IsEnabled,
                    source: _shortcutSettings.ChatWindow,
                    mode: BindingMode.OneWay),
                Command = new RelayCommand(() => _shortcutSettings.ChatWindow.IsEnabled = !_shortcutSettings.ChatWindow.IsEnabled),
                ToggleType = MenuItemToggleType.CheckBox,
            });

#if MACOS
        Menu.Items.Add(
            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(LocaleKey.Common_SettingsMenu).ToBinding(),
                Command = new RelayCommand(_app.ShowSettings)
            });
        const string quitKey = LocaleKey.Common_QuitEverywhere;
#else
        const string quitKey = LocaleKey.MainTrayIcon_Menu_Exit;
#endif
        Menu.Items.Add(new NativeMenuItemSeparator());
        Menu.Items.Add(
            new NativeMenuItem
            {
                [!NativeMenuItem.HeaderProperty] = new DynamicLocaleKey(quitKey).ToBinding(),
                Command = ExitCommand
            });
    }

    private void HandleTrayIconClicked(object? sender, EventArgs e)
    {
        _trayIconClickCount++;
        if (_trayIconClickCount >= 2)
        {
            // Double click detected, open main window immediately.
            ShowMainWindow();
            _trayIconClickCount = 0;
            _trayIconClickedDebounce.Cancel();
        }
        else
        {
            // Start or reset the debounce timer for single click.
            _trayIconClickedDebounce.Trigger();
        }
    }

    // Match macOS Dock click and single-instance reactivation: resume the current chat without starting a new one.
    private static void RevealChatWindow() =>
        WeakReferenceMessenger.Default.Send<ApplicationMessage>(new ShowWindowMessage(ShowWindowMessage.ChatWindow));

    [RelayCommand]
    private static void StartChat() =>
        WeakReferenceMessenger.Default.Send(new ActivateChatSessionMessage());

    [RelayCommand]
    private void ShowMainWindow() => _app.ShowMainWindow();

    [RelayCommand]
    private void ShowDebugWindow() => _app.ShowDebugWindow();

    [RelayCommand]
    private void Exit() => _app.Shutdown();
}