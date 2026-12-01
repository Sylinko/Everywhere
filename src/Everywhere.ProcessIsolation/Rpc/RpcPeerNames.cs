namespace Everywhere.ProcessIsolation.Rpc;

/// <summary>Closed wire identities used by non-role RPC peers.</summary>
public static class RpcPeerNames
{
    /// <summary>Wire identity of a short-lived application activation client.</summary>
    public const string ApplicationActivation = "application-activation";

    /// <summary>Wire identity claimed by the short-lived Hosts controller.</summary>
    public const string HostsControl = "hosts-control";

    /// <summary>Wire identity claimed by the dedicated Watchdog process.</summary>
    public const string Watchdog = "watchdog";

    /// <summary>Wire identity claimed by an isolated mod dev host control client.</summary>
    public const string ModDevHostClient = "mod-dev-host-client";

    /// <summary>Wire identity claimed by an isolated mod dev host RPC server.</summary>
    public const string ModDevHostServer = "mod-dev-host-server";
}