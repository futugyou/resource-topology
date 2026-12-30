using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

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

    private static readonly TimeSpan TargetTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromMilliseconds(4500);

    private DnsForwarder()
    {
    }

    public static Task<byte[]> ForwardToUpstreamsAsync(
            byte[] query,
            IReadOnlyList<string> upstreams,
            int port,
            TimeSpan? hedgeDelay = null,
            CancellationToken token = default)
    {
        var targets = new List<DnsTarget>(upstreams.Count);
        foreach (string upstream in upstreams)
        {
            targets.Add(new DnsTarget(upstream, port));
        }

        return ForwardRacingAsync(query, targets, hedgeDelay, token);
    }

    public static async Task<byte[]> ForwardRacingAsync(
        byte[] query,
        IReadOnlyList<DnsTarget> targets,
        TimeSpan? hedgeDelay = null,
        CancellationToken token = default)
    {
        if (targets.Count == 0)
        {
            throw new IOException("no resolvers to forward to");
        }

        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        totalCts.CancelAfter(TotalTimeout);

        var winnerChannel = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        var errors = new ConcurrentBag<Exception>();
        var tasks = new List<Task>(targets.Count);

        for (int i = 0; i < targets.Count; i++)
        {
            DnsTarget target = targets[i];
            int index = i;

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    if (hedgeDelay is { TotalMilliseconds: > 0 } && index > 0)
                    {
                        await Task.Delay(hedgeDelay.Value * index, totalCts.Token).ConfigureAwait(false);
                    }

                    using var targetCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                    targetCts.CancelAfter(TargetTimeout);

                    IPAddress[] addresses = await ResolveAddressesAsync(target.Address, targetCts.Token)
                        .ConfigureAwait(false);
                    IPAddress address = addresses[0];
                    var remoteEndPoint = new IPEndPoint(address, target.Port);

                    using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                    await socket.ConnectAsync(remoteEndPoint, targetCts.Token).ConfigureAwait(false);
                    await socket.SendAsync(query, SocketFlags.None, targetCts.Token).ConfigureAwait(false);

                    byte[] buf = new byte[MaxDatagram];
                    while (true)
                    {
                        int received = await socket.ReceiveAsync(buf, SocketFlags.None, targetCts.Token)
                            .ConfigureAwait(false);

                        if (IsValidResponse(query, buf.AsSpan(0, received)))
                        {
                            byte[] reply = buf.AsSpan(0, received).ToArray();
                            if (winnerChannel.Writer.TryWrite(reply))
                            {
                                await totalCts.CancelAsync().ConfigureAwait(false);
                            }

                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (totalCts.IsCancellationRequested)
                {
                    if (!winnerChannel.Reader.TryPeek(out _))
                    {
                        errors.Add(new TimeoutException($"DNS forward to {target.Address} cancelled/timed out"));
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }, CancellationToken.None));
        }

        try
        {
            return await winnerChannel.Reader.ReadAsync(token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (winnerChannel.Reader.TryRead(out byte[]? lateWinner))
            {
                return lateWinner;
            }
        }
        finally
        {
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        token.ThrowIfCancellationRequested();
        throw errors.TryPeek(out Exception? last)
            ? last
            : new TimeoutException("DNS forward failed across all targets");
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

    public static byte[] ForwardToUpstreams(byte[] query, IReadOnlyList<string> upstreams, int port)
    {
        var targets = new List<DnsTarget>(upstreams.Count);
        foreach (string upstream in upstreams)
        {
            targets.Add(new DnsTarget(upstream, port));
        }

        return Forward(query, targets);
    }

    public static byte[] Forward(byte[] query, IReadOnlyList<DnsTarget> targets)
    {
        if (targets.Count == 0)
        {
            throw new IOException("no resolvers to forward to");
        }

        Exception? last = null;
        var totalTimer = Stopwatch.StartNew();
        int left = targets.Count;

        foreach (DnsTarget target in targets)
        {
            TimeSpan remainingTotal = TotalTimeout - totalTimer.Elapsed;
            if (remainingTotal <= TimeSpan.Zero)
            {
                last = new TimeoutException("DNS forward total timeout");
                break;
            }

            TimeSpan wait = remainingTotal / left--;
            if (wait > TargetTimeout)
            {
                wait = TargetTimeout;
            }

            try
            {
                IPAddress address = ResolveAddress(target.Address);
                var remoteEndPoint = new IPEndPoint(address, target.Port);

                using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect(remoteEndPoint);
                socket.Send(query, SocketFlags.None);

                var targetTimer = Stopwatch.StartNew();
                byte[] buf = new byte[MaxDatagram];

                while (true)
                {
                    TimeSpan remaining = wait - targetTimer.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        throw new SocketException((int)SocketError.TimedOut);
                    }

                    // ReceiveTimeout == 0 means wait forever, so never let rounding reach 0.
                    int timeoutMs = (int)Math.Clamp((long)Math.Ceiling(remaining.TotalMilliseconds), 1L, int.MaxValue);
                    socket.ReceiveTimeout = timeoutMs;

                    int received = socket.Receive(buf, 0, buf.Length, SocketFlags.None);
                    if (IsValidResponse(query, buf.AsSpan(0, received)))
                    {
                        return buf.AsSpan(0, received).ToArray();
                    }
                }
            }
            catch (Exception ex)
            {
                last = ex;
            }
        }

        throw last ?? new IOException("no resolvers to forward to");
    }

    private static IPAddress ResolveAddress(string hostOrIp)
    {
        if (IPAddress.TryParse(hostOrIp, out IPAddress? ip))
        {
            return ip;
        }

        IPAddress[] addresses = Dns.GetHostAddresses(hostOrIp);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        return addresses[0];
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