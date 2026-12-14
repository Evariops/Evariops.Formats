using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Tape layout (same idea as simdjson's DOM tape).</summary>
/// <remarks>
/// Each tape word is 64 bits: the top 8 bits hold the type character, the low 56 bits the payload.
/// <list type="bullet">
/// <item><c>r</c>: root. Word 0 points one past the final root word; the final root word points to 0.</item>
/// <item><c>{</c> / <c>[</c>: bits 0-31 = index one past the matching close word, bits 32-55 = element count (saturated at 0xFFFFFF).</item>
/// <item><c>}</c> / <c>]</c>: index of the matching open word.</item>
/// <item><c>"</c> (string value) / <c>k</c> (property name): bits 0-30 = offset of the unescaped UTF-8 bytes in the
/// string buffer, bits 31-55 = length. A length of <see cref="LongString"/> (32 MiB or more) means that the length
/// is in the 4 bytes before the content. Distinct types make every word self-describing: a forward reader needs no stack.</item>
/// <item><c>l</c> / <c>u</c> / <c>d</c>: bits 0-29 = input offset of the number's first byte (its text, for the exact
/// readers of <c>decimal</c> and <c>float</c>); the next word holds the int64 / uint64 / double bits.</item>
/// <item><c>t</c> / <c>f</c> / <c>n</c>: literals.</item>
/// </list>
/// </remarks>
internal static class TapeType
{
    public const byte Root = (byte)'r';
    public const byte StartObject = (byte)'{';
    public const byte EndObject = (byte)'}';
    public const byte StartArray = (byte)'[';
    public const byte EndArray = (byte)']';
    public const byte String = (byte)'"';
    public const byte Key = (byte)'k';
    public const byte Int64 = (byte)'l';
    public const byte UInt64 = (byte)'u';
    public const byte Double = (byte)'d';
    public const byte True = (byte)'t';
    public const byte False = (byte)'f';
    public const byte Null = (byte)'n';

    public const ulong PayloadMask = (1UL << 56) - 1;

    /// <summary>The input offset in the type word of a number (inputs are below 2^30 bytes).</summary>
    public const uint NumberOffsetMask = (1u << 30) - 1;

    /// <summary>Position of the length in a string word.</summary>
    public const int StringLengthShift = 31;

    /// <summary>Length field value meaning "the length is stored in the 4 bytes before the content".</summary>
    public const uint LongString = (1u << 25) - 1;
    public const uint MaxCount = 0xFFFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Make(byte type, ulong payload) => ((ulong)type << 56) | payload;
}

/// <summary>
/// Character tables. They are constant data: indexing a 256-entry table with a byte needs no bounds check,
/// and reading one costs a single load from a fixed address.
/// </summary>
internal static class CharTables
{
    /// <summary>1 for JSON whitespace and structural characters: the characters that may follow a scalar.</summary>
    private static ReadOnlySpan<byte> StructuralOrWhitespaceTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>Maps the character following a backslash to its unescaped value, 0 when invalid. 'u' is handled separately.</summary>
    private static ReadOnlySpan<byte> EscapeTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 34, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 47, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 92, 0, 0, 0,
        0, 0, 8, 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0, 10, 0, 0, 0, 13, 0, 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary>Hexadecimal digit value, -1 when the character is not a hex digit.</summary>
    private static ReadOnlySpan<sbyte> HexTable =>
    [
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, -1, -1, -1, -1, -1, -1,
        -1, 10, 11, 12, 13, 14, 15, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, 10, 11, 12, 13, 14, 15, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsStructuralOrWhitespace(byte c) => StructuralOrWhitespaceTable[c] != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Unescape(byte c) => EscapeTable[c];

    /// <summary>Parses the 4 hex digits at the start of <paramref name="hex"/>; the result is negative when one of them is invalid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int HexToInt(ReadOnlySpan<byte> hex)
    {
        ReadOnlySpan<sbyte> table = HexTable;
        int d0 = table[hex[0]], d1 = table[hex[1]], d2 = table[hex[2]], d3 = table[hex[3]];
        return (d0 << 12) | (d1 << 8) | (d2 << 4) | d3; // -1 digits make the result negative
    }
}
