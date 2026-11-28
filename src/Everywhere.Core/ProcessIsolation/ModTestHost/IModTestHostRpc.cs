using Everywhere.ProcessIsolation.Rpc;

namespace Everywhere.ProcessIsolation.ModTestHost;

/// <summary>
/// Control and inspection RPC contract exposed by an isolated mod test host process.
/// </summary>
[RpcContract(0x0300)]
public interface IModTestHostRpc
{
    /// <summary>Returns host readiness, mod states, and host diagnostics.</summary>
    [RpcMethod(1)]
    ValueTask<TestHostStatusResponse> GetStatusAsync(
        GetTestHostStatusRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Imports, reloads, enables, disables, or uninstalls a mod inside the test host.</summary>
    [RpcMethod(3)]
    ValueTask<TestHostModOperationResponse> ManageModAsync(
        TestHostManageModRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Lists open top-level Avalonia windows inside the test host.</summary>
    [RpcMethod(4)]
    ValueTask<TestHostWindowsResponse> ListWindowsAsync(
        TestHostListWindowsRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Opens the main window and navigates to a route or mod page.</summary>
    [RpcMethod(5)]
    ValueTask<TestHostOpenPageResponse> OpenPageAsync(
        TestHostOpenPageRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Snapshots a bounded Avalonia visual tree from a window.</summary>
    [RpcMethod(6)]
    ValueTask<TestHostVisualTreeResponse> GetVisualTreeAsync(
        TestHostVisualTreeRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Renders a window to PNG bytes via Skia.</summary>
    [RpcMethod(7)]
    ValueTask<TestHostScreenshotResponse> CaptureScreenshotAsync(
        TestHostScreenshotRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Executes a basic UI click or text input against the target window.</summary>
    [RpcMethod(8)]
    ValueTask<TestHostInteractResponse> InteractUiAsync(
        TestHostInteractRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Requests graceful shutdown of the isolated test host.</summary>
    [RpcMethod(9)]
    ValueTask<RpcAck> ShutdownAsync(
        TestHostShutdownRequest request,
        CancellationToken cancellationToken = default);
}
