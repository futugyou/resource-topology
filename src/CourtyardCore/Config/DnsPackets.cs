using System.Text;

namespace CourtyardCore.Config;

public class DnsPackets
{
    private const int MaxPointerDepth = 16;
    private const int MaxLabels = 128;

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

        while (offset < data.Length && safety++ < MaxLabels)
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

    // Span<byte> packet = stackalloc byte[512];
    // int pos = 12; // skip Header
    // pos += DnsPackets.EncodeName(name, packet[pos..]);
    // OR
    // Span<byte> buf = stackalloc byte[name.Length + 2];
    // int written = DnsPackets.EncodeName(name, buf);
    // ReadOnlySpan<byte> encoded = buf[..written];
    public static int EncodeName(string name, Span<byte> destination)
    {
        if (!TryEncodeName(name, destination, out int written, out bool bufferTooSmall))
        {
            throw bufferTooSmall
                ? new ArgumentException("Destination buffer is too small.", nameof(destination))
                : new ArgumentException($"Invalid DNS name: {name}", nameof(name));
        }

        return written;
    }

    public static bool TryEncodeName(string name, Span<byte> destination, out int bytesWritten)
        => TryEncodeName(name, destination, out bytesWritten, out _);

    private static bool TryEncodeName(
        string name,
        Span<byte> destination,
        out int bytesWritten,
        out bool bufferTooSmall)
    {
        ArgumentNullException.ThrowIfNull(name);
        bytesWritten = 0;
        bufferTooSmall = false;

        ReadOnlySpan<char> normalized = name.EndsWith('.')
            ? name.AsSpan(0, name.Length - 1)
            : name.AsSpan();

        if (normalized.IsEmpty || normalized.Length > 253)
        {
            return false;
        }

        int pos = 0;
        int start = 0;

        while (true)
        {
            int dotIndex = normalized[start..].IndexOf('.');
            ReadOnlySpan<char> label = dotIndex >= 0
                ? normalized.Slice(start, dotIndex)
                : normalized[start..];

            if (label.IsEmpty || label.Length > 63 || !Ascii.IsValid(label))
            {
                return false;
            }

            int needed = 1 + label.Length;
            if (destination.Length - pos < needed + 1)
            {
                bufferTooSmall = true;
                return false;
            }

            destination[pos++] = (byte)label.Length;
            Encoding.ASCII.GetBytes(label, destination.Slice(pos, label.Length));
            pos += label.Length;

            if (dotIndex < 0)
            {
                break;
            }

            start += dotIndex + 1;
        }

        destination[pos++] = 0;
        bytesWritten = pos;
        return true;
    }
}