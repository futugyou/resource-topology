using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace CourtyardCore.Config;

public record DnsTarget(string Address, int Port)
{
    public static readonly int DEFAULT_PORT = 53;

    public DnsTarget(string address) : this(address, DEFAULT_PORT)
    {

    }
}

public class DnsForwarder
{
    public const int MaxUdpResponse = 4096;
    private const int MaxDatagram = 65_535;
    private const long TargetTimeoutNs = 1_500_000_000L;
    private const long TotalTimeoutNs = 4_500_000_000L;

    private DnsForwarder()
    {
    }

    public static async Task<byte[]> ForwardToUpstreamsAsync(byte[] query, List<string> upstreams, int port, CancellationToken token = default)
    {
        return await ForwardAsync(query, [.. upstreams.Select(upstream => new DnsTarget(upstream, port))], token);
    }

    public static async Task<byte[]> ForwardAsync(byte[] query, IReadOnlyList<DnsTarget> targets, CancellationToken token = default)
    {
        if (targets.Count == 0)
        {
            throw new IOException("no resolvers to forward to");
        }

        Exception? last = null;
        long end = Stopwatch.GetTimestamp() + NsToTicks(TotalTimeoutNs);
        int left = targets.Count;

        foreach (DnsTarget target in targets)
        {
            token.ThrowIfCancellationRequested();

            long remainingTotalTicks = end - Stopwatch.GetTimestamp();
            long waitTicks = Math.Min(NsToTicks(TargetTimeoutNs), remainingTotalTicks / left--);
            if (waitTicks <= 0)
            {
                last = new TimeoutException("DNS forward total timeout");
                break;
            }

            try
            {
                IPAddress[] addresses = await ResolveAddressesAsync(target.Address, token).ConfigureAwait(false);
                IPAddress address = addresses[0];
                var remoteEndPoint = new IPEndPoint(address, target.Port);

                using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                await socket.ConnectAsync(remoteEndPoint, token).ConfigureAwait(false);
                await socket.SendAsync(query, SocketFlags.None, token).ConfigureAwait(false);

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeoutCts.CancelAfter(TicksToTimeSpan(waitTicks));

                byte[] buf = new byte[MaxDatagram];
                while (true)
                {
                    int received = await socket.ReceiveAsync(buf, SocketFlags.None, timeoutCts.Token)
                        .ConfigureAwait(false);

                    if (IsValidResponse(query, buf.AsSpan(0, received)))
                    {
                        return buf.AsSpan(0, received).ToArray();
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw last ?? new IOException("no resolvers to forward to");
    }

    private static async Task<IPAddress[]> ResolveAddressesAsync(string hostOrIp, CancellationToken ct)
    {
        if (IPAddress.TryParse(hostOrIp, out IPAddress? ip))
        {
            return [ip];
        }

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(hostOrIp, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        return addresses;
    }

    private static long NsToTicks(long ns) => ns / TimeSpan.NanosecondsPerTick;
    private static TimeSpan TicksToTimeSpan(long ticks) => TimeSpan.FromTicks(Math.Max(1, ticks));

    /// <summary>
    /// True when the datagram answers this query: same transaction ID, QR bit set, the same question
    /// count, and the query's question echoed back. The name is compared ignoring ASCII case, like
    /// glibc and c-ares, since a resolver may echo it case-folded. Only the question is compared:
    /// clients usually append an EDNS OPT record to the query, and the answer section takes its place
    /// in the response.
    /// </summary>
    private static bool IsValidResponse(ReadOnlySpan<byte> query, ReadOnlySpan<byte> response)
    {
        int questionEnd = QuestionEnd(query);
        // Also stops the question comparison reading stale buffer bytes past a short datagram.
        if (questionEnd < 0 || response.Length < questionEnd)
        {
            return false;
        }

        if (response[0] != query[0] || response[1] != query[1])
        {
            return false;
        }

        if ((response[2] & 0x80) == 0)
        {
            return false;
        }

        if (response[4] != query[4] || response[5] != query[5])
        {
            return false;
        }

        int nameEnd = questionEnd - 4;
        for (int i = 12; i < nameEnd; i++)
        {
            if (AsciiLower(response[i]) != AsciiLower(query[i]))
            {
                return false;
            }
        }

        return query[nameEnd..questionEnd].SequenceEqual(response[nameEnd..questionEnd]);
    }

    /// <summary>Label length bytes are below 64, so lowering every byte of the name only touches letters.</summary>
    private static byte AsciiLower(byte b) =>
        b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + ('a' - 'A')) : b;

    /// <summary>End offset of the query's single question (name, type, class), or -1 if it is malformed.</summary>
    private static int QuestionEnd(ReadOnlySpan<byte> query)
    {
        int pos = 12;
        while (pos < query.Length && query[pos] != 0)
        {
            pos += 1 + query[pos];
        }

        int end = pos + 1 + 4;
        return end <= query.Length ? end : -1;
    }
}