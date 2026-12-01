using Everywhere.ProcessIsolation.Rpc;

namespace Everywhere.ProcessIsolation.ModDevHost;

/// <summary>
/// Control and inspection RPC contract exposed by an isolated mod dev host process.
/// </summary>
[RpcContract(0x0300)]
public interface IModDevHostRpc
{
    /// <summary>Returns host readiness, mod states, and host diagnostics.</summary>
    [RpcMethod(1)]
    ValueTask<DevHostStatusResponse> GetStatusAsync(
        GetDevHostStatusRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Imports, reloads, enables, disables, or uninstalls a mod inside the dev host.</summary>
    [RpcMethod(2)]
    ValueTask<DevHostModOperationResponse> ManageModAsync(
        DevHostManageModRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Requests graceful shutdown of the isolated dev host.</summary>
    [RpcMethod(3)]
    ValueTask<RpcAck> ShutdownAsync(
        DevHostShutdownRequest request,
        CancellationToken cancellationToken = default);
}
