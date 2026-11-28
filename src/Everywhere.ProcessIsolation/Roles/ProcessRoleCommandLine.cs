namespace Everywhere.ProcessIsolation.Roles;

/// <summary>Short-lived controller operations accepted by <c>--hosts-control</c>.</summary>
public enum HostsControlOperation
{
    /// <summary>Request service-mode launch of both fixed Host roles.</summary>
    Start,

    /// <summary>Request bounded shutdown of the running Host roles.</summary>
    Stop,

    /// <summary>Request normal Main shutdown and wait for the application process to exit.</summary>
    Shutdown,

    /// <summary>Install or repair the Windows Hosts Control task.</summary>
    Install,

    /// <summary>Remove the Windows Hosts Control task.</summary>
    Uninstall,

    /// <summary>Launch the fixed Host roles directly at the controller's current integrity level.</summary>
    Launch
}

/// <summary>Validated command accepted by the short-lived Hosts controller.</summary>
/// <param name="Operation">Fixed operation to execute.</param>
/// <param name="ShouldReplaceExisting">Whether the caller has authorized replacement of another task owner.</param>
public sealed record HostsControlCommand(
    HostsControlOperation Operation,
    bool ShouldReplaceExisting = false
);

/// <summary>
/// Shared CLI switch names consumed by isolated Host launch and unified command-line parsing in <c>Everywhere.Core</c>.
/// </summary>
public static class ProcessRoleCommandLine
{
    /// <summary>Option selecting the process role (<c>main</c>, <c>input</c>, or <c>automation</c>).</summary>
    public const string RoleOption = "--process-role";

    /// <summary>Option selecting a short-lived Hosts control operation.</summary>
    public const string HostsControlOption = "--hosts-control";

    /// <summary>Option specifying an explicit RPC endpoint override for a non-Main Host role.</summary>
    public const string RpcEndpointOption = "--rpc-endpoint";

    /// <summary>Switch authorizing replacement of an existing Hosts Control installation.</summary>
    public const string ReplaceExistingOption = "--replace-existing";
}
