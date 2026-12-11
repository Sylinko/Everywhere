using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace Everywhere.Common;

/// <summary>
/// Connects TCP sockets using the connection-racing algorithm from RFC 8305 (Happy Eyeballs v2).
/// </summary>
/// <remarks>
/// <para>
/// Resolves the host once via the OS resolver (preserving RFC 6724 address ordering), interleaves
/// candidate addresses across address families starting with the OS-preferred family, staggers
/// subsequent connection attempts by <see cref="ConnectionAttemptDelay"/> (starting the next attempt
/// immediately when an attempt fails), cancels all remaining attempts and disposes losing sockets once
/// one connects, and selects the most informative error (preferring <see cref="SocketError.ConnectionRefused"/>)
/// if every address fails so <see cref="NetworkExceptionEvidence"/> classifies it accurately.
/// </para>
/// <para>
/// We avoid .NET 11's <see cref="ConnectAlgorithm.Parallel"/> here because it initiates both address
/// families simultaneously with zero stagger (causing wasted connections and non-deterministic family
/// selection on healthy dual-stack hosts), does not cancel the losing connect attempt after one family
/// succeeds (leaving dangling SYN-SENT sockets until the OS connect timeout expires), ignores the first
/// failing branch in favor of whichever branch fails last (which can mask <see cref="SocketError.ConnectionRefused"/>
/// with a slower <see cref="SocketError.TryAgain"/> DNS failure on Linux), and issues duplicate DNS queries.
/// Re-evaluate if dotnet/runtime#117548 introduces built-in Happy Eyeballs support in <see cref="SocketsHttpHandler"/>.
/// </para>
/// <para>
/// <see cref="Everywhere.Initialization.NetworkExtension.CreatePrimaryHttpHandler"/> is the standard entry point
/// for Everywhere HTTP clients, while <see cref="Everywhere.Chat.Links.LinkPreviewTransport"/> reuses the
/// address-list overload directly with SSRF-validated addresses.
/// </para>
/// <para>
/// Limitation: RFC 8305 §3 asynchronous A/AAAA DNS resolution is not implemented; name resolution uses a
/// single OS lookup identical to <see cref="SocketsHttpHandler"/>'s default behavior.
/// </para>
/// </remarks>
public static class HappyEyeballsConnector
{
    /// <summary>
    /// Gets the RFC 8305 connection attempt delay (250 ms) between staggered socket connection attempts.
    /// </summary>
    public static TimeSpan ConnectionAttemptDelay { get; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Establishes a TCP <see cref="NetworkStream"/> for <see cref="SocketsHttpHandler.ConnectCallback"/>.
    /// </summary>
    /// <remarks>
    /// When a proxy is configured on the handler, <see cref="SocketsHttpConnectionContext.DnsEndPoint"/>
    /// identifies the proxy endpoint rather than the request origin, so racing naturally applies to the proxy connection.
    /// </remarks>
    /// <param name="context">The connection context supplied by <see cref="SocketsHttpHandler"/>.</param>
    /// <param name="cancellationToken">A token to cancel the connection attempt.</param>
    /// <returns>A connected <see cref="NetworkStream"/> that owns the underlying socket.</returns>
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var socket = await ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>
    /// Resolves <paramref name="endPoint"/> and connects a TCP <see cref="Socket"/> using staggered address racing.
    /// </summary>
    /// <param name="endPoint">The destination DNS or IP literal endpoint.</param>
    /// <param name="cancellationToken">A token to cancel resolution or connection attempts.</param>
    /// <returns>The connected <see cref="Socket"/> with <see cref="Socket.NoDelay"/> enabled.</returns>
    public static async Task<Socket> ConnectAsync(DnsEndPoint endPoint, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var addresses = await Dns.GetHostAddressesAsync(endPoint.Host, endPoint.AddressFamily, cancellationToken).ConfigureAwait(false);
        return await ConnectAsync(addresses, endPoint.Port, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects a TCP <see cref="Socket"/> to the first reachable address in <paramref name="addresses"/>.
    /// </summary>
    /// <param name="addresses">Candidate IP addresses in OS preference order.</param>
    /// <param name="port">The destination TCP port.</param>
    /// <param name="cancellationToken">A token to cancel connection attempts.</param>
    /// <returns>The connected <see cref="Socket"/> with <see cref="Socket.NoDelay"/> enabled.</returns>
    public static async Task<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var ordered = Interleave(addresses);
        if (ordered.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var race = new ConnectRace();
        var pending = new List<Task<Exception?>>();
        var errors = new List<Exception>();
        var nextIndex = 0;

        try
        {
            while (true)
            {
                if (nextIndex < ordered.Count)
                {
                    pending.Add(AttemptAsync(ordered[nextIndex++], port, race, raceCts.Token));
                }

                if (pending.Count == 0)
                {
                    break;
                }

                var delay = nextIndex < ordered.Count ? Task.Delay(ConnectionAttemptDelay, raceCts.Token) : null;
                var completed = delay is null
                    ? await Task.WhenAny(pending).ConfigureAwait(false)
                    : await Task.WhenAny([.. pending, delay]).ConfigureAwait(false);

                cancellationToken.ThrowIfCancellationRequested();

                if (completed == delay)
                {
                    continue;
                }

                var attempt = (Task<Exception?>)completed;
                pending.Remove(attempt);

                var error = await attempt.ConfigureAwait(false);
                if (error is null && race.Winner is { } winner)
                {
                    return winner;
                }

                if (error is not null)
                {
                    errors.Add(error);
                }
            }
        }
        finally
        {
            await raceCts.CancelAsync().ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Throw(SelectError(errors));
        throw new UnreachableException();
    }

    private static async Task<Exception?> AttemptAsync(
        IPAddress address,
        int port,
        ConnectRace race,
        CancellationToken cancellationToken)
    {
        Socket? socket = null;
        try
        {
            socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            if (address.IsIPv4MappedToIPv6)
            {
                socket.DualMode = true;
            }

            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            if (race.TryClaim(socket))
            {
                return null;
            }

            socket.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            return ex;
        }
    }

    private static List<IPAddress> Interleave(IReadOnlyList<IPAddress> addresses)
    {
        var preferred = new List<IPAddress>();
        var alternate = new List<IPAddress>();
        AddressFamily? preferredFamily = null;

        foreach (var address in addresses)
        {
            if ((address.AddressFamily == AddressFamily.InterNetwork && !Socket.OSSupportsIPv4) ||
                (address.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) ||
                address.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
            {
                continue;
            }

            preferredFamily ??= address.AddressFamily;
            if (address.AddressFamily == preferredFamily)
            {
                preferred.Add(address);
            }
            else
            {
                alternate.Add(address);
            }
        }

        var result = new List<IPAddress>(preferred.Count + alternate.Count);
        var maxCount = Math.Max(preferred.Count, alternate.Count);
        for (var i = 0; i < maxCount; i++)
        {
            if (i < preferred.Count)
            {
                result.Add(preferred[i]);
            }

            if (i < alternate.Count)
            {
                result.Add(alternate[i]);
            }
        }

        return result;
    }

    private static Exception SelectError(List<Exception> errors)
    {
        var best = errors[0];
        var bestRank = GetErrorRank(best);

        for (var i = 1; i < errors.Count; i++)
        {
            var candidate = errors[i];
            var rank = GetErrorRank(candidate);
            if (rank >= bestRank)
            {
                continue;
            }

            best = candidate;
            bestRank = rank;
        }

        return best;

        static int GetErrorRank(Exception exception) => exception switch
        {
            SocketException { SocketErrorCode: SocketError.ConnectionRefused } => 0,
            SocketException => 1,
            _ => 2,
        };
    }

    /// <summary>
    /// Coordinates single-winner socket ownership across racing connection attempts.
    /// </summary>
    private sealed class ConnectRace
    {
        private Socket? _winner;

        /// <summary>
        /// Gets the winning socket, or <see langword="null"/> if no attempt has succeeded yet.
        /// </summary>
        public Socket? Winner => Volatile.Read(ref _winner);

        /// <summary>
        /// Attempts to claim the race for <paramref name="socket"/>.
        /// </summary>
        public bool TryClaim(Socket socket) => Interlocked.CompareExchange(ref _winner, socket, null) is null;
    }
}
