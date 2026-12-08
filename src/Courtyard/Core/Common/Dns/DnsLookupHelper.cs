using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Courtyard.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Courtyard.Core.Common.Dns;

public class DnsLookupHelper
{
    private const int MAX_CNAME_DEPTH = 8;
    private const int MaxCnameDepth = 16;
    private readonly ILogger<DnsLookupHelper> logger;
    private readonly List<string> upstreamServers;
    private readonly EmbeddedDnsServer embeddedDnsServer;

    public DnsLookupHelper(EmbeddedDnsServer embeddedDnsServer, IOptionsMonitor<EmulatorOptions> options, ILogger<DnsLookupHelper> logger)
    {
        this.logger = logger;
        this.embeddedDnsServer = embeddedDnsServer;
        var config = options.CurrentValue;
        var fallbacks = config != null && config.Dns != null
                ? config.Dns.ContainerFallbackServers
                : [];

        upstreamServers = EmbeddedDnsServer.ComposeUpstreams(embeddedDnsServer.ReadResolvConfNameservers(), fallbacks);
    }


    internal DnsLookupHelper(List<string> upstreamServers)
    {
        logger = NullLogger<DnsLookupHelper>.Instance;
        embeddedDnsServer = new EmbeddedDnsServer(NullLogger<EmbeddedDnsServer>.Instance);
        this.upstreamServers = upstreamServers;
    }

    public async Task<IReadOnlyList<string>> ResolveIpv4Async(string target, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return [];
        }

        var forwarderResults = await ResolveViaForwardersAsync(target, token);

        if (forwarderResults.Count > 0)
        {
            return forwarderResults;
        }

        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(target, token);

            return [.. addresses
                .Where(addr => addr.AddressFamily == AddressFamily.InterNetwork)
                .Select(addr => addr.ToString())];
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                "Failed to resolve external target {Target}: {Message}",
                target,
                ex.Message);

            return [];
        }
    }

    private async Task<IReadOnlyList<string>> ResolveViaForwardersAsync(string target, CancellationToken token = default)
    {
        if (upstreamServers.Count == 0)
        {
            return [];
        }

        var random = new Random();
        ushort txId = (ushort)random.Next(1 << 16);
        byte[] query = BuildQuery(target, txId, 1);
        try
        {
            byte[] response = await embeddedDnsServer.ForwardToUpstreamsAsync(query, upstreamServers, EmbeddedDnsServer.DNS_PORT, token);
            return ParseARecordsFromDnsResponse(response, response.Length, txId, target);
        }
        catch (Exception ex)
        {
            logger.LogDebug("DNS query to upstreams for {Target} failed: {Message}", target, ex.Message);
            return [];
        }
    }

    public static byte[] BuildQuery(string qname, ushort txId, ushort qtype)
    {
        Span<byte> buf = stackalloc byte[512];
        int pos = 0;

        // 1. Header (12 字节，网络字节序 Big-Endian)
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), txId); pos += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 0x0100); pos += 2; // QR=0, RD=1
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 1); pos += 2;      // QDCOUNT = 1
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 0); pos += 2;      // ANCOUNT = 0
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 0); pos += 2;      // NSCOUNT = 0
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 0); pos += 2;      // ARCOUNT = 0

        // 2. Question - QNAME
        var idn = new IdnMapping();
        foreach (var rawLabel in qname.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            string asciiLabel = idn.GetAscii(rawLabel);
            byte[] bytes = Encoding.ASCII.GetBytes(asciiLabel);

            if (bytes.Length == 0 || bytes.Length > 63)
                throw new ArgumentException($"Invalid DNS label length: {asciiLabel}", nameof(qname));

            if (pos + 1 + bytes.Length + 5 > buf.Length)
                throw new ArgumentException("DNS query exceeds buffer size.", nameof(qname));

            buf[pos++] = (byte)bytes.Length;
            bytes.CopyTo(buf[pos..]);
            pos += bytes.Length;
        }

        // 根标签结束符 0x00
        buf[pos++] = 0;

        // 3. Question - QTYPE & QCLASS (IN = 1)
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), qtype); pos += 2;
        BinaryPrimitives.WriteUInt16BigEndian(buf.Slice(pos, 2), 1); pos += 2;

        // 只返回实际写入的 pos 个字节
        return buf[..pos].ToArray();
    }

    public static IReadOnlyList<string> ParseARecordsFromDnsResponse(
        byte[]? response,
        int length,
        ushort expectedTxId,
        string expectedTarget)
    {
        if (response is null || length < 12 || length > response.Length)
        {
            return [];
        }

        ReadOnlySpan<byte> data = response.AsSpan(0, length);
        int pos = 0;

        ushort txId = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        if (txId != expectedTxId)
        {
            return [];
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;

        // QR 位 (bit 15) 必须为 1（响应），RCODE (bits 0..3) 必须为 0（NOERROR）
        if ((flags & 0x8000) == 0 || (flags & 0x000F) != 0)
        {
            return [];
        }

        ushort qdCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        ushort anCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        pos += 4; // 跳过 nsCount (2B) 和 arCount (2B)

        string normalizedExpected = NormalizeTarget(expectedTarget);

        // 校验 Question 区
        if (qdCount > 0)
        {
            string questionName = NormalizeTarget(EmbeddedDnsServer.ReadName(data, ref pos));
            if (data.Length - pos < 4)
            {
                return [];
            }
            pos += 4; // qtype (2B) + qclass (2B)

            if (!string.Equals(questionName, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return [];
            }

            for (int i = 1; i < qdCount && pos < data.Length; i++)
            {
                EmbeddedDnsServer.ReadName(data, ref pos);
                if (data.Length - pos < 4)
                {
                    return [];
                }
                pos += 4;
            }
        }

        var cnames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var aRecords = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        // 解析 Answer 区
        for (int i = 0; i < anCount && pos < data.Length; i++)
        {
            string rName = NormalizeTarget(EmbeddedDnsServer.ReadName(data, ref pos));
            // 至少需要 rType(2) + rClass(2) + ttl(4) + rdLength(2) = 10 字节
            if (data.Length - pos < 10)
            {
                break;
            }

            ushort rType = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;
            pos += 2; // rClass
            pos += 4; // ttl
            ushort rdLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;

            if (rdLength > data.Length - pos)
            {
                break;
            }

            ReadOnlySpan<byte> rdata = data.Slice(pos, rdLength);

            if (rType == 1 && rdLength == 4) // A 记录
            {
                string ip = new IPAddress(rdata).ToString();
                if (!aRecords.TryGetValue(rName, out var list))
                {
                    list = [];
                    aRecords[rName] = list;
                }
                list.Add(ip);
            }
            else if (rType == 5) // CNAME 记录
            {
                int cnamePos = 0;
                string cnameTarget = NormalizeTarget(EmbeddedDnsServer.ReadName(rdata, ref cnamePos));
                if (!string.IsNullOrEmpty(cnameTarget))
                {
                    cnames[rName] = cnameTarget;
                }
            }

            pos += rdLength;
        }

        // 沿 CNAME 链查找最终 A 记录
        string current = normalizedExpected;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int depth = 0; depth < MaxCnameDepth && visited.Add(current); depth++)
        {
            if (aRecords.TryGetValue(current, out var ips) && ips.Count > 0)
            {
                return ips;
            }

            if (!cnames.TryGetValue(current, out var next))
            {
                break;
            }
            current = next;
        }

        return [];
    }

    private static string NormalizeTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return string.Empty;
        }

        string trimmed = target.Trim();
        return trimmed.EndsWith('.', StringComparison.Ordinal)
            ? trimmed[..^1]
            : trimmed;
    }
}