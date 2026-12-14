using System.Buffers;
using System.Text;
using System.Text.Unicode;

namespace Evariops.Formats.SimdJson.Internal;

internal static class TextHelpers
{
    /// <summary>Compares UTF-8 and UTF-16 text without allocating.</summary>
    public static bool Utf8EqualsUtf16(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> utf16)
    {
        // Every UTF-16 code unit takes 1 to 3 UTF-8 bytes.
        if (utf8.Length < utf16.Length || utf8.Length > utf16.Length * 3)
        {
            return false;
        }
        if (utf8.Length == utf16.Length)
        {
            // Same length: equal only if all characters are ASCII.
            return Ascii.Equals(utf8, utf16);
        }

        Span<char> buffer = stackalloc char[256];
        while (!utf8.IsEmpty)
        {
            OperationStatus status = Utf8.ToUtf16(utf8, buffer, out int read, out int written, replaceInvalidSequences: false, isFinalBlock: true);
            if (status == OperationStatus.InvalidData || written > utf16.Length || !buffer[..written].SequenceEqual(utf16[..written]))
            {
                return false;
            }
            utf8 = utf8[read..];
            utf16 = utf16[written..];
            if (read == 0 && written == 0)
            {
                return false;
            }
        }
        return utf16.IsEmpty;
    }

    /// <summary>Compares an object key with an RFC 6901 reference token (~0 is '~', ~1 is '/').</summary>
    public static bool KeyEqualsPointerToken(ReadOnlySpan<byte> key, ReadOnlySpan<byte> token)
    {
        if (token.IndexOf((byte)'~') < 0)
        {
            return key.SequenceEqual(token);
        }

        int k = 0;
        for (int i = 0; i < token.Length; i++)
        {
            byte c = token[i];
            if (c == (byte)'~')
            {
                if (++i >= token.Length)
                {
                    return false;
                }
                c = token[i] switch
                {
                    (byte)'0' => (byte)'~',
                    (byte)'1' => (byte)'/',
                    _ => 0,
                };
                if (c == 0)
                {
                    return false;
                }
            }
            if (k >= key.Length || key[k++] != c)
            {
                return false;
            }
        }
        return k == key.Length;
    }

    /// <summary>Parses an RFC 6901 array index: decimal digits without leading zeros.</summary>
    public static bool TryParseArrayIndex(ReadOnlySpan<byte> token, out int index)
    {
        index = 0;
        if (token.IsEmpty || token.Length > 10 || (token[0] == (byte)'0' && token.Length > 1))
        {
            return false;
        }
        long value = 0;
        foreach (byte c in token)
        {
            uint digit = (uint)(c - '0');
            if (digit > 9)
            {
                return false;
            }
            value = value * 10 + digit;
        }
        if (value > int.MaxValue)
        {
            return false;
        }
        index = (int)value;
        return true;
    }
}
