using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SimdJson.Internal;

/// <summary>
/// Unescapes a JSON string into the string buffer. Copies 32 bytes at a time and looks for the
/// first backslash and quote in the copied block (simdjson's approach). Near the end of the input
/// (where a full vector would read past it), falls back to a byte loop.
/// </summary>
/// <remarks>
/// 256-bit blocks are used even when AVX-512 is available: most JSON strings are short, and measured on
/// Zen 4 the 512-bit variant is 30-50% slower per string on twitter/citm_catalog (equal on long strings).
/// </remarks>
internal static unsafe class StringParser
{
    /// <summary>
    /// Parses the string whose first character (after the opening quote) is at <paramref name="src"/>.
    /// The destination must have at least 64 bytes of slack after the unescaped content.
    /// </summary>
    /// <returns>Pointer one past the last unescaped byte written, or null if the string is invalid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Parse(byte* src, byte* end, byte* dst)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            return Parse256(src, end, dst);
        }
        return Parse128(src, end, dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte* Parse512(byte* src, byte* end, byte* dst)
    {
        while (end - src >= 64)
        {
            Vector512<byte> v = Vector512.Load(src);
            v.Store(dst);
            ulong bsBits = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
            ulong quoteBits = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                // The closing quote comes before any backslash.
                return dst + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                long r = Unescape(src + bsDist, end, dst + bsDist);
                if (r < 0)
                {
                    return null;
                }
                src += bsDist + (int)(r >> 32);
                dst += bsDist + (int)(uint)r;
            }
            else
            {
                src += 64;
                dst += 64;
            }
        }
        return ParseTail(src, end, dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte* Parse256(byte* src, byte* end, byte* dst)
    {
        while (end - src >= 32)
        {
            Vector256<byte> v = Vector256.Load(src);
            v.Store(dst);
            uint bsBits = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return dst + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                long r = Unescape(src + bsDist, end, dst + bsDist);
                if (r < 0)
                {
                    return null;
                }
                src += bsDist + (int)(r >> 32);
                dst += bsDist + (int)(uint)r;
            }
            else
            {
                src += 32;
                dst += 32;
            }
        }
        return ParseTail(src, end, dst);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte* Parse128(byte* src, byte* end, byte* dst)
    {
        while (end - src >= 16)
        {
            Vector128<byte> v = Vector128.Load(src);
            v.Store(dst);
            uint bsBits = Vector128.Equals(v, Vector128.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector128.Equals(v, Vector128.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return dst + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                long r = Unescape(src + bsDist, end, dst + bsDist);
                if (r < 0)
                {
                    return null;
                }
                src += bsDist + (int)(r >> 32);
                dst += bsDist + (int)(uint)r;
            }
            else
            {
                src += 16;
                dst += 16;
            }
        }
        return ParseTail(src, end, dst);
    }

    /// <summary>Byte-at-a-time loop for the last bytes of the input.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte* ParseTail(byte* src, byte* end, byte* dst)
    {
        while (src < end)
        {
            byte c = *src;
            if (c == (byte)'"')
            {
                return dst;
            }
            if (c == (byte)'\\')
            {
                long r = Unescape(src, end, dst);
                if (r < 0)
                {
                    return null;
                }
                src += (int)(r >> 32);
                dst += (int)(uint)r;
            }
            else
            {
                *dst++ = c;
                src++;
            }
        }
        return null; // unreachable for inputs accepted by stage 1 (the string is always closed)
    }

    /// <summary>
    /// Decodes the escape sequence at <paramref name="src"/> (which points to the backslash).
    /// Returns (bytes consumed &lt;&lt; 32) | bytes written, or -1 when invalid.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Unescape(byte* src, byte* end, byte* dst)
    {
        // Stage 1 guarantees a closing quote after any backslash inside a string, so src[1] is readable.
        byte escape = src[1];
        if (escape != (byte)'u')
        {
            byte value = CharTables.Unescape(escape);
            if (value == 0)
            {
                return -1;
            }
            *dst = value;
            return (2L << 32) | 1;
        }
        return UnescapeUnicode(src, end, dst);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long UnescapeUnicode(byte* src, byte* end, byte* dst)
    {
        if (end - src < 6)
        {
            return -1;
        }

        int codePoint = CharTables.HexToInt(src + 2);
        long consumed = 6;

        if ((uint)(codePoint - 0xD800) < 0x400)
        {
            // High surrogate: must be followed by \u + low surrogate.
            if (end - src < 12 || src[6] != (byte)'\\' || src[7] != (byte)'u')
            {
                return -1;
            }
            int low = CharTables.HexToInt(src + 8);
            uint lowBits = (uint)(low - 0xDC00);
            if (lowBits >= 0x400)
            {
                return -1;
            }
            codePoint = (((codePoint - 0xD800) << 10) | (int)lowBits) + 0x10000;
            consumed = 12;
        }
        else if ((uint)(codePoint - 0xDC00) < 0x400 || codePoint < 0)
        {
            // Lone low surrogate or invalid hex digit.
            return -1;
        }

        int written;
        if (codePoint < 0x80)
        {
            dst[0] = (byte)codePoint;
            written = 1;
        }
        else if (codePoint < 0x800)
        {
            dst[0] = (byte)(0xC0 | (codePoint >> 6));
            dst[1] = (byte)(0x80 | (codePoint & 0x3F));
            written = 2;
        }
        else if (codePoint < 0x10000)
        {
            dst[0] = (byte)(0xE0 | (codePoint >> 12));
            dst[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            dst[2] = (byte)(0x80 | (codePoint & 0x3F));
            written = 3;
        }
        else
        {
            dst[0] = (byte)(0xF0 | (codePoint >> 18));
            dst[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
            dst[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            dst[3] = (byte)(0x80 | (codePoint & 0x3F));
            written = 4;
        }
        return (consumed << 32) | (uint)written;
    }
}
