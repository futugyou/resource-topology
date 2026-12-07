namespace Courtyard.Services.Route53;

using System.Text;

public static class Route53RecordName
{
    public static string ConditionName(string name)
    {
        return Format(name, true);
    }

    public static string RecordName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }
        return Format(name, true) + ".";
    }

    public static string SortKey(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }
        return Format(name, false) + ".";
    }

    // DNS 域名的标准化（去末尾点、大写转小写）以及八进制转义/反转义的双向转换。
    private static string Format(string name, bool escape)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        string source = name.EndsWith('.') ? name[..^1] : name;
        byte[] bytes = Encoding.UTF8.GetBytes(source);

        // escape = false 时收集原始字节，最后统一按 UTF-8 解码，避免多字节字符乱码
        var decodedBytes = new List<byte>(bytes.Length);
        var escapedOut = new StringBuilder(bytes.Length);

        for (int index = 0; index < bytes.Length; index++)
        {
            int value = bytes[index];
            bool isOctalEscape = value == '\\' && IsEscapeCode(bytes, index + 1);

            if (isOctalEscape)
            {
                value = (bytes[index + 1] - '0') * 64
                      + (bytes[index + 2] - '0') * 8
                      + (bytes[index + 3] - '0');
                index += 3;
            }

            // 域名大小写不敏感，统一转为小写 ASCII
            if (value >= 'A' && value <= 'Z')
            {
                value += 'a' - 'A';
            }

            if (!escape)
            {
                decodedBytes.Add((byte)value);
            }
            else
            {
                // escape = true：安全字符保留（注意：原本就是 \DDD 转义的点号 \056 视为 escaped=true，继续保持 \056 以防破坏标签边界）
                bool isSafeChar = (value >= 'a' && value <= 'z')
                               || (value >= '0' && value <= '9')
                               || value == '-'
                               || value == '_'
                               || (value == '.' && !isOctalEscape);

                if (isSafeChar)
                {
                    escapedOut.Append((char)value);
                }
                else
                {
                    escapedOut.Append('\\');
                    // Convert.ToString(value, 8).PadLeft(3, '0') 实现补零的 3 位八进制字符串
                    escapedOut.Append(Convert.ToString(value, 8).PadLeft(3, '0'));
                }
            }
        }

        return escape
            ? escapedOut.ToString()
            : Encoding.UTF8.GetString([.. decodedBytes]);
    }

    private static bool IsEscapeCode(byte[] bytes, int start)
    {
        return start + 2 < bytes.Length
            && bytes[start] >= '0' && bytes[start] <= '3'
            && bytes[start + 1] >= '0' && bytes[start + 1] <= '7'
            && bytes[start + 2] >= '0' && bytes[start + 2] <= '7';
    }
}