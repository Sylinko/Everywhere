using Avalonia;
using Avalonia.Headless;
using Everywhere.Chat.Plugins;
using Everywhere.Cloud;
using Everywhere.CommandLine;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Extensions;
using Everywhere.Initialization;
using Everywhere.Interop;
using Everywhere.Linux.Automation;
using Everywhere.Linux.Chat.Plugins;
using Everywhere.Linux.Common;
using Everywhere.Linux.Desktop;
using Everywhere.Linux.Interop;
using Everywhere.Linux.Platform;
using Everywhere.Linux.ProcessIsolation;
using Everywhere.Modding;
using Everywhere.Modding.DevHost;
using Everywhere.Modding.Hosting.Sources;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ProcessIsolation.Hosting;
using Everywhere.ProcessIsolation.ModDevHost;
using Everywhere.ProcessIsolation.Roles;
using Everywhere.ProcessIsolation.Rpc;
using Everywhere.ProcessIsolation.Watchdog;
using Everywhere.StrategyEngine;
using Everywhere.TextSelection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Everywhere.Linux;

/// <summary>
/// Starts the Linux application and its isolated process roles.
/// </summary>
public static class Program
{
    /// <summary>
    /// Runs the requested process role and sets its exit code.
    /// </summary>
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--linux-update-download", var address, var destination, var maximumBytes])
        {
            Environment.ExitCode = LinuxUpdateDownload.RunAsync(address, destination, maximumBytes).GetAwaiter().GetResult();
            return;
        }

        if (args is ["update", .. var updateArguments])
        {
            Environment.ExitCode = LinuxUpdateCommand.RunAsync(updateArguments).GetAwaiter().GetResult();
            return;
        }

        NativeMessageBox.Register(LinuxNativeMessageBox.Show);
        NativeSecretStore.Initialize(new LinuxSecretStore());
        Environment.ExitCode = RunAsync(args).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--hyprland-shortcut", var pipeName, var registration])
        {
            await HyprlandInputHostSession.RelayAsync(pipeName, registration).ConfigureAwait(false);
            return 0;
        }

        if (args is ["--linux-primary-selection", var selectionPipe])
        {
            try
            {
                await PrimarySelectionMonitor.RelayAsync(selectionPipe, LinuxDesktopServices.Create().Compositor).ConfigureAwait(false);
                return 0;
            }
            catch (Exception exception) when (
                exception is IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                Log.Debug("The PRIMARY relay was discarded ({FailureType}).", exception.GetType().Name);
                return 1;
            }
        }

        var peerVerifier = new LinuxNamedPipePeerVerifier();
        switch (EverywhereCommandLine.Parse(args))
        {
            case HostsControlLaunchCommand hostsControl:
            {
                return await HostsControlRunner
                    .RunAsync(hostsControl.Command, DirectHostsControlPlatform.Instance, peerVerifier)
                    .ConfigureAwait(false);
            }
            case ProcessRoleHostLaunchCommand { Role: ProcessRole.Input } roleHost:
            {
                return await ProcessRoleHostRunner
                    .RunAsync(roleHost.Role, roleHost.RpcEndpointOverride, peerVerifier, LinuxDesktopServices.CreateInputHostSession)
                    .ConfigureAwait(false);
            }
            case ProcessRoleHostLaunchCommand { Role: ProcessRole.Automation } roleHost:
            {
                return await ProcessRoleHostRunner.RunAsync(
                        roleHost.Role,
                        roleHost.RpcEndpointOverride,
                        peerVerifier,
                        static () => LinuxDesktopServices.Create().CreateAutomationHostSession())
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

                    return await RunDevHostMainAsync(args, peerVerifier, modStartup, main.DevHost).ConfigureAwait(false);
                }
            }
            case MainAppLaunchCommand main:
            {
                // Claim before runtime initialization; Entrance disposes services and the lock before running post-exit hooks.
                var activationServer = ApplicationActivationEntrance.TryCreateServer(main.CallbackUrl, peerVerifier);
                if (activationServer is null)
                {
                    return await ApplicationActivationEntrance.SendToPrimaryAsync(main.CallbackUrl, peerVerifier).ConfigureAwait(false);
                }

                await using (Entrance.Initialize(activationServer))
                {
                    var modStartup = ModStartupSafety.Resolve(main.RequestedModLaunchMode, main.DevHost.IsDevHost);
                    if (modStartup.ShouldExit)
                    {
                        return 0;
                    }

                    return await RunMainAsync(args, activationServer, modStartup).ConfigureAwait(false);
                }
            }
            default:
            {
                throw new InvalidOperationException("Unsupported launch command.");
            }
        }
    }

    private static Task<int> RunMainAsync(string[] args, ApplicationActivationServer activationServer, ModStartupDecision modStartup)
    {
        var serviceProvider = ServiceLocator.Build(x =>
            ConfigureCommonServices(
                    LinuxDesktopServices.AddServices(x)
                        .AddSingleton(activationServer)
                        .AddSingleton(activationServer.Queue)
                        .AddSingleton<INamedPipePeerVerifier, LinuxNamedPipePeerVerifier>()
                        .AddProcessIsolation()
                        .AddWatchdogManager(),
                    modStartup,
                    devHostOptions: null)

                #region Initialize

                .AddAsyncInitializer<ChatWindowInitializer>()
                .AddAsyncInitializer<SoftwareUpdaterInitializer>()
                .AddAsyncInitializer<LinuxUriSchemeInitializer>()

            #endregion

        );

        return BuildAvaloniaApp(serviceProvider).RunClassicDesktopAsync(args);
    }

    private static Task<int> RunDevHostMainAsync(
        string[] args,
        INamedPipePeerVerifier peerVerifier,
        ModStartupDecision modStartup,
        ModDevHostRuntimeOptions devHostOptions
    )
    {
        var serviceProvider = ServiceLocator.Build(x =>
            ConfigureCommonServices(
                LinuxDesktopServices.AddDevHostServices(x, devHostOptions.IsHeadless)
                    .AddSingleton(peerVerifier)
                    .AddSingleton(devHostOptions)
                    .AddSingleton<ModDevHostRpcServer>()
                    .AddAsyncInitializer<ModDevHostRpcServer>()
                    .AddIsolatedProcessIsolation(),
                modStartup,
                devHostOptions));

        return BuildDevHostAvaloniaApp(serviceProvider, devHostOptions).RunClassicDesktopAsync(args);
    }

    private static IServiceCollection ConfigureCommonServices(
        IServiceCollection services,
        ModStartupDecision modStartup,
        ModDevHostRuntimeOptions? devHostOptions
    ) => services

        #region Basic

        .AddApplicationLogging()
        .AddSingleton<LinuxWindowHelper>()
        .AddSingleton<IWindowHelper>(sp => sp.GetRequiredService<LinuxWindowHelper>())
        .AddSingleton(sp =>
            sp.GetRequiredService<LinuxDesktopServices>().CreateScreenSelectionService(sp.GetRequiredService<INativeHelper>()))
        .AddSingleton<INativeHelper, LinuxNativeHelper>()
        .AddSingleton<ISystemMotionSettings, LinuxSystemMotionSettings>()
        .AddSingleton<ILinkFileOperations, LinkFileOperations>()
        .AddSingleton(sp => sp.GetRequiredService<LinuxDesktopServices>().CreateOverlayInputWatcher())
        .AddSingleton<IUpdateReleaseSource, LinuxUpdateReleaseSource>()
        .AddSingleton<ISoftwareUpdater>(sp => new SoftwareUpdater(
            sp.GetRequiredService<Settings>(),
            sp.GetRequiredService<IUpdateReleaseSource>(),
            null,
            sp.GetRequiredService<IFileDownloadService>(),
            sp.GetRequiredService<INativeHelper>(),
            sp.GetRequiredService<ILogger<SoftwareUpdater>>(),
            new ExternalUpdateGuidance("ew update", "sh")))
        .AddSettings()
        .ConfigureNetwork()
        .AddViewsAndViewModels()
        .AddDatabaseAndStorage()
        .AddCloudClient(isOffline: devHostOptions is { IsDevHost: true })
        .AddChatEssentials()
        .AddModding(new ModManagerOptions
        {
            LaunchMode = modStartup.LaunchMode,
            SafeModeReason = modStartup.SafeModeReason,
            InitialDevModPaths = devHostOptions?.DevModPaths ?? [],
            OnlyDevMods = devHostOptions?.OnlyDevMods ?? false
        })
        .AddSingleton<IModRepositorySource>(_ => EmbeddedModSource.FromAssembly(
            ModManager.BuiltInSourceId,
            typeof(Program).Assembly,
            "Everywhere.BuiltInMods",
            isSignatureRequired: false))
        .AddTextSelection()

        #endregion

        #region Chat Plugins

        .AddTransient<BuiltInChatPlugin, FdFindPlugin>()

        #endregion

        #region Strategy Engine

        .AddStrategyEngine();

        #endregion

    private static AppBuilder BuildDevHostAvaloniaApp(IServiceProvider serviceProvider, ModDevHostRuntimeOptions devHostOptions)
    {
        if (devHostOptions.IsHeadless)
        {
            return App.CreateBuilder(serviceProvider)
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia();
        }

        return BuildAvaloniaApp(serviceProvider);
    }

    private static AppBuilder BuildAvaloniaApp(IServiceProvider serviceProvider)
    {
        var desktop = serviceProvider.GetRequiredService<LinuxDesktopServices>();
        var builder = App.CreateBuilder(serviceProvider)
            .UsePlatformDetect()
            .With(new X11PlatformOptions { UseXShmFramebuffer = true });
        if (desktop.Kind != LinuxDesktopKind.X11)
        {
            builder = builder.UseWaylandWithFallback();
        }

        if (desktop.IsStandardWayland)
        {
            // Avalonia 12.1 recreates hidden Wayland surfaces without restoring
            // the no-decoration request. Keep client decorations consistent
            // across Hide/Show on desktops that offer server decorations.
#pragma warning disable AVALONIA_WAYLAND_FORCE_CSD
            builder = builder.With(new WaylandPlatformOptions { ForceDrawnDecorations = true });
#pragma warning restore AVALONIA_WAYLAND_FORCE_CSD
        }

        if (desktop.Kind != LinuxDesktopKind.Hyprland)
        {
            builder = builder.AfterSetup(_ => StandardDesktopWindowAppearance.InstallStyles());
        }

        return builder.AfterPlatformServicesSetup(_ =>
        {
            BetterBclLauncher.Shared = new LinuxDesktopLauncher(BetterBclLauncher.Shared);
            serviceProvider.GetRequiredService<LinuxDesktopServices>().InstallWindowingPlatform();
        });
    }
}
