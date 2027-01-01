

namespace CourtyardCore.Config;

using System.Buffers;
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

    /// <summary>Writes the rdata into <paramref name="destination"/> and returns the number of bytes written.</summary>
    int WriteTo(Span<byte> destination);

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

        public int WriteTo(Span<byte> destination)
        {
            if (RecordType == DnsRecord.TYPE_AAAA)
            {
                return WriteIpv6Bytes(Value, destination);
            }

            IPAddress ip = IPAddress.Parse(Value);
            if (!ip.TryWriteBytes(destination, out int bytesWritten))
            {
                throw new ArgumentException("Destination buffer is too small.", nameof(destination));
            }

            return bytesWritten;
        }

        public byte[] Data()
        {
            byte[] buffer = new byte[RecordType == DnsRecord.TYPE_AAAA ? 16 : 4];
            int written = WriteTo(buffer);
            return written == buffer.Length ? buffer : buffer[..written];
        }

        public static byte[] Ipv6Bytes(string literal)
        {
            byte[] buffer = new byte[16];
            int written = WriteIpv6Bytes(literal, buffer);
            return written == buffer.Length ? buffer : buffer[..written];
        }

        private static int WriteIpv6Bytes(string literal, Span<byte> destination)
        {
            if (!IPAddress.TryParse(literal, out IPAddress? address))
            {
                throw new ArgumentException($"Invalid IPv6 literal: {literal}", nameof(literal));
            }

            IPAddress target = address.AddressFamily == AddressFamily.InterNetworkV6
                ? address
                : address.MapToIPv6();

            if (!target.TryWriteBytes(destination, out int bytesWritten))
            {
                throw new ArgumentException("Destination buffer is too small.", nameof(destination));
            }

            return bytesWritten;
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

        public int WriteTo(Span<byte> destination) => DnsPackets.EncodeName(Target, destination);

        public byte[] Data() => EncodeDomainName(Target);
    }

    public sealed record Ns(string Target) : IDnsRecord
    {
        public DnsRecord Type() => DnsRecord.TYPE_NS;

        public int WriteTo(Span<byte> destination) => DnsPackets.EncodeName(Target, destination);

        public byte[] Data() => EncodeDomainName(Target);
    }

    /// <summary>An SOA in presentation form: two names, then serial, refresh, retry, expire and minimum.</summary>
    public sealed record Soa(string Value) : IDnsRecord
    {
        public DnsRecord Type() => DnsRecord.TYPE_SOA;

        /// <summary>The MINIMUM field, which with the SOA's own TTL bounds how long a negative answer is cached (RFC 2308).</summary>
        public uint Minimum() => ParseUInt32(SplitFields()[6]);

        public int WriteTo(Span<byte> destination)
        {
            string[] fields = SplitFields();

            Span<byte> primaryBuf = stackalloc byte[fields[0].Length + 2];
            int primaryLen = DnsPackets.EncodeName(fields[0], primaryBuf);
            ReadOnlySpan<byte> primary = primaryBuf[..primaryLen];

            Span<byte> mailboxBuf = stackalloc byte[fields[1].Length + 2];
            int mailboxLen = DnsPackets.EncodeName(fields[1], mailboxBuf);
            ReadOnlySpan<byte> mailbox = mailboxBuf[..mailboxLen];

            int totalLen = primaryLen + mailboxLen + sizeof(uint) * 5;
            if (destination.Length < totalLen)
            {
                throw new ArgumentException("Destination buffer is too small.", nameof(destination));
            }

            Span<byte> span = destination;
            primary.CopyTo(span);
            span = span[primaryLen..];

            mailbox.CopyTo(span);
            span = span[mailboxLen..];

            for (int i = 2; i < fields.Length; i++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(span, ParseUInt32(fields[i]));
                span = span[sizeof(uint)..];
            }

            return totalLen;
        }

        public byte[] Data()
        {
            string[] fields = SplitFields();
            int maxLen = fields[0].Length + fields[1].Length + 4 + sizeof(uint) * 5;
            byte[] rented = ArrayPool<byte>.Shared.Rent(maxLen);
            try
            {
                int written = WriteTo(rented);
                return rented.AsSpan(0, written).ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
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