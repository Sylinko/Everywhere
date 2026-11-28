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

    /// <summary>Wire identity claimed by an isolated mod test host control client.</summary>
    public const string ModTestHostClient = "mod-test-host-client";

    /// <summary>Wire identity claimed by an isolated mod test host RPC server.</summary>
    public const string ModTestHostServer = "mod-test-host-server";
}