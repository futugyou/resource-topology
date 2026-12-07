namespace Courtyard.Core.Common.Dns;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

public class EmbeddedDnsServer
{
    private const string FALLBACK_UPSTREAM = "127.0.0.11";
    private const int FORWARD_TIMEOUT_MS = 1500;
    public const int DNS_PORT = 53;
    private const int MAX_DNS_UDP_RESPONSE = 4096;
    private const int MaxPointerDepth = 16;
    private const int MaxLabelSteps = 128;
    private readonly ILogger<EmbeddedDnsServer> logger;

    public EmbeddedDnsServer(ILogger<EmbeddedDnsServer> logger)
    {
        this.logger = logger;
    }

    private static bool IsUsableUpstream(string server)
    {
        return !string.IsNullOrEmpty(server) && !server.Trim().Equals("127.0.0.1");
    }

    public static List<string> ComposeUpstreams(List<string> resolvConf, List<string> fallbacks)
    {
        List<string> ordered = [];
        foreach (var server in resolvConf)
        {
            if (IsUsableUpstream(server))
            {
                ordered.Add(server.Trim());
            }
        }

        if (ordered.Count == 0)
        {
            ordered.Add(FALLBACK_UPSTREAM);
        }

        if (fallbacks != null)
        {
            foreach (var server in fallbacks)
            {
                if (IsUsableUpstream(server))
                {
                    ordered.Add(server.Trim());
                }
            }
        }

        return [.. ordered.Distinct()];
    }

    public List<string> ReadResolvConfNameservers()
    {
        List<string> servers = [];
        try
        {
            foreach (var line in File.ReadAllLines("/etc/resolv.conf"))
            {
                var data = line.Trim();
                if (data.StartsWith("nameserver "))
                {
                    servers.Add(data["nameserver ".Length..].Trim());
                }
            }
        }
        catch (Exception e)
        {
            logger.LogDebug("Could not read /etc/resolv.conf: {Message}", e.Message);
        }

        return servers;
    }

    public async Task<byte[]> ForwardToUpstreamsAsync(byte[] query, List<string> upstreams, int upstreamPort, CancellationToken token = default)
    {
        return await ForwardToTargetsAsync(query, [.. upstreams.Select(upstream => new Target(upstream, upstreamPort))], token);
    }

    async Task<byte[]> ForwardToTargetsAsync(byte[] query, List<Target> targets, CancellationToken token = default)
    {
        Exception? last = null;

        foreach (var target in targets)
        {
            try
            {
                using var forwarder = new UdpClient();

                var addresses = await Dns.GetHostAddressesAsync(target.Address, token);

                var address = addresses.FirstOrDefault()
                    ?? throw new SocketException((int)SocketError.HostNotFound);

                var endpoint = new IPEndPoint(address, target.Port);

                forwarder.Connect(endpoint);

                await forwarder.SendAsync(query, token);

                var deadline = Stopwatch.GetTimestamp() + (long)(FORWARD_TIMEOUT_MS * (double)Stopwatch.Frequency / 1000);

                var buffer = new byte[MAX_DNS_UDP_RESPONSE];

                while (true)
                {
                    var remainingTicks = deadline - Stopwatch.GetTimestamp();

                    if (remainingTicks <= 0)
                    {
                        throw new SocketException(
                            (int)SocketError.TimedOut);
                    }

                    var remaining = TimeSpan.FromSeconds(
                        (double)remainingTicks / Stopwatch.Frequency);

                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(remaining);

                    UdpReceiveResult response;

                    try
                    {
                        response = await forwarder.ReceiveAsync(timeoutCts.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new SocketException((int)SocketError.TimedOut);
                    }

                    if (response.Buffer.Length > buffer.Length)
                    {
                        continue;
                    }

                    if (IsValidResponse(query, response.Buffer, response.Buffer.Length))
                    {
                        return response.Buffer;
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                last = e;
                logger.LogDebug("DNS forward to {Address} failed: {Message}", target.Address, e.Message);
            }
        }

        if (token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
        }

        throw last ?? new IOException("no resolvers to forward to");
    }

    private static bool IsValidResponse(byte[] query, byte[] response, int length)
    {
        int questionEnd = QuestionEnd(query);
        // Also stops the question comparison reading stale buffer bytes past a short datagram.
        if (questionEnd < 0 || length < questionEnd)
        {
            return false;
        }

        if (response[0] != query[0] || response[1] != query[1])
        {
            return false;
        }

        if (response[2] == 0)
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

        return query.AsSpan(nameEnd, questionEnd - nameEnd).SequenceEqual(response.AsSpan(nameEnd, questionEnd - nameEnd));
    }

    private static byte AsciiLower(byte b)
    {
        return b >= 'A' && b <= 'Z' ? (byte)(b + ('a' - 'A')) : b;
    }

    private static int QuestionEnd(byte[] query)
    {
        int pos = 12;
        while (pos < query.Length && query[pos] != 0)
        {
            pos += 1 + query[pos];
        }

        int end = pos + 1 + 4;
        return end <= query.Length ? end : -1;
    }

    public static string ReadName(ReadOnlySpan<byte> data, ref int offset)
    {
        return ReadNameInternal(data, ref offset, depth: 0);
    }

    private static string ReadNameInternal(ReadOnlySpan<byte> data, ref int offset, int depth)
    {
        if (depth > MaxPointerDepth || offset < 0 || offset >= data.Length)
        {
            offset = data.Length;
            return string.Empty;
        }

        var sb = new StringBuilder();
        int safety = 0;

        while (offset < data.Length && safety++ < MaxLabelSteps)
        {
            byte len = data[offset++];
            if (len == 0)
            {
                return sb.ToString();
            }

            // 压缩指针：高两位为 11 (0xC0)
            if ((len & 0xC0) == 0xC0)
            {
                if (offset >= data.Length)
                {
                    break;
                }

                int ptrOffset = ((len & 0x3F) << 8) | data[offset++];
                if (ptrOffset < 0 || ptrOffset >= data.Length)
                {
                    break;
                }

                int targetPos = ptrOffset;
                string pointedName = ReadNameInternal(data, ref targetPos, depth + 1);

                if (sb.Length > 0 && pointedName.Length > 0)
                {
                    sb.Append('.');
                }
                sb.Append(pointedName);
                return sb.ToString();
            }

            // 普通标签
            if (len > data.Length - offset)
            {
                offset = data.Length;
                break;
            }

            if (sb.Length > 0)
            {
                sb.Append('.');
            }

            sb.Append(Encoding.ASCII.GetString(data.Slice(offset, len)));
            offset += len;
        }

        return sb.ToString();
    }
}