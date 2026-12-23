using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The usual forms of the values that Utf8Parser reads. False means any other form, valid or not: Utf8Parser then reads it
/// or refuses it.
/// </summary>
internal static class ValueParser
{
    /// <summary>
    /// Whether <paramref name="text"/>, digits with a point for <see cref="TryDecimal"/>, is a valid JSON number: a digit on both
    /// sides of the point, no zero before another digit, and after the number a byte that may follow it.
    /// </summary>
    /// <param name="text">The bytes at <paramref name="start"/> that a number may have.</param>
    /// <param name="input">The JSON text.</param>
    /// <param name="start">The offset of the number in <paramref name="input"/>.</param>
    public static bool IsPlainDecimal(ReadOnlySpan<byte> text, ReadOnlySpan<byte> input, int start)
    {
        int first = text[0] == (byte)'-' ? 1 : 0;
        int end = start + text.Length;
        return text.Length >= first + 3 && (uint)(text[first] - '0') <= 9 && (text[first] != (byte)'0' || text[first + 1] == (byte)'.')
            && (uint)(text[^1] - '0') <= 9 && (uint)end < (uint)input.Length && CharTables.IsStructuralOrWhitespace(input[end]);
    }

    /// <summary>Reads digits around a point, 18 at most, which are not all zeros.</summary>
    /// <param name="text">A number that is valid JSON.</param>
    /// <param name="value">The value, with the scale of the text.</param>
    public static bool TryDecimal(ReadOnlySpan<byte> text, out decimal value)
    {
        value = 0;
        if (text.Length is 0 or > 19)
        {
            return false;
        }
        bool negative = text[0] == (byte)'-';
        ulong digits = 0;
        int point = -1;
        for (int i = negative ? 1 : 0; i < text.Length; i++)
        {
            uint digit = (uint)(text[i] - '0');
            if (digit <= 9)
            {
                digits = (digits * 10) + digit;
            }
            else if (text[i] == (byte)'.' && point < 0)
            {
                point = i;
            }
            else
            {
                return false;   // an exponent
            }
        }
        if (point < 0 || digits == 0)
        {
            return false;
        }
        value = new decimal((int)(uint)digits, (int)(uint)(digits >> 32), 0, negative, (byte)(text.Length - point - 1));
        return true;
    }

    /// <summary>Reads the 32 hexadecimal digits of <c>00000000-0000-0000-0000-000000000000</c> in two vectors.</summary>
    /// <param name="text">36 bytes.</param>
    /// <param name="value">The value.</param>
    public static bool TryGuid(ReadOnlySpan<byte> text, out Guid value)
    {
        const byte None = 0xFF;   // no byte: a zero
        value = default;
        if (!Vector128.IsHardwareAccelerated || text.Length != 36 || text[8] != '-' || text[13] != '-' || text[18] != '-' || text[23] != '-')
        {
            return false;
        }
        Vector128<byte> first = Vector128.Shuffle(Vector128.Create(text), Vector128.Create(0, 1, 2, 3, 4, 5, 6, 7, 9, 10, 11, 12, None, None, None, None))
            | Vector128.Shuffle(Vector128.Create(text.Slice(2)), Vector128.Create(None, None, None, None, None, None, None, None, None, None, None, None, 12, 13, 14, 15));
        Vector128<byte> second = Vector128.Shuffle(Vector128.Create(text.Slice(19)), Vector128.Create(0, 1, 2, 3, None, None, None, None, None, None, None, None, None, None, None, None))
            | Vector128.Shuffle(Vector128.Create(text.Slice(20)), Vector128.Create(None, None, None, None, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15));
        Vector128<ushort> high = Bytes(first, out Vector128<byte> firstValid), low = Bytes(second, out Vector128<byte> secondValid);
        if ((firstValid & secondValid) != Vector128<byte>.AllBitsSet)
        {
            return false;
        }
        // In the order of a Guid's fields, little-endian ones: the constructor then copies 16 bytes at once, and so does the
        // caller. Field by field, the copy of the whole would wait for each of them to reach the cache.
        Span<byte> bytes = stackalloc byte[16];
        Vector128.Shuffle(Vector128.Narrow(high, low), Vector128.Create(3, 2, 1, 0, 5, 4, 7, 6, (byte)8, 9, 10, 11, 12, 13, 14, 15)).CopyTo(bytes);
        value = new Guid(bytes, bigEndian: false);
        return true;
    }

    /// <summary>The 8 bytes that 16 hexadecimal digits give, and which of these are digits indeed.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Bytes(Vector128<byte> text, out Vector128<byte> valid)
    {
        Vector128<byte> digit = text - Vector128.Create((byte)'0');
        Vector128<byte> letter = (text | Vector128.Create((byte)0x20)) - Vector128.Create((byte)'a');
        Vector128<byte> isDigit = Vector128.LessThan(digit, Vector128.Create((byte)10));
        valid = isDigit | Vector128.LessThan(letter, Vector128.Create((byte)6));
        Vector128<ushort> nibbles = Vector128.ConditionalSelect(isDigit, digit, letter + Vector128.Create((byte)10)).AsUInt16();
        return ((nibbles << 4) | (nibbles >>> 8)) & Vector128.Create((ushort)0xFF);   // the first digit is the high half
    }
}
