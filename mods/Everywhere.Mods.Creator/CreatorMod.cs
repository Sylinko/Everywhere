using Avalonia.Threading;
using Everywhere.Chat.Plugins;
using Everywhere.I18N;
using Everywhere.Modding;
using Everywhere.Modding.Abstractions;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Toolchain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Everywhere.Mods.Creator;

/// <summary>
/// Registers the developer-facing <see cref="CreatorChatPlugin"/> and ensures clean reversal on mod unload or exit.
/// </summary>
public sealed class CreatorMod : IMod, IAsyncDisposable
{
    private IModContext? _context;
    private CreatorChatPlugin? _plugin;
    private IAsyncDisposable? _pluginRegistration;

    /// <inheritdoc />
    public ValueTask InitializeAsync(IModContext context, CancellationToken cancellationToken)
    {
        _context = context;
        context.Register(
            LocaleManager.RegisterProvider(
                typeof(CreatorMod).Assembly,
                static () => new ResourceManagerLocaleResourceProvider(
                    "Everywhere.Mods.Creator.I18N.Strings",
                    typeof(CreatorMod).Assembly)));

        var toolchain = context.Services.GetRequiredService<DotNetSdkToolchain>();
        var devHostService = context.Services.GetRequiredService<IModDevHostService>();
        var modManager = context.Services.GetRequiredService<IModManager>();
        var logger = context.Services.GetRequiredService<ILoggerFactory>().CreateLogger(context.ModId);

        _plugin = new CreatorChatPlugin(toolchain, devHostService, modManager, logger);
        _pluginRegistration = context.Services.GetRequiredService<IChatPluginManager>().RegisterChatPlugin(_plugin);
        context.Register(_pluginRegistration);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_pluginRegistration is { } pluginRegistration)
            {
                if (_context?.StopReason == ModStopReason.Exit)
                {
                    // Process exit must not wait for a dispatcher that may already have stopped.
                    await pluginRegistration.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    // Remove discovery on the UI thread so the tools page detaches cleanly before ALC collection.
                    await Dispatcher.UIThread.InvokeAsync(async () => await pluginRegistration.DisposeAsync());
                }
            }

            _plugin?.Dispose();
        }
        finally
        {
            _pluginRegistration = null;
            _plugin = null;
            _context = null;
        }
    }
}
