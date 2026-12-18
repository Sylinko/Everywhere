using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Configuration.Engine;
using Everywhere.Extensions;
using Everywhere.I18N;
using Everywhere.Modding.Abstractions;
using Everywhere.Mods.Api.Internal;
using Everywhere.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Everywhere.Mods.Api;

/// <summary>
/// Entry point for the official <c>everywhere.api</c> built-in mod, exposing standard Chat UI
/// extensibility registries, Chrome-style extension overflow management, and reversible slot APIs.
/// </summary>
public sealed class ApiMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private SettingsEngine<ApiSettings>? _settings;
    private IAsyncDisposable? _settingsRegistration;
    private ChatUICoordinator? _coordinator;
    private ApiSettings? _settingsInstance;

    /// <inheritdoc />
    public async ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;

        context.Register(
            LocaleManager.RegisterProvider(
                typeof(ApiMod).Assembly,
                static () => new ResourceManagerLocaleResourceProvider(
                    "Everywhere.Mods.Api.I18N.Strings",
                    typeof(ApiMod).Assembly)));

        var settings = new ApiSettings();
        _settings = await context.OpenSettingsAsync(
                settings,
                new SemanticVersion(1),
                ApiSettingsJsonSerializerContext.Default.Options,
                new ApiSettingsDescriptors(),
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        _settingsInstance = settings;

        var coordinator = new ChatUICoordinator(settings, SaveSettings);
        _coordinator = coordinator;
        settings.ExtensionSnapshotProvider = coordinator.GetExtensionSettingsSnapshots;
        settings.SetExtensionPinnedHandler = coordinator.SetExtensionPinned;
        settings.ResetPinsHandler = coordinator.ResetExtensionPins;
        settings.SlotRuleSnapshotProvider = coordinator.GetSlotRuleSnapshots;
        settings.PropertyChanged += HandleSettingsPropertyChanged;

        await Dispatcher.UIThread.InvokeAsync(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var chatWindow = context.Services.GetService<ChatWindow>();
                coordinator.AttachWindowOnUIThread(chatWindow);
                EverywhereApi.SetActive(coordinator);
            },
            DispatcherPriority.Normal,
            cancellationToken).GetTask().ConfigureAwait(false);

        if (context.Services.GetService<IModSettingsRegistry>() is { } settingsRegistry)
        {
            _settingsRegistration = settingsRegistry.Register(context, () => settings.SettingsItems);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            EverywhereApi.SetActive(null);

            if (_settingsRegistration is { } settingsRegistration)
            {
                await settingsRegistration.DisposeAsync().ConfigureAwait(false);
            }

            if (_settingsInstance is { } settingsInstance)
            {
                settingsInstance.PropertyChanged -= HandleSettingsPropertyChanged;
                settingsInstance.ExtensionSnapshotProvider = null;
                settingsInstance.SetExtensionPinnedHandler = null;
                settingsInstance.ResetPinsHandler = null;
                settingsInstance.SlotRuleSnapshotProvider = null;
            }

            if (_coordinator is { } coordinator)
            {
                var isProcessExit = _context?.StopReason == ModStopReason.Exit;
                if (isProcessExit)
                {
                    if (Dispatcher.UIThread.CheckAccess())
                    {
                        coordinator.DisposeOnUIThread(isProcessExit: true);
                    }
                }
                else if (Dispatcher.UIThread.CheckAccess())
                {
                    coordinator.DisposeOnUIThread(isProcessExit: false);
                }
                else if (Application.Current is not null)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => coordinator.DisposeOnUIThread(isProcessExit: false));
                }
            }
        }
        finally
        {
            if (_settings is not null)
            {
                await _settings.DisposeAsync().ConfigureAwait(false);
            }

            _settings = null;
            _settingsInstance = null;
            _settingsRegistration = null;
            _coordinator = null;
            _context = null;
        }
    }

    private void SaveSettings()
    {
        _settings?.Storage.FlushAsync().Detach();
    }

    private void HandleSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ApiSettings.ShouldAutoOpenRightSidebarInExpanded) && _coordinator is { } coordinator)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (coordinator.Morphology == ChatWindowMorphology.Expanded)
                {
                    coordinator.SetRightSidebarOpened(_settingsInstance?.ShouldAutoOpenRightSidebarInExpanded is true);
                }
            });
        }
    }
}
