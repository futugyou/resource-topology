
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;

namespace CourtyardCore.Config;

public sealed record DnsResponse(
    int Flags,
    IReadOnlyList<DnsResponse.Entry> Answers,
    DnsResponse.Entry? Authority)
{
    public const int Authoritative = 0x0400;
    public const int RecursionDesired = 0x0100;
    public const int RecursionAvailable = 0x0080;

    public const int NoError = 0;
    public const int ServerFailure = 2;
    public const int NameError = 3;
    public const int Refused = 5;

    public const int DefaultTtlSeconds = 60;

    private const int ResponseFlag = 0x8000;
    private const int TruncatedFlag = 0x0200;
    private const int EchoedFlagsMask = 0x7900;
    private const int TypeOpt = 41;
    private const int OptLength = 11;

    private static readonly byte[] QuestionNamePointer = [0xC0, DnsQuery.HeaderLength];

    public DnsResponse(int flags, IEnumerable<Entry> answers, Entry? authority)
        : this(
            flags,
            [.. answers ?? throw new ArgumentNullException(nameof(answers))],
            authority)
    {
    }

    public sealed record Entry
    {
        public Entry(string? owner, int ttlSeconds, IDnsRecord record)
        {
            if (ttlSeconds < 0)
                throw new ArgumentOutOfRangeException(nameof(ttlSeconds), $"DNS TTL must not be negative: {ttlSeconds}");

            Owner = owner;
            TtlSeconds = ttlSeconds;
            Record = record;
        }

        public Entry(int ttlSeconds, IDnsRecord record)
            : this(null, ttlSeconds, record)
        {
        }

        public string? Owner { get; init; }
        public int TtlSeconds { get; init; }
        public IDnsRecord Record { get; init; }
        internal byte[] Encode()
        {
            ReadOnlySpan<byte> data = Record.Data();

            byte[]? rentedName = null;
            ReadOnlySpan<byte> name;
            int nameLength;

            if (Owner is null)
            {
                name = QuestionNamePointer;
                nameLength = name.Length;
            }
            else
            {
                rentedName = ArrayPool<byte>.Shared.Rent(256);
                nameLength = DnsPackets.EncodeName(Owner, rentedName);
                name = rentedName.AsSpan(0, nameLength);
            }

            try
            {
                // 域名 + TYPE(2) + CLASS(2) + TTL(4) + RDLENGTH(2) + RDATA
                byte[] buffer = new byte[nameLength + 10 + data.Length];
                Span<byte> span = buffer;

                name.CopyTo(span);
                int offset = nameLength;

                BinaryPrimitives.WriteUInt16BigEndian(span[offset..], (ushort)Record.Type());
                offset += 2;

                BinaryPrimitives.WriteUInt16BigEndian(span[offset..], 1); // IN
                offset += 2;

                BinaryPrimitives.WriteInt32BigEndian(span[offset..], TtlSeconds);
                offset += 4;

                BinaryPrimitives.WriteUInt16BigEndian(span[offset..], (ushort)data.Length);
                offset += 2;

                data.CopyTo(span[offset..]);

                return buffer;
            }
            finally
            {
                if (rentedName is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedName);
                }
            }
        }
    }

    public static DnsResponse Address(string address) =>
        new(
            RecursionDesired | RecursionAvailable,
            [new Entry("", DefaultTtlSeconds, new DnsRecords.Address(DnsRecord.TYPE_AAAA, address))],
            null);

    public static DnsResponse NoData() =>
        new(RecursionDesired | RecursionAvailable, [], null);

    public static DnsResponse ResponseRefused(DnsQuery query) =>
        new(EchoedFlags(query) | Refused, [], null);

    internal static DnsResponse ServerFailureResponse() =>
        new(RecursionDesired | RecursionAvailable | ServerFailure, [], null);

    public static int EchoedFlags(DnsQuery query) => query.Flags() & EchoedFlagsMask;

    public byte[] Encode(DnsQuery query)
    {
        ReadOnlySpan<byte> queryPacket = query.Packet();
        int questionLength = query.QuestionEnd() - DnsQuery.HeaderLength;
        int length = query.QuestionEnd() + (query.HasEdns() ? OptLength : 0);

        var encodedRecords = new List<byte[]>(Answers.Count + (Authority is null ? 0 : 1));
        bool truncated = false;

        foreach (Entry answer in Answers)
        {
            byte[] encoded = answer.Encode();
            if (length + encoded.Length > query.PayloadSize())
            {
                truncated = true;
                break;
            }
            encodedRecords.Add(encoded);
            length += encoded.Length;
        }

        int answerCount = encodedRecords.Count;

        if (Authority is not null && !truncated)
        {
            byte[] encoded = Authority.Encode();
            if (length + encoded.Length > query.PayloadSize())
            {
                truncated = true;
            }
            else
            {
                encodedRecords.Add(encoded);
                length += encoded.Length;
            }
        }

        byte[] packet = new byte[length];
        Span<byte> span = packet;

        // Transaction ID
        queryPacket[..2].CopyTo(span);

        short headerFlags = (short)(ResponseFlag | Flags | (truncated ? TruncatedFlag : 0));
        BinaryPrimitives.WriteInt16BigEndian(span[2..], headerFlags);
        BinaryPrimitives.WriteInt16BigEndian(span[4..], 1); // QDCOUNT
        BinaryPrimitives.WriteInt16BigEndian(span[6..], (short)answerCount); // ANCOUNT
        BinaryPrimitives.WriteInt16BigEndian(span[8..], (short)(encodedRecords.Count - answerCount)); // NSCOUNT
        BinaryPrimitives.WriteInt16BigEndian(span[10..], (short)(query.HasEdns() ? 1 : 0)); // ARCOUNT

        int offset = DnsQuery.HeaderLength; 
        queryPacket[offset..query.QuestionEnd()].CopyTo(span[offset..]);
        offset = query.QuestionEnd();

        foreach (byte[] rec in encodedRecords)
        {
            rec.CopyTo(span[offset..]);
            offset += rec.Length;
        }

        if (query.HasEdns())
        {
            span[offset] = 0; // root name
            BinaryPrimitives.WriteInt16BigEndian(span[(offset + 1)..], TypeOpt);
            BinaryPrimitives.WriteUInt16BigEndian(span[(offset + 3)..], (ushort)query.PayloadSize());
            BinaryPrimitives.WriteInt32BigEndian(span[(offset + 5)..], 0);
            BinaryPrimitives.WriteInt16BigEndian(span[(offset + 9)..], 0);
        }

        return packet;
    }
}