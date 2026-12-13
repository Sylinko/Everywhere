using Avalonia;
using Avalonia.Headless;
using Everywhere.Cloud;
using Everywhere.CommandLine;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.Initialization;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.ModDevHost;
using Everywhere.ProcessIsolation.Roles;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Everywhere.Windows.Automation;
using Everywhere.Windows.Common;
using Everywhere.Windows.Initialization;
using Everywhere.Windows.Interop;
using Everywhere.Windows.ProcessIsolation;
using Everywhere.Windows.ProcessIsolation.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Serilog;

namespace Everywhere.Windows;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        NativeMessageBox.Register(WindowsNativeMessageBox.Show);
        NativeSecretStore.Initialize(new WindowsSecretStore());
        return RunAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(string[] args)
    {
        var hostsControlPlatform = new WindowsHostsControlPlatform();
        var peerVerifier = WindowsNamedPipePeerVerifier.Instance;

        switch (EverywhereCommandLine.Parse(args))
        {
            case HostsControlLaunchCommand hostsControl:
            {
                return await HostsControlRunner
                    .RunAsync(hostsControl.Command, hostsControlPlatform, peerVerifier)
                    .ConfigureAwait(false);
            }
            case ProcessRoleHostLaunchCommand roleHost:
            {
                return await (roleHost.Role is ProcessRole.Input ?
                        ProcessRoleHostRunner.RunAsync(
                            roleHost.Role,
                            roleHost.RpcEndpointOverride,
                            peerVerifier,
                            static () => new WindowsInputHostSession()) :
                        RunAutomationHostAsync(roleHost.RpcEndpointOverride, peerVerifier))
                    .ConfigureAwait(false);
            }
            case MainAppLaunchCommand { DevHost.IsDevHost: true } main:
            {
                await using (Entrance.Initialize(AsyncDisposable.Empty, isIsolated: true))
                {
                    var modStartup = ModStartupSafety.Resolve(main.RequestedModLaunchMode, isIsolated: true);
                    if (modStartup.ShouldExit)
                    {
                        return 0;
                    }

                    return await RunDevHostMainAsync(
                            args,
                            hostsControlPlatform,
                            peerVerifier,
                            modStartup,
                            main.DevHost)
                        .ConfigureAwait(false);
                }
            }
            case MainAppLaunchCommand main:
            {
                // Claim before runtime initialization; Entrance disposes services and the lock before running post-exit hooks.
                var activationServer = ApplicationActivationEntrance.TryCreateServer(main.CallbackUrl, peerVerifier);
                if (activationServer is null)
                {
                    // Login startup must not activate an already running Main. Primary window policy is unchanged.
                    if (main.IsAutorun) return 0;
                    return await ApplicationActivationEntrance.SendToPrimaryAsync(main.CallbackUrl, peerVerifier).ConfigureAwait(false);
                }

                await using (Entrance.Initialize(activationServer))
                {
                    var modStartup = ModStartupSafety.Resolve(main.RequestedModLaunchMode);
                    if (modStartup.ShouldExit)
                    {
                        return 0;
                    }

                    return await RunMainAsync(args, hostsControlPlatform, peerVerifier, activationServer, modStartup).ConfigureAwait(false);
                }
            }
            default:
            {
                throw new InvalidOperationException("Unsupported launch command.");
            }
        }
    }

    private static Task<int> RunAutomationHostAsync(string? rpcEndpointOverride, INamedPipePeerVerifier peerVerifier) => Task.Run(async () =>
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
        {
            throw new InvalidOperationException("The Windows Automation Host must run on an MTA thread.");
        }

        return await ProcessRoleHostRunner
            .RunAsync(ProcessRole.Automation, rpcEndpointOverride, peerVerifier, CreateAutomationHostSession)
            .ConfigureAwait(false);
    });

    private static IProcessRoleSession CreateAutomationHostSession()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.MTA)
        {
            throw new InvalidOperationException("The Windows Automation Host must initialize UI Automation on an MTA thread.");
        }

        return new AutomationHostSession(
            new WindowsVisualElementBackend(),
            new WindowsVisualPickerResolver(),
            new WindowsTextSelectionMonitorFactory());
    }

    private static Task<int> RunMainAsync(
        string[] args,
        WindowsHostsControlPlatform hostsControlPlatform,
        INamedPipePeerVerifier peerVerifier,
        ApplicationActivationServer activationServer,
        ModStartupDecision modStartup
    )
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("Avalonia must be initialized on an STA thread.");
        }

        var serviceProvider = ServiceLocator.Build(x => x

                #region Basic

                .AddApplicationLogging()
                .AddSingleton(activationServer)
                .AddSingleton<IHostsServiceModeManager>(hostsControlPlatform)
                .AddSingleton(peerVerifier)
                .AddProcessIsolation()
                .AddInputHostShortcutListener()
                .AddSingleton<WindowsScreenSelectionService>()
                .AddSingleton<IScreenSelectionService>(sp => sp.GetRequiredService<WindowsScreenSelectionService>())
                .AddSingleton<INativeHelper, NativeHelper>()
                .AddSingleton<ILinkFileOperations, LinkFileOperations>()
                .AddSingleton<IWindowHelper, WindowHelper>()
                .AddSingleton<IOverlayInputWatcher, OverlayInputWatcher>()
                .AddWindowsSoftwareUpdater()
                .AddSettings()
                .AddWatchdogManager()
                .ConfigureNetwork()
                .AddViewsAndViewModels()
                .AddDatabaseAndStorage()
                .AddCloudClient()
                .AddChatEssentials()
                .AddModding(
                    new ModManagerOptions
                    {
                        LaunchMode = modStartup.LaunchMode,
                        SafeModeReason = modStartup.SafeModeReason
                    })
                .AddSingleton<IModRepositorySource>(_ => EmbeddedModSource.FromAssembly(
                    ModManager.BuiltInSourceId,
                    typeof(Program).Assembly,
                    "Everywhere.BuiltInMods",
                    isSignatureRequired: false))
                .AddStrategyEngine()
                .AddTextSelection()

                #endregion

                #region Initialize

                .AddAsyncInitializer<ChatWindowInitializer>()
                .AddAsyncInitializer<SoftwareUpdaterInitializer>()
                .AddAsyncInitializer<ElevatedMainNotificationInitializer>()

            #endregion

        );

        RegisterUrlProtocol();
        return App.CreateBuilder(serviceProvider)
            .UsePlatformDetect()
            .With(new Win32PlatformOptions { UseCompositionSwapChain = true })
            .RunClassicDesktopAsync(args);
    }

    private static Task<int> RunDevHostMainAsync(
        string[] args,
        WindowsHostsControlPlatform hostsControlPlatform,
        INamedPipePeerVerifier peerVerifier,
        ModStartupDecision modStartup,
        ModDevHostRuntimeOptions devHostOptions
    )
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            throw new InvalidOperationException("Avalonia must be initialized on an STA thread.");
        }

        var serviceProvider = ServiceLocator.Build(x =>
        {
            x.AddApplicationLogging()
                .AddSingleton<IHostsServiceModeManager>(hostsControlPlatform)
                .AddSingleton(peerVerifier)
                .AddSingleton(devHostOptions)
                .AddSingleton<ModDevHostRpcServer>()
                .AddAsyncInitializer<ModDevHostRpcServer>()
                .AddIsolatedProcessIsolation()
                .AddSingleton<WindowsScreenSelectionService>()
                .AddSingleton<IScreenSelectionService>(sp => sp.GetRequiredService<WindowsScreenSelectionService>())
                .AddSingleton<INativeHelper, NativeHelper>()
                .AddSingleton<ILinkFileOperations, LinkFileOperations>()
                .AddSingleton<IWindowHelper, WindowHelper>()
                .AddSingleton<IOverlayInputWatcher, OverlayInputWatcher>()
                .AddWindowsSoftwareUpdater()
                .AddSettings()
                .ConfigureNetwork()
                .AddViewsAndViewModels()
                .AddDatabaseAndStorage()
                .AddCloudClient(isOffline: true)
                .AddChatEssentials()
                .AddModding(
                    new ModManagerOptions
                    {
                        LaunchMode = modStartup.LaunchMode,
                        SafeModeReason = modStartup.SafeModeReason,
                        InitialDevModPaths = devHostOptions.DevModPaths,
                        OnlyDevMods = devHostOptions.OnlyDevMods
                    })
                .AddSingleton<IModRepositorySource>(_ => EmbeddedModSource.FromAssembly(
                    ModManager.BuiltInSourceId,
                    typeof(Program).Assembly,
                    "Everywhere.BuiltInMods",
                    isSignatureRequired: false))
                .AddStrategyEngine()
                .AddTextSelection();
        });

        var builder = App.CreateBuilder(serviceProvider);
        builder = devHostOptions.IsHeadless ?
            builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia() :
            builder.UsePlatformDetect().With(new Win32PlatformOptions { UseCompositionSwapChain = true });

        return builder.RunClassicDesktopAsync(args);
    }

    private static IServiceCollection AddWindowsSoftwareUpdater(this IServiceCollection services) =>
        services
            .AddSingleton<IUpdateReleaseSource, WindowsUpdateReleaseSource>()
            .AddSingleton<ISoftwareUpdater>(sp =>
            {
                var nativeHelper = sp.GetRequiredService<INativeHelper>();
                var isScoop = string.Equals(
                    nativeHelper.DistributionChannel,
                    DistributionChannels.Scoop,
                    StringComparison.OrdinalIgnoreCase);

                // Scoop-managed copies omit IPlatformUpdateHandler and advertise Scoop's update command instead.
                return new SoftwareUpdater(
                    sp.GetRequiredService<Settings>(),
                    sp.GetRequiredService<IUpdateReleaseSource>(),
                    isScoop ? null : new WindowsUpdateHandler(),
                    sp.GetRequiredService<IFileDownloadService>(),
                    nativeHelper,
                    sp.GetRequiredService<ILogger<SoftwareUpdater>>(),
                    isScoop ? new ExternalUpdateGuidance("scoop update everywhere", "powershell") : null);
            });

    /// <summary>
    /// Register the "sylinko-everywhere" protocol handler in Registry
    /// </summary>
    private static void RegisterUrlProtocol()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return;

            const string CommandKeyPath = $@"Software\Classes\{UrlProtocolCallbackMessage.Scheme}";
            const string CommandSubPath = @"shell\open\command";
            var command = $"\"{exePath}\" \"%1\"";

            using (var existingKey = Registry.CurrentUser.OpenSubKey($@"{CommandKeyPath}\{CommandSubPath}", writable: false))
            {
                if (existingKey?.GetValue(null) is string existingValue && existingValue == command)
                {
                    return;
                }
            }

            using var registry = Registry.CurrentUser.CreateSubKey(CommandKeyPath);
            registry.SetValue(null, "URL: Sylinko Everywhere Protocol");
            registry.SetValue("URL Protocol", string.Empty);

            using var commandKey = registry.CreateSubKey(CommandSubPath);
            commandKey.SetValue(null, command);
        }
        catch (Exception ex)
        {
            Log.ForContext(typeof(Program)).Error(ex, "Failed to register URL protocol");
        }
    }
}
