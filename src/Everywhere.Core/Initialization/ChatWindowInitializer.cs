using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Automation;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.TextSelection;
using Everywhere.Utilities;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShadUI;

namespace Everywhere.Initialization;

/// <summary>
/// Initializes the chat window hotkey listener and preloads the chat window.
/// </summary>
public sealed class ChatWindowInitializer : IAsyncInitializer, IDisposable
{
    private readonly IServiceProvider _serviceProvider;
    private readonly Settings _settings;
    private readonly IShortcutListener _shortcutListener;
    private readonly ChatVisualService _chatVisualService;
    private readonly ILogger<ChatWindowInitializer> _logger;
    private readonly Lock _syncLock = new();
    private readonly CompositeDisposable _disposables = new();

    private int _isResolvingChatWindowShortcut;

    /// <summary>
    /// Initializes the chat window hotkey listener and preloads the chat window.
    /// </summary>
    /// <param name="serviceProvider"></param>
    /// <param name="settings"></param>
    /// <param name="shortcutListener"></param>
    /// <param name="chatVisualService"></param>
    /// <param name="logger"></param>
    public ChatWindowInitializer(
        IServiceProvider serviceProvider,
        Settings settings,
        IShortcutListener shortcutListener,
        ChatVisualService chatVisualService,
        ILogger<ChatWindowInitializer> logger)
    {
        _serviceProvider = serviceProvider;
        _settings = settings;
        _shortcutListener = shortcutListener;
        _chatVisualService = chatVisualService;
        _logger = logger;
    }

    #region IAsyncInitializer

    /// <inheritdoc />
    static AsyncInitializerIndex IAsyncInitializer.Index => AsyncInitializerIndex.Startup;

    /// <inheritdoc />
    Task IAsyncInitializer.InitializeAsync(CancellationToken cancellationToken)
    {
        return Dispatcher.UIThread.InvokeAsync(
            () => InitializeWindow(cancellationToken),
            DispatcherPriority.Normal,
            cancellationToken).GetTask();
    }

    #endregion

    private void InitializeWindow(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var chatWindow = _serviceProvider.GetRequiredService<ChatWindow>();
        var chatWindowViewModel = chatWindow.ViewModel;
        var chatWindowHandle = chatWindow.TryGetPlatformHandle()?.Handle ?? 0;

        // Preload ChatWindow to avoid delay on first open
        chatWindow.Initialize();

        var watcher = _serviceProvider.GetRequiredService<ITextSelectionWatcher>();
        _disposables.Add(watcher.Subscribe(chatWindowViewModel));
        watcher.RestorationRejected += HandleTextSelectionRestorationRejected;
        _disposables.Add(Disposable.Create(() => watcher.RestorationRejected -= HandleTextSelectionRestorationRejected));
        var selectionController = _serviceProvider.GetRequiredService<TextSelectionController>();
        watcher.RestoreState(selectionController.IsMonitoringRequested, _settings.TextSelection.CreateMonitoringConfiguration());

        InitializeShortcut(
            _settings.Shortcut.ChatWindow,
            (shortcut, ref subscription) => RegisterChatWindowShortcut(chatWindow, chatWindowHandle, shortcut, ref subscription));
        InitializeShortcut(
            _settings.Shortcut.PickVisualElement,
            (shortcut, ref subscription) => RegisterPickElementShortcut(chatWindowViewModel, shortcut, ref subscription));
        InitializeShortcut(
            _settings.Shortcut.TakeScreenshot,
            (shortcut, ref subscription) => RegisterScreenshotShortcut(chatWindowViewModel, shortcut, ref subscription));
    }

    /// <summary>
    /// Removes settings handlers and native shortcuts without dispatching back to a closed UI loop.
    /// </summary>
    public void Dispose() => _disposables.Dispose();

    private delegate void CompositeKeyboardShortcutRegister(KeyboardShortcut shortcut, ref IDisposable? subscription);

    private static void HandleTextSelectionRestorationRejected(TextSelectionMonitoringControlResult result)
    {
        Dispatcher.UIThread.PostOnDemand(() => ToastManager.Error(
            LocaleKey.Common_Error.I18N(),
            result.Message?.ToString() ?? LocaleKey.ChatWindowSettings_TextSelectionMonitoring_SetupFailed.I18N()));
    }

    private void InitializeShortcut(CompositeKeyboardShortcut shortcut, CompositeKeyboardShortcutRegister register)
    {
        IDisposable? mainSubscription = null, alternativeSubscription = null;

        shortcut.PropertyChanged += HandleShortcutChanged;
        _disposables.Add(
            Disposable.Create(() =>
            {
                shortcut.PropertyChanged -= HandleShortcutChanged;
                using (_syncLock.EnterScope())
                {
                    DisposeHelper.DisposeToDefault(ref mainSubscription);
                    DisposeHelper.DisposeToDefault(ref alternativeSubscription);
                }
            }));

        if (shortcut.IsEnabled) RegisterAll();

        void HandleShortcutChanged(object? sender, PropertyChangedEventArgs args)
        {
            switch (args.PropertyName)
            {
                case nameof(CompositeKeyboardShortcut.IsEnabled):
                {
                    if (shortcut.IsEnabled) RegisterAll();
                    else
                    {
                        using (_syncLock.EnterScope())
                        {
                            // ReSharper disable once AccessToModifiedClosure
                            DisposeHelper.DisposeToDefault(ref mainSubscription);
                            // ReSharper disable once AccessToModifiedClosure
                            DisposeHelper.DisposeToDefault(ref alternativeSubscription);
                        }
                    }

                    break;
                }
                case nameof(CompositeKeyboardShortcut.Main) when shortcut.IsEnabled:
                {
                    // ReSharper disable once AccessToModifiedClosure
                    register(shortcut.Main, ref mainSubscription);
                    break;
                }
                case nameof(CompositeKeyboardShortcut.Alternative) when shortcut.IsEnabled:
                {
                    // ReSharper disable once AccessToModifiedClosure
                    register(shortcut.Alternative, ref alternativeSubscription);
                    break;
                }
            }
        }

        void RegisterAll()
        {
            // ReSharper disable once AccessToModifiedClosure
            if (shortcut.Main.IsValid) register(shortcut.Main, ref mainSubscription);
            // ReSharper disable once AccessToModifiedClosure
            if (shortcut.Alternative.IsValid) register(shortcut.Alternative, ref alternativeSubscription);
        }
    }

    private void RegisterChatWindowShortcut(ChatWindow chatWindow, nint chatWindowHandle, KeyboardShortcut shortcut, ref IDisposable? subscription)
    {
        RegisterShortcutListener(
            shortcut,
            () =>
            {
                if (Interlocked.CompareExchange(ref _isResolvingChatWindowShortcut, 1, 0) != 0) return;

                ResolveChatWindowTargetAsync(chatWindow, chatWindowHandle).Detach(_logger.ToExceptionHandler());
            },
            ref subscription);
    }

    private async Task ResolveChatWindowTargetAsync(ChatWindow chatWindow, nint chatWindowHandle)
    {
        try
        {
#if LINUX
            // Avalonia exposes an X11 XID while Automation uses an opaque Hyprland
            // address. Use the owned UI's focus state instead of comparing those IDs.
            var isChatWindowFocused = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!chatWindow.IsVisible || !chatWindow.IsActive)
                {
                    return false;
                }
                WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
                return true;
            });
            if (isChatWindowFocused)
            {
                return;
            }
#endif
            VisualElementLocator? targetLocator;
            nint? nativeWindowHandle;
            try
            {
                var query = new VisualElementQueryRequest(VisualElementFields.NativeWindowHandle | VisualElementFields.ProcessId, 0);
                var snapshot = await _chatVisualService.ObserveElementAsync(VisualElementLocator.Focused, query: query);
                if (snapshot is { } focusedSnapshot)
                {
                    targetLocator = VisualElementLocator.Focused;
                    nativeWindowHandle = focusedSnapshot.NativeWindowHandle;
                    if (focusedSnapshot.ProcessId == Environment.ProcessId)
                    {
                        targetLocator = null;
                    }
                }
                else
                {
                    var pointerSnapshot = await _chatVisualService.ObserveElementAsync(
                        VisualElementLocator.Pointer,
                        VisualElementResolution.TopLevel,
                        query);
                    nativeWindowHandle = pointerSnapshot?.NativeWindowHandle;
                    targetLocator = nativeWindowHandle is > 0 and var handle ? VisualElementLocator.FromNativeWindow(handle) : null;
                    if (pointerSnapshot?.ProcessId == Environment.ProcessId)
                    {
                        targetLocator = null;
                    }
                }

                if (chatWindowHandle == nativeWindowHandle) targetLocator = null;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Failed to resolve the visual target for the chat-window shortcut.");
                targetLocator = null;
                nativeWindowHandle = null;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (chatWindow.IsVisible && chatWindowHandle == nativeWindowHandle)
                {
                    WeakReferenceMessenger.Default.Send(new CloakChatWindowMessage(true));
                }
                else
                {
                    WeakReferenceMessenger.Default.Send(new ActivateChatSessionMessage(targetLocator));
                }
            });
        }
        finally
        {
            Volatile.Write(ref _isResolvingChatWindowShortcut, 0);
        }
    }

    private void RegisterPickElementShortcut(ChatWindowViewModel chatWindowViewModel, KeyboardShortcut shortcut, ref IDisposable? subscription)
    {
        RegisterShortcutListener(
            shortcut,
            () => Dispatcher.UIThread.Post(() => chatWindowViewModel.PickVisualElementCommand.Execute(null)),
            ref subscription);
    }

    private void RegisterScreenshotShortcut(ChatWindowViewModel chatWindowViewModel, KeyboardShortcut shortcut, ref IDisposable? subscription)
    {
        RegisterShortcutListener(
            shortcut,
            () => Dispatcher.UIThread.Post(() => chatWindowViewModel.TakeScreenshotCommand.Execute(null)),
            ref subscription);
    }

    private void RegisterShortcutListener(KeyboardShortcut shortcut, Action callback, ref IDisposable? subscription)
    {
        using var _ = _syncLock.EnterScope();

        DisposeHelper.DisposeToDefault(ref subscription);
        if (!shortcut.IsValid) return;

        try
        {
            subscription = _shortcutListener.Register(shortcut, callback);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register shortcut {Shortcut}", shortcut);
        }
    }
}