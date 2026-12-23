using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Writes strings with their quotes, checked for escapes and narrowed to bytes in the same pass, where a search and then a
/// transcoding read them twice. Only for the minimal escaping (<see cref="Escaping.Utf16"/>).
/// </summary>
internal static class JsonStringWriter
{
    /// <summary>What <see cref="WritePrefix"/> may write in one step: a vector of 16 bytes, then an escape of 6.</summary>
    private const int PrefixRoom = 16 + 6;

    /// <summary>
    /// The library's one use of MemoryMarshal: vectors do not load from a span of char. The span keeps its length and its
    /// bounds checks, and any 2 bytes make a valid ushort.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#pragma warning disable RS0030
    private static ReadOnlySpan<ushort> CodeUnits(ReadOnlySpan<char> text) => MemoryMarshal.Cast<char, ushort>(text);
#pragma warning restore RS0030

    /// <summary>Writes an ASCII string that has nothing to escape.</summary>
    /// <returns>
    /// The bytes written, or 0 when the string must be written another way: it has other characters, or
    /// <paramref name="destination"/> may be too small. What was written there means nothing then.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryWriteAscii(ReadOnlySpan<char> value, Span<byte> destination)
    {
        int length = value.Length;
        if (destination.Length < 2 || length > destination.Length - 2 || (!Vector128.IsHardwareAccelerated && length >= 4))
        {
            return 0;
        }
        ReadOnlySpan<ushort> source = CodeUnits(value);
        destination[0] = (byte)'"';
        destination[length + 1] = (byte)'"';
        Span<byte> body = destination.Slice(1, length);
        bool written = Vector512.IsHardwareAccelerated && length >= 32 ? TryNarrow512(source, body)
            : Vector256.IsHardwareAccelerated && length >= 16 ? TryNarrow256(source, body)
            : AdvSimd.Arm64.IsSupported && length >= 16 ? TryNarrowPairs(source, body)
            : length >= 8 ? TryNarrow128(source, body)
            : length >= 4 ? TryNarrow4To7(source, body)
            : TryNarrowUpTo3(source, body);
        return written ? length + 2 : 0;
    }

    /// <summary>
    /// Writes the opening quote, then the text and its escapes up to the first character beyond ASCII, or for as long as
    /// <paramref name="destination"/> surely has room.
    /// </summary>
    /// <param name="value">The string.</param>
    /// <param name="destination">Where to write it.</param>
    /// <param name="written">The bytes written, 0 when not even the quote is.</param>
    /// <returns>The characters written: the caller writes the others, and the closing quote.</returns>
    public static int WritePrefix(ReadOnlySpan<char> value, Span<byte> destination, out int written)
    {
        written = 0;
        // Not on ARM64: a version with NEON was 8% to 28% slower than .NET's search and transcoding, which take over (M4 Pro).
        if (!Vector256.IsHardwareAccelerated || destination.Length < 1 + PrefixRoom)
        {
            return 0;
        }
        ReadOnlySpan<ushort> source = CodeUnits(value);
        destination[0] = (byte)'"';
        int read = 0, position = 1;
        while (read < source.Length && position <= destination.Length - PrefixRoom)
        {
            uint c = source[read];
            if (c >= 0x80)
            {
                break;   // Utf8.FromUtf16 is faster on such text
            }
            if (read <= source.Length - Vector256<ushort>.Count)
            {
                // All 16 are written, those before the first special character count.
                Vector256<ushort> units = Vector256.Create(source.Slice(read));
                uint special = Special(units).ExtractMostSignificantBits();
                Vector256.Narrow(units, units).GetLower().CopyTo(destination.Slice(position));
                int plain = special == 0 ? Vector256<ushort>.Count : BitOperations.TrailingZeroCount(special);
                read += plain;
                position += plain;
                if (special == 0)
                {
                    continue;
                }
                c = source[read];
                if (c >= 0x80)
                {
                    break;
                }
            }
            read++;
            if (c >= 0x20 && c != '"' && c != '\\')
            {
                destination[position++] = (byte)c;
                continue;
            }
            byte letter = Escaping.ShortForm((char)c);
            destination[position] = (byte)'\\';
            if (letter != 0)
            {
                destination[position + 1] = letter;
                position += 2;
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(position + 1), 0x00303075);   // u00, and a byte overwritten below
                destination[position + 4] = (byte)('0' + (c >> 4));
                destination[position + 5] = "0123456789ABCDEF"u8[(int)(c & 0xF)];
                position += 6;
            }
        }
        written = position;
        return read;
    }

    // ------------------------------------------------------------------ what must not be copied as it is

    // c - 0x20 >= 0x60, unsigned: a control character, or one beyond ASCII. Then the quote and the backslash.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSpecial(uint c) => c - 0x20 >= 0x60 || c == '"' || c == '\\';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Special(Vector128<ushort> c) =>
        Vector128.GreaterThanOrEqual(c - Vector128.Create((ushort)0x20), Vector128.Create((ushort)0x60))
        | Vector128.Equals(c, Vector128.Create((ushort)'"')) | Vector128.Equals(c, Vector128.Create((ushort)'\\'));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Special(Vector256<ushort> c) =>
        Vector256.GreaterThanOrEqual(c - Vector256.Create((ushort)0x20), Vector256.Create((ushort)0x60))
        | Vector256.Equals(c, Vector256.Create((ushort)'"')) | Vector256.Equals(c, Vector256.Create((ushort)'\\'));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Special(Vector512<ushort> c) =>
        Vector512.GreaterThanOrEqual(c - Vector512.Create((ushort)0x20), Vector512.Create((ushort)0x60))
        | Vector512.Equals(c, Vector512.Create((ushort)'"')) | Vector512.Equals(c, Vector512.Create((ushort)'\\'));

    /// <summary>
    /// The same of 16 characters narrowed by <see cref="Narrow"/>: a character beyond 0xFF is 0xFF there, and so special too.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Special(Vector128<byte> c) =>
        Vector128.GreaterThanOrEqual(c - Vector128.Create((byte)0x20), Vector128.Create((byte)0x60))
        | Vector128.Equals(c, Vector128.Create((byte)'"')) | Vector128.Equals(c, Vector128.Create((byte)'\\'));

    /// <summary>16 characters as bytes, those that do not fit as 0xFF (NEON).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(ReadOnlySpan<ushort> source)
        => AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(Vector128.Create(source)), Vector128.Create(source.Slice(8)));

    // ------------------------------------------------------------------ one length of vector each

    // body has the length of source. The last vector ends with the text: it overlaps the one before, rather than leave a
    // rest to a loop.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrowUpTo3(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        for (int i = 0; i < source.Length && i < body.Length; i++)
        {
            uint c = source[i];
            if (IsSpecial(c))
            {
                return false;
            }
            body[i] = (byte)c;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrow4To7(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        Vector128<ushort> units = Vector128.Create(Vector64.Create(source), Vector64.Create(source.Slice(source.Length - 4)));
        if (Special(units) != Vector128<ushort>.Zero)
        {
            return false;
        }
        ulong bytes = Vector128.Narrow(units, units).AsUInt64().ToScalar();
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(body.Slice(body.Length - 4), (uint)(bytes >> 32));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrow128(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        int last = source.Length - Vector128<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector128<ushort>.Count, last))
        {
            Vector128<ushort> units = Vector128.Create(source.Slice(i));
            if (Special(units) != Vector128<ushort>.Zero)
            {
                return false;
            }
            Vector128.Narrow(units, units).GetLower().CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }

    /// <summary>16 characters at a time in two registers: narrowed first, so that one vector is checked rather than two.</summary>
    private static bool TryNarrowPairs(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        int last = source.Length - 16;
        for (int i = 0; ; i = Math.Min(i + 16, last))
        {
            Vector128<byte> bytes = Narrow(source.Slice(i, 16));
            if (Special(bytes) != Vector128<byte>.Zero)
            {
                return false;
            }
            bytes.CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }

    private static bool TryNarrow256(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        int last = source.Length - Vector256<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector256<ushort>.Count, last))
        {
            Vector256<ushort> units = Vector256.Create(source.Slice(i));
            if (Special(units) != Vector256<ushort>.Zero)
            {
                return false;
            }
            Vector256.Narrow(units, units).GetLower().CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }

    private static bool TryNarrow512(ReadOnlySpan<ushort> source, Span<byte> body)
    {
        int last = source.Length - Vector512<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector512<ushort>.Count, last))
        {
            Vector512<ushort> units = Vector512.Create(source.Slice(i));
            if (Special(units) != Vector512<ushort>.Zero)
            {
                return false;
            }
            Vector512.Narrow(units, units).GetLower().CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }
}
