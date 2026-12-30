using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Writes ASCII strings with their quotes, checked for escapes and narrowed to bytes in the same pass, where a search and
/// then a transcoding read them twice. The other strings are for <see cref="Utf16Text"/>.
/// </summary>
internal static class JsonStringWriter
{
    /// <summary>Writes an ASCII string that has nothing to escape.</summary>
    /// <returns>
    /// The bytes written, or 0 when the string must be written another way: it has other characters, or
    /// <paramref name="destination"/> may be too small. What was written there means nothing then.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryWriteAscii<TEscapes>(ReadOnlySpan<char> value, Span<byte> destination)
        where TEscapes : struct
    {
        int length = value.Length;
        if (destination.Length < 2 || length > destination.Length - 2 || (!Vector128.IsHardwareAccelerated && length >= 4))
        {
            return 0;
        }
        ReadOnlySpan<ushort> source = CodeUnits.Of(value);
        destination[0] = (byte)'"';
        destination[length + 1] = (byte)'"';
        Span<byte> body = destination.Slice(1, length);
        bool written = Vector512.IsHardwareAccelerated && length >= 32 ? TryNarrow512<TEscapes>(source, body)
            : Vector256.IsHardwareAccelerated && length >= 16 ? TryNarrow256<TEscapes>(source, body)
            : AdvSimd.Arm64.IsSupported && length >= 16 ? TryNarrowPairs<TEscapes>(source, body)
            : length >= 8 ? TryNarrow128<TEscapes>(source, body)
            : length >= 4 ? TryNarrow4To7<TEscapes>(source, body)
            : TryNarrowUpTo3<TEscapes>(source, body);
        return written ? length + 2 : 0;
    }

    // ------------------------------------------------------------------ what must not be copied as it is

    // c - 0x20 >= 0x60, unsigned: a control character, or one beyond ASCII. Then the quote and the backslash.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSpecial<TEscapes>(uint c)
        where TEscapes : struct
        => c - 0x20 >= 0x60 || c == '"' || c == '\\' || (typeof(TEscapes) == typeof(HtmlEscapes) && ((c | 2) == '>' || (c | 1) == '\''));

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

    // The others of EscapeHtml: two comparisons for four characters, < and > differ in one bit, & and ' too. They are tested
    // apart: what is made of both in a variable, or in a conditional expression, the JIT no longer tests in one instruction.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Markup(Vector128<ushort> c)
        => Vector128.Equals(c | Vector128.Create((ushort)2), Vector128.Create((ushort)'>')) | Vector128.Equals(c | Vector128.Create((ushort)1), Vector128.Create((ushort)'\''));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> Markup(Vector256<ushort> c)
        => Vector256.Equals(c | Vector256.Create((ushort)2), Vector256.Create((ushort)'>')) | Vector256.Equals(c | Vector256.Create((ushort)1), Vector256.Create((ushort)'\''));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Markup(Vector512<ushort> c)
        => Vector512.Equals(c | Vector512.Create((ushort)2), Vector512.Create((ushort)'>')) | Vector512.Equals(c | Vector512.Create((ushort)1), Vector512.Create((ushort)'\''));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Markup(Vector128<byte> c)
        => Vector128.Equals(c | Vector128.Create((byte)2), Vector128.Create((byte)'>')) | Vector128.Equals(c | Vector128.Create((byte)1), Vector128.Create((byte)'\''));

    /// <summary>16 characters as bytes, those that do not fit as 0xFF (NEON).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> Narrow(ReadOnlySpan<ushort> source)
        => AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(Vector128.Create(source)), Vector128.Create(source.Slice(8)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ToBytes(Vector128<ushort> ascii) => CodeUnits.ToBytes(ascii, ascii).AsUInt64().ToScalar();

    // ------------------------------------------------------------------ one length of vector each

    // body has the length of source. The last vector ends with the text: it overlaps the one before, rather than leave a
    // rest to a loop.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrowUpTo3<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        for (int i = 0; i < source.Length && i < body.Length; i++)
        {
            uint c = source[i];
            if (IsSpecial<TEscapes>(c))
            {
                return false;
            }
            body[i] = (byte)c;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrow4To7<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        // From two registers: the JIT makes a vector of two Vector64 in memory, and the CPU waits for it there.
        Vector128<ushort> units = FreshVector.Create(Vector64.Create(source).AsUInt64().ToScalar(), Vector64.Create(source.Slice(source.Length - 4)).AsUInt64().ToScalar()).AsUInt16();
        if (Special(units) != Vector128<ushort>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Markup(units) != Vector128<ushort>.Zero))
        {
            return false;
        }
        ulong bytes = ToBytes(units);
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(body.Slice(body.Length - 4), (uint)(bytes >> 32));
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryNarrow128<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        int last = source.Length - Vector128<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector128<ushort>.Count, last))
        {
            Vector128<ushort> units = Vector128.Create(source.Slice(i));
            if (Special(units) != Vector128<ushort>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Markup(units) != Vector128<ushort>.Zero))
            {
                return false;
            }
            BinaryPrimitives.WriteUInt64LittleEndian(body.Slice(i), ToBytes(units));
            if (i == last)
            {
                return true;
            }
        }
    }

    /// <summary>16 characters at a time in two registers: narrowed first, so that one vector is checked rather than two.</summary>
    private static bool TryNarrowPairs<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        int last = source.Length - 16;
        for (int i = 0; ; i = Math.Min(i + 16, last))
        {
            Vector128<byte> bytes = Narrow(source.Slice(i, 16));
            if (Special(bytes) != Vector128<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Markup(bytes) != Vector128<byte>.Zero))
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

    private static bool TryNarrow256<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        int last = source.Length - Vector256<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector256<ushort>.Count, last))
        {
            Vector256<ushort> units = Vector256.Create(source.Slice(i));
            if (Special(units) != Vector256<ushort>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Markup(units) != Vector256<ushort>.Zero))
            {
                return false;
            }
            CodeUnits.ToBytes(units).CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }

    private static bool TryNarrow512<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> body)
        where TEscapes : struct
    {
        int last = source.Length - Vector512<ushort>.Count;
        for (int i = 0; ; i = Math.Min(i + Vector512<ushort>.Count, last))
        {
            Vector512<ushort> units = Vector512.Create(source.Slice(i));
            if (Special(units) != Vector512<ushort>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Markup(units) != Vector512<ushort>.Zero))
            {
                return false;
            }
            CodeUnits.ToBytes(units).CopyTo(body.Slice(i));
            if (i == last)
            {
                return true;
            }
        }
    }
}
