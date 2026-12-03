using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace SimdJson.Internal;

/// <summary>
/// Unescapes a JSON string into the string buffer. Copies a vector at a time and looks for the first backslash
/// and quote in the copied block (simdjson's approach). Near the end of the input, where a full vector would
/// not fit, falls back to a byte loop.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Parse"/> is inlined into the tape builder, so it only handles the common case (the closing quote
/// comes before any backslash) and leaves escapes and the end of the input to out-of-line methods. This keeps
/// the tape builder small and its loop state in registers.
/// </para>
/// <para>
/// 256-bit blocks are used even when AVX-512 is available: most JSON strings are short, and measured on Zen 4
/// the 512-bit variant is 30-50% slower per string on twitter/citm_catalog (equal on long strings).
/// </para>
/// </remarks>
internal static class StringParser
{
    /// <summary>
    /// Parses the string whose first character (after the opening quote) is at <c>buf[src]</c> and writes the
    /// unescaped bytes to <c>dst[d..]</c>. The destination needs 64 bytes of slack after the unescaped content.
    /// </summary>
    /// <returns>The offset in <paramref name="dst"/> one past the last unescaped byte, or -1 if the string is invalid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Parse(ReadOnlySpan<byte> buf, int src, byte[] dst, int d)
    {
        // The string ends in this block without escapes when its first quote comes before its first backslash
        // (the masks alone tell, without reading the input again); a backslash first hands over to the general
        // loop. Plain offsets rather than cursor spans, and the array overload of CopyTo (no null test): this keeps
        // the fewest values live in the tape builder, where this method is inlined three times.
        if (Vector256.IsHardwareAccelerated)
        {
            while ((ulong)(uint)src + 32 <= (ulong)(uint)buf.Length)
            {
                Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
                v.CopyTo(dst, d);
                uint quote = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();
                uint backslash = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
                if (((backslash - 1) & quote) != 0)
                {
                    return d + BitOperations.TrailingZeroCount(quote);
                }
                if (backslash != 0)
                {
                    break;
                }
                src += 32;
                d += 32;
            }
            return ParseGeneral256(buf, src, dst, d);
        }

        while ((ulong)(uint)src + 16 <= (ulong)(uint)buf.Length)
        {
            Vector128<byte> v = Vector128.Create(buf.Slice(src, 16));
            v.CopyTo(dst, d);
            uint quote = Vector128.Equals(v, Vector128.Create((byte)'"')).ExtractMostSignificantBits();
            uint backslash = Vector128.Equals(v, Vector128.Create((byte)'\\')).ExtractMostSignificantBits();
            if (((backslash - 1) & quote) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quote);
            }
            if (backslash != 0)
            {
                break;
            }
            src += 16;
            d += 16;
        }
        return ParseGeneral128(buf, src, dst, d);
    }

    /// <summary>Same contract as <see cref="Parse"/>, for any destination span (not inlined; used for root scalars).</summary>
    public static int ParseGeneral(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
        => Vector256.IsHardwareAccelerated ? ParseGeneral256(buf, src, dst, d) : ParseGeneral128(buf, src, dst, d);

    /// <summary>Full algorithm with 512-bit blocks (escapes included). Kept for the tests and measurements.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral512(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 64)
        {
            Vector512<byte> v = Vector512.Create(buf.Slice(src, 64));
            v.CopyTo(dst.Slice(d, 64));
            ulong bsBits = Vector512.Equals(v, Vector512.Create((byte)'\\')).ExtractMostSignificantBits();
            ulong quoteBits = Vector512.Equals(v, Vector512.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 64;
                d += 64;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Full algorithm with 256-bit blocks (escapes included).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral256(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 32)
        {
            Vector256<byte> v = Vector256.Create(buf.Slice(src, 32));
            v.CopyTo(dst.Slice(d, 32));
            uint bsBits = Vector256.Equals(v, Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector256.Equals(v, Vector256.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    // Escapes often come in runs (\uXXXX\uXXXX...): decode them without reloading a block.
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 32;
                d += 32;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Full algorithm with 128-bit blocks (escapes included).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int ParseGeneral128(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while (buf.Length - src >= 16)
        {
            Vector128<byte> v = Vector128.Create(buf.Slice(src, 16));
            v.CopyTo(dst.Slice(d, 16));
            uint bsBits = Vector128.Equals(v, Vector128.Create((byte)'\\')).ExtractMostSignificantBits();
            uint quoteBits = Vector128.Equals(v, Vector128.Create((byte)'"')).ExtractMostSignificantBits();

            if (((bsBits - 1) & quoteBits) != 0)
            {
                return d + BitOperations.TrailingZeroCount(quoteBits);
            }

            if (((quoteBits - 1) & bsBits) != 0)
            {
                int bsDist = BitOperations.TrailingZeroCount(bsBits);
                src += bsDist;
                d += bsDist;
                do
                {
                    long r = Unescape(buf, src, dst, d);
                    if (r < 0)
                    {
                        return -1;
                    }
                    src += (int)(r >> 32);
                    d += (int)(uint)r;
                }
                while ((uint)src < (uint)buf.Length && buf[src] == (byte)'\\');
            }
            else
            {
                src += 16;
                d += 16;
            }
        }
        return ParseTail(buf, src, dst, d);
    }

    /// <summary>Byte-at-a-time loop for the last bytes of the input.</summary>
    private static int ParseTail(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        while ((uint)src < (uint)buf.Length)
        {
            byte c = buf[src];
            if (c == (byte)'"')
            {
                return d;
            }
            if (c == (byte)'\\')
            {
                long r = Unescape(buf, src, dst, d);
                if (r < 0)
                {
                    return -1;
                }
                src += (int)(r >> 32);
                d += (int)(uint)r;
            }
            else
            {
                dst[d++] = c;
                src++;
            }
        }
        return -1; // unreachable for inputs accepted by stage 1 (the string is always closed)
    }

    /// <summary>
    /// Decodes the escape sequence at <c>buf[src]</c> (the backslash).
    /// Returns (bytes consumed &lt;&lt; 32) | bytes written, or -1 when invalid.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Unescape(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        // Stage 1 guarantees that a byte follows every backslash inside a string (the string is closed).
        byte escape = buf[src + 1];
        if (escape != (byte)'u')
        {
            byte value = CharTables.Unescape(escape);
            if (value == 0)
            {
                return -1;
            }
            dst[d] = value;
            return (2L << 32) | 1;
        }
        return UnescapeUnicode(buf, src, dst, d);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long UnescapeUnicode(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        if (buf.Length - src < 6)
        {
            return -1;
        }

        int codePoint = CharTables.HexToInt(buf.Slice(src + 2, 4));
        long consumed = 6;

        if ((uint)(codePoint - 0xD800) < 0x400)
        {
            // High surrogate: must be followed by \u + low surrogate.
            if (buf.Length - src < 12 || buf[src + 6] != (byte)'\\' || buf[src + 7] != (byte)'u')
            {
                return -1;
            }
            int low = CharTables.HexToInt(buf.Slice(src + 8, 4));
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

        Span<byte> o = dst.Slice(d, 4);
        int written;
        if (codePoint < 0x80)
        {
            o[0] = (byte)codePoint;
            written = 1;
        }
        else if (codePoint < 0x800)
        {
            o[0] = (byte)(0xC0 | (codePoint >> 6));
            o[1] = (byte)(0x80 | (codePoint & 0x3F));
            written = 2;
        }
        else if (codePoint < 0x10000)
        {
            o[0] = (byte)(0xE0 | (codePoint >> 12));
            o[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            o[2] = (byte)(0x80 | (codePoint & 0x3F));
            written = 3;
        }
        else
        {
            o[0] = (byte)(0xF0 | (codePoint >> 18));
            o[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
            o[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            o[3] = (byte)(0x80 | (codePoint & 0x3F));
            written = 4;
        }
        return (consumed << 32) | (uint)written;
    }
}
