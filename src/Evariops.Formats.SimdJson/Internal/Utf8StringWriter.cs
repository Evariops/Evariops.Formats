using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Copies UTF-8 strings, checked for escapes in the same pass: what <see cref="JsonStringWriter"/> does of UTF-16 ones.
/// </summary>
internal static class Utf8StringWriter
{
    /// <summary>Copies a UTF-8 string that has nothing to escape, with its quotes.</summary>
    /// <param name="source">The string, whose validity is not checked.</param>
    /// <param name="destination">Where to write it.</param>
    /// <param name="isAscii">Whether it is ASCII, which is always valid.</param>
    /// <returns>
    /// The bytes written, or 0 when the string must be written another way: it has characters to escape, or
    /// <paramref name="destination"/> may be too small. What was written there means nothing then.
    /// </returns>
    public static int TryCopy<TEscapes>(ReadOnlySpan<byte> source, Span<byte> destination, out bool isAscii)
        where TEscapes : struct
    {
        int length = source.Length;
        isAscii = true;
        if (destination.Length < 2 || length > destination.Length - 2)
        {
            return 0;
        }
        destination[0] = (byte)'"';
        destination[length + 1] = (byte)'"';
        Span<byte> body = destination.Slice(1, length);
        if (!Vector256.IsHardwareAccelerated && length >= 32)
        {
            return TryCopyPairs<TEscapes>(source, body, out isAscii) ? length + 2 : 0;
        }
        if (length >= 32)
        {
            Vector256<byte> seen = Vector256<byte>.Zero;
            int last = length - 32;
            for (int i = 0; ; i = Math.Min(i + 32, last))
            {
                Vector256<byte> bytes = Vector256.Create(source.Slice(i));
                bytes.CopyTo(body.Slice(i));
                seen |= bytes;
                if (Escaped(bytes) != Vector256<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Html(bytes) != Vector256<byte>.Zero))
                {
                    return 0;
                }
                if (i == last)
                {
                    isAscii = seen.ExtractMostSignificantBits() == 0;
                    return length + 2;
                }
            }
        }
        Vector128<byte> all;
        if (length >= 16)
        {
            // Two vectors, or two halves of one, which overlap unless the string fills them.
            Vector128<byte> first = Vector128.Create(source), end = Vector128.Create(source.Slice(length - 16));
            first.CopyTo(body);
            end.CopyTo(body.Slice(length - 16));
            all = first | end;
            if ((Escaped(first) | Escaped(end)) != Vector128<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && (Html(first) | Html(end)) != Vector128<byte>.Zero))
            {
                return 0;
            }
        }
        else if (length >= 4)
        {
            if (length >= 8)
            {
                ulong first = BinaryPrimitives.ReadUInt64LittleEndian(source), end = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(length - 8));
                BinaryPrimitives.WriteUInt64LittleEndian(body, first);
                BinaryPrimitives.WriteUInt64LittleEndian(body.Slice(length - 8), end);
                all = Vector128.Create(first, end).AsByte();
            }
            else
            {
                uint first = BinaryPrimitives.ReadUInt32LittleEndian(source), end = BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(length - 4));
                BinaryPrimitives.WriteUInt32LittleEndian(body, first);
                BinaryPrimitives.WriteUInt32LittleEndian(body.Slice(length - 4), end);
                all = Vector128.Create(first | ((ulong)end << 32)).AsByte();
            }
            if (Escaped(all) != Vector128<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && Html(all) != Vector128<byte>.Zero))
            {
                return 0;
            }
        }
        else
        {
            uint seen = 0;
            for (int i = 0; i < source.Length && i < body.Length; i++)
            {
                uint c = source[i];
                seen |= c;
                if (c < 0x20 || c == '"' || c == '\\' || (typeof(TEscapes) == typeof(HtmlEscapes) && ((c | 2) == '>' || (c | 1) == '\'' || c == 0xE2)))
                {
                    return 0;
                }
                body[i] = (byte)c;
            }
            isAscii = seen < 0x80;
            return length + 2;
        }
        isAscii = (all & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero;
        return length + 2;
    }

    /// <summary>The same of 32 bytes or more, in two registers at a time, for the CPUs that have no wider ones.</summary>
    private static bool TryCopyPairs<TEscapes>(ReadOnlySpan<byte> source, Span<byte> body, out bool isAscii)
        where TEscapes : struct
    {
        Vector128<byte> seen = Vector128<byte>.Zero;
        isAscii = true;
        int last = source.Length - 32;
        for (int i = 0; ; i = Math.Min(i + 32, last))
        {
            ReadOnlySpan<byte> from = source.Slice(i, 32);
            Span<byte> to = body.Slice(i, 32);
            Vector128<byte> first = Vector128.Create(from), second = Vector128.Create(from.Slice(16));
            first.CopyTo(to);
            second.CopyTo(to.Slice(16));
            seen |= first | second;
            if ((Escaped(first) | Escaped(second)) != Vector128<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && (Html(first) | Html(second)) != Vector128<byte>.Zero))
            {
                return false;
            }
            if (i == last)
            {
                isAscii = (seen & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero;
                return true;
            }
        }
    }

    /// <summary>Copies 16 bytes. Returns how many come before the first one to escape.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CopyPlain<TEscapes>(ReadOnlySpan<byte> source, Span<byte> destination)
        where TEscapes : struct
    {
        Vector128<byte> bytes = Vector128.Create(source);
        bytes.CopyTo(destination);
        Vector128<byte> special = Escaped(bytes);
        if (typeof(TEscapes) == typeof(HtmlEscapes))
        {
            special |= Html(bytes);
        }
        return Math.Min(ByteMask.First(ByteMask.Of(special)), 16);
    }

    /// <summary>
    /// The bytes that a string escapes whatever the escaping.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Escaped(Vector256<byte> bytes)
        => Vector256.LessThan(bytes, Vector256.Create((byte)0x20)) | Vector256.Equals(bytes, Vector256.Create((byte)'"')) | Vector256.Equals(bytes, Vector256.Create((byte)'\\'));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Escaped(Vector128<byte> bytes)
        => Vector128.LessThan(bytes, Vector128.Create((byte)0x20)) | Vector128.Equals(bytes, Vector128.Create((byte)'"')) | Vector128.Equals(bytes, Vector128.Create((byte)'\\'));

    // Those of EscapeHtml only, and each 0xE2: see Escaping.Utf8Html. Two comparisons for four characters: < and > differ in
    // one bit, & and ' too.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector256<byte> Html(Vector256<byte> bytes)
        => Vector256.Equals(bytes | Vector256.Create((byte)2), Vector256.Create((byte)'>')) | Vector256.Equals(bytes | Vector256.Create((byte)1), Vector256.Create((byte)'\''))
            | Vector256.Equals(bytes, Vector256.Create((byte)0xE2));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Html(Vector128<byte> bytes)
        => Vector128.Equals(bytes | Vector128.Create((byte)2), Vector128.Create((byte)'>')) | Vector128.Equals(bytes | Vector128.Create((byte)1), Vector128.Create((byte)'\''))
            | Vector128.Equals(bytes, Vector128.Create((byte)0xE2));
}
