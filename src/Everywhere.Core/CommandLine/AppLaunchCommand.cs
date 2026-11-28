using Everywhere.Modding;
using Everywhere.Modding.TestHost;
using Everywhere.ProcessIsolation.Roles;

namespace Everywhere.CommandLine;

/// <summary>
/// Represents the validated startup target produced by parsing process command-line arguments.
/// </summary>
public abstract record AppLaunchCommand;

/// <summary>
/// Requests execution of a short-lived <c>--hosts-control</c> controller command.
/// </summary>
public sealed record HostsControlLaunchCommand(HostsControlCommand Command) : AppLaunchCommand;

/// <summary>
/// Requests hosting a non-Main isolated worker role (<see cref="ProcessRole.Input"/> or <see cref="ProcessRole.Automation"/>).
/// </summary>
public sealed record ProcessRoleHostLaunchCommand(
    ProcessRole Role,
    string? RpcEndpointOverride
) : AppLaunchCommand;

/// <summary>
/// Requests normal or isolated desktop application startup.
/// </summary>
public sealed record MainAppLaunchCommand(
    bool IsAutorun,
    string? CallbackUrl,
    ModLaunchMode? RequestedModLaunchMode,
    ModTestHostRuntimeOptions TestHost
) : AppLaunchCommand;
