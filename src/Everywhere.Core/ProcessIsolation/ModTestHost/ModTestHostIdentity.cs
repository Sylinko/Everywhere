using System.Reflection;
using Everywhere.ProcessIsolation.Rpc;

namespace Everywhere.ProcessIsolation.ModTestHost;

/// <summary>
/// Builds handshake identities anchored to <c>Everywhere.Core</c> so both the desktop executable
/// and test runners sharing the same build pass RPC handshake verification cleanly.
/// </summary>
internal static class ModTestHostIdentity
{
    public static RpcHandshakeIdentity CreateCurrent(string wireName)
    {
        var assembly = typeof(ModTestHostIdentity).Assembly;
        var informationalVersion =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
            assembly.GetName().Version?.ToString() ??
            throw new InvalidOperationException("Everywhere.Core assembly has no informational version.");

        return new RpcHandshakeIdentity
        {
            AssemblyInformationalVersion = informationalVersion,
            WireName = wireName,
            ProcessId = Environment.ProcessId,
            DesktopSessionId = RpcRuntimeIdentity.GetDesktopSessionId()
        };
    }
}
