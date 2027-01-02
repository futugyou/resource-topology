
using System.Buffers.Binary;

namespace CourtyardCore.Config;

public class DnsQuery
{
    public const int HeaderLength = 12;
    private const int LegacyPayload = 512;
    private const int TypeOpt = 41;

    private readonly byte[] packet;
    private readonly int flags;
    private readonly int questionCount;
    private readonly string name;
    private readonly int type;
    private readonly int questionClass;
    private readonly int questionEnd;
    private readonly int payloadSize;
    private readonly bool edns;

    private DnsQuery(byte[] packet, int flags, int questionCount, string name, int type, int questionClass,
                     int questionEnd)
    {
        this.packet = packet;
        this.flags = flags;
        this.questionCount = questionCount;
        this.name = name;
        this.type = type;
        this.questionClass = questionClass;
        this.questionEnd = questionEnd;
        int advertised = AdvertisedPayload(packet, questionEnd);
        this.edns = advertised >= 0;
        this.payloadSize = edns
                ? Math.Max(LegacyPayload, Math.Min(advertised, DnsForwarder.MaxUdpResponse)) : LegacyPayload;
    }

    // The query in {@code packet}; empty when it is a response, asks nothing or is cut short.
    public static DnsQuery? Parse(byte[] packet)
    {
        if (packet.Length < HeaderLength)
        {
            return null;
        }
        ReadOnlySpan<byte> buf = packet;
        int flags = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(2, 2));
        int questionCount = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(4, 2));

        if ((flags & 0x8000) != 0 || questionCount < 1)
        {
            return null;
        }

        int pos = HeaderLength;
        string name = DnsPackets.ReadName(buf, ref pos);
        if (buf.Length - pos < 4)
        {
            return null;
        }

        int type = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2));
        pos += 2;
        int questionClass = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(pos, 2));
        pos += 2;
        return new DnsQuery(packet, flags, questionCount, name, type, questionClass, pos);
    }

    // The name asked for, without a trailing dot and in the case the client sent.
    public string Name()
    {
        return name;
    }

    // The wire type asked for, such as {@link DnsRecord#TYPE_A}.
    public int Type()
    {
        return type;
    }

    // Whether this is one question of class IN, with the QUERY opcode and the reserved header bit clear.
    public bool IsStandard()
    {
        return questionCount == 1 && questionClass == 1 && (flags & 0x7840) == 0;
    }

    // The two flag bytes of the header, as an unsigned 16-bit value.
    public int Flags()
    {
        return flags;
    }

    // The packet as it arrived, to forward it.
    public byte[] Packet()
    {
        return packet;
    }

    public int QuestionEnd()
    {
        return questionEnd;
    }

    // The longest reply the client accepts.
    public int PayloadSize()
    {
        return payloadSize;
    }

    // Whether the query carries an EDNS version 0 OPT record, which the reply then carries too.
    public bool HasEdns()
    {
        return edns;
    }

    // The UDP payload size of the query's EDNS version 0 OPT record, or -1 without a readable one.
    private static int AdvertisedPayload(byte[] query, int questionEnd)
    {
        if (query is null || query.Length < 12 || questionEnd < 0 || questionEnd > query.Length)
        {
            return -1;
        }

        ReadOnlySpan<byte> packet = query;

        // QDCOUNT (offset 4) == 1, ANCOUNT (offset 6) == 0, NSCOUNT (offset 8) == 0
        if (BinaryPrimitives.ReadInt16BigEndian(packet.Slice(4, 2)) != 1 ||
            BinaryPrimitives.ReadInt16BigEndian(packet.Slice(6, 2)) != 0 ||
            BinaryPrimitives.ReadInt16BigEndian(packet.Slice(8, 2)) != 0)
        {
            return -1;
        }

        int additionalCount = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(10, 2));
        int pos = questionEnd;

        for (int i = 0; i < additionalCount; i++)
        {
            _ = DnsPackets.ReadName(packet, ref pos);

            // RR 固定头部：TYPE(2) + CLASS/UDP payload size(2) + TTL/EXT RCODE & EDNS version(4) + RDLENGTH(2)
            if (packet.Length - pos < 10)
            {
                return -1;
            }

            int type = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            pos += 2;

            int size = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            pos += 2;

            uint ttl = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(pos, 4));
            pos += 4;

            int dataLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(pos, 2));
            pos += 2;

            if (packet.Length - pos < dataLength)
            {
                return -1;
            }

            pos += dataLength;

            // EDNS0 OPT 记录：检查扩展版本 (TTL 的高第 2 字节，即 (ttl >>> 16) & 0xFF) 是否为 0
            if (type == TypeOpt && ((ttl >> 16) & 0xFF) == 0)
            {
                return size;
            }
        }

        return -1;
    }
}