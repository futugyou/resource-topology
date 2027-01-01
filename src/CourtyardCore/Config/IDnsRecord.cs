

namespace CourtyardCore.Config;

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

public enum DnsRecord
{
    TYPE_A = 1,
    TYPE_NS = 2,
    TYPE_CNAME = 5,
    TYPE_SOA = 6,
    TYPE_AAAA = 28,
}

public interface IDnsRecord
{
    DnsRecord Type();

    /// <summary>The rdata. Throws <see cref="ArgumentException"/> when the value cannot be written.</summary>
    byte[] Data();
}

public static class DnsRecords
{
    /// <summary>An A or AAAA record.</summary>
    public sealed record Address : IDnsRecord
    {
        public DnsRecord RecordType { get; init; }
        public string Value { get; init; }

        public Address(DnsRecord recordType, string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);

            if (!IPAddress.TryParse(value, out IPAddress? ip) || !MatchesType(recordType, ip))
            {
                throw new ArgumentException($"Invalid DNS address: {value}", nameof(value));
            }

            RecordType = recordType;
            Value = value;
        }

        public DnsRecord Type() => RecordType;

        public byte[] Data() =>
            RecordType == DnsRecord.TYPE_AAAA
                ? Ipv6Bytes(Value)
                : IPAddress.Parse(Value).GetAddressBytes();

        public static byte[] Ipv6Bytes(string literal)
        {
            if (!IPAddress.TryParse(literal, out IPAddress? address))
            {
                throw new ArgumentException($"Invalid IPv6 literal: {literal}", nameof(literal));
            }

            return address.AddressFamily == AddressFamily.InterNetworkV6
                ? address.GetAddressBytes()
                : address.MapToIPv6().GetAddressBytes();
        }

        private static bool MatchesType(DnsRecord recordType, IPAddress ip) =>
            recordType switch
            {
                DnsRecord.TYPE_A => ip.AddressFamily == AddressFamily.InterNetwork,
                DnsRecord.TYPE_AAAA => ip.AddressFamily == AddressFamily.InterNetworkV6,
                _ => false,
            };
    }

    public sealed record Cname(string Target) : IDnsRecord
    {
        public DnsRecord Type() => DnsRecord.TYPE_CNAME;

        public byte[] Data() => EncodeDomainName(Target);
    }

    public sealed record Ns(string Target) : IDnsRecord
    {
        public DnsRecord Type() => DnsRecord.TYPE_NS;

        public byte[] Data() => EncodeDomainName(Target);
    }

    /// <summary>An SOA in presentation form: two names, then serial, refresh, retry, expire and minimum.</summary>
    public sealed record Soa(string Value) : IDnsRecord
    {
        public DnsRecord Type() => DnsRecord.TYPE_SOA;

        /// <summary>The MINIMUM field, which with the SOA's own TTL bounds how long a negative answer is cached (RFC 2308).</summary>
        public uint Minimum() => ParseUInt32(SplitFields()[6]);

        public byte[] Data()
        {
            string[] fields = SplitFields();

            Span<byte> primaryBuf = stackalloc byte[fields[0].Length + 2];
            int primaryLen = DnsPackets.EncodeName(fields[0], primaryBuf);
            ReadOnlySpan<byte> primary = primaryBuf[..primaryLen];

            Span<byte> mailboxBuf = stackalloc byte[fields[1].Length + 2];
            int mailboxLen = DnsPackets.EncodeName(fields[1], mailboxBuf);
            ReadOnlySpan<byte> mailbox = mailboxBuf[..mailboxLen];

            byte[] result = new byte[primaryLen + mailboxLen + sizeof(uint) * 5];
            Span<byte> span = result;

            primary.CopyTo(span);
            span = span[primaryLen..];

            mailbox.CopyTo(span);
            span = span[mailboxLen..];

            for (int i = 2; i < fields.Length; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(span, ParseUInt32(fields[i]));
                span = span[sizeof(uint)..];
            }

            return result;
        }

        private string[] SplitFields()
        {
            string[] fields = Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 7)
            {
                throw new ArgumentException("SOA requires two names and five unsigned integers", nameof(Value));
            }

            return fields;
        }

        private static uint ParseUInt32(string value)
        {
            if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
            {
                throw new ArgumentException("SOA integer must fit an unsigned 32-bit field", nameof(value));
            }

            return number;
        }
    }

    private static byte[] EncodeDomainName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        Span<byte> buf = stackalloc byte[name.Length + 2];
        int written = DnsPackets.EncodeName(name, buf);
        return buf[..written].ToArray();
    }
}