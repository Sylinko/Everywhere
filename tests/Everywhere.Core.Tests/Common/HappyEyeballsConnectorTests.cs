using System.Net;
using System.Net.Sockets;
using Everywhere.Common;

namespace Everywhere.Core.Tests.Common;

/// <summary>
/// Protects PR #562 contracts: falling back to the next address when the preferred family fails or stalls,
/// and reporting <see cref="SocketError.ConnectionRefused"/> (rather than a DNS error) when the target
/// service is down so localized network error mapping remains accurate.
/// </summary>
[TestFixture]
public sealed class HappyEyeballsConnectorTests
{
    [Test]
    public async Task ConnectAsync_WhenPreferredAddressRefuses_ConnectsToNextAddress()
    {
        Assume.That(Socket.OSSupportsIPv4 && Socket.OSSupportsIPv6, Is.True);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = await HappyEyeballsConnector.ConnectAsync([IPAddress.IPv6Loopback, IPAddress.Loopback], port, cts.Token);

        if (socket.RemoteEndPoint is not IPEndPoint remoteEndPoint)
        {
            Assert.Fail($"Expected an IPEndPoint remote endpoint, got {socket.RemoteEndPoint}.");
            return;
        }

        var remoteAddress = remoteEndPoint.Address.IsIPv4MappedToIPv6
            ? remoteEndPoint.Address.MapToIPv4()
            : remoteEndPoint.Address;
        Assert.That(remoteAddress, Is.EqualTo(IPAddress.Loopback));
    }

    [Test]
    public async Task ConnectAsync_WhenAllAddressesRefuse_ThrowsConnectionRefused()
    {
        Assume.That(Socket.OSSupportsIPv4, Is.True);

        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = cts.Token;
        var exception = await Assert.ThrowsAsync<SocketException>(async () =>
            await HappyEyeballsConnector.ConnectAsync([IPAddress.IPv6Loopback, IPAddress.Loopback], port, token));

        Assert.That(exception?.SocketErrorCode, Is.EqualTo(SocketError.ConnectionRefused));
    }
}
