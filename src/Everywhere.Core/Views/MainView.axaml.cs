using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Everywhere.Chat.Links;
using Everywhere.Common.Notification;
using Everywhere.Utilities;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Views;

public partial class MainView : ReactiveUserControl<MainViewModel>
{
    private readonly NotificationCenter _notificationCenter;
    private readonly ChatLinkInteraction? _linkInteraction;
    private IDisposable? _notificationWindow;
    private Window? _linkInteractionWindow;

    public MainView(IServiceProvider serviceProvider, NotificationCenter notificationCenter) : base(serviceProvider, disposeOnUnloaded: false)
    {
        _notificationCenter = notificationCenter;
        _linkInteraction = serviceProvider.GetService<ChatLinkInteraction>();
        InitializeComponent();

        AddHandler(PointerPressedEvent, HandleTunnelPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Bubble);
    }

    private void HandleTunnelPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled) return;

        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsXButton1Pressed && ViewModel.CanGoBack)
        {
            ViewModel.GoBack();
            e.Handled = true;
            return;
        }

        if (properties.IsXButton2Pressed && ViewModel.CanGoForward)
        {
            ViewModel.GoForward();
            e.Handled = true;
        }
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;

        var isBack = e is { Key: Key.BrowserBack, KeyModifiers: KeyModifiers.None } ||
                     (OperatingSystem.IsMacOS()
                         ? e is { Key: Key.OemOpenBrackets, KeyModifiers: KeyModifiers.Meta }
                         : e is { Key: Key.Left, KeyModifiers: KeyModifiers.Alt });
        if (isBack && ViewModel.CanGoBack)
        {
            ViewModel.GoBack();
            e.Handled = true;
            return;
        }

        var isForward = e is { Key: Key.BrowserForward, KeyModifiers: KeyModifiers.None } ||
                        (OperatingSystem.IsMacOS()
                            ? e is { Key: Key.OemCloseBrackets, KeyModifiers: KeyModifiers.Meta }
                            : e is { Key: Key.Right, KeyModifiers: KeyModifiers.Alt });
        if (isForward && ViewModel.CanGoForward)
        {
            ViewModel.GoForward();
            e.Handled = true;
        }
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        if (TopLevel.GetTopLevel(this) is not Window window) return;

        _notificationWindow = _notificationCenter.RegisterPopupWindow(window, NotificationWindows.Main);
        if (_linkInteraction is null) return;

        window.SetValue(ChatLinkInteraction.InteractionProperty, _linkInteraction);
        _linkInteractionWindow = window;
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        if (_linkInteractionWindow is { } window)
        {
            _linkInteractionWindow = null;
            window.ClearValue(ChatLinkInteraction.InteractionProperty);
        }

        DisposeHelper.DisposeToDefault(ref _notificationWindow);
        base.OnUnloaded(e);
    }
}
