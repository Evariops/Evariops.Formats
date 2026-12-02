using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SimdJson.Internal;

/// <summary>Tape layout (same idea as simdjson's DOM tape).</summary>
/// <remarks>
/// Each tape word is 64 bits: the top 8 bits hold the type character, the low 56 bits the payload.
/// <list type="bullet">
/// <item><c>r</c>: root. Word 0 points one past the final root word; the final root word points to 0.</item>
/// <item><c>{</c> / <c>[</c>: bits 0-31 = index one past the matching close word, bits 32-55 = element count (saturated at 0xFFFFFF).</item>
/// <item><c>}</c> / <c>]</c>: index of the matching open word.</item>
/// <item><c>"</c>: offset in the string buffer, where a 32-bit length is followed by the UTF-8 bytes.</item>
/// <item><c>l</c> / <c>u</c> / <c>d</c>: the next word holds the int64 / uint64 / double bits.</item>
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
    public const byte Int64 = (byte)'l';
    public const byte UInt64 = (byte)'u';
    public const byte Double = (byte)'d';
    public const byte True = (byte)'t';
    public const byte False = (byte)'f';
    public const byte Null = (byte)'n';

    public const ulong PayloadMask = (1UL << 56) - 1;
    public const uint MaxCount = 0xFFFFFF;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Make(byte type, ulong payload) => ((ulong)type << 56) | payload;
}

internal static class CharTables
{
    /// <summary>1 for JSON whitespace and structural characters: the characters that may follow a scalar.</summary>
    internal static readonly byte[] StructuralOrWhitespace = BuildStructuralOrWhitespace();

    /// <summary>Maps the character following a backslash to its unescaped value, 0 when invalid. 'u' is handled separately.</summary>
    internal static readonly byte[] EscapeMap = BuildEscapeMap();

    /// <summary>Hexadecimal digit value, -1 when the character is not a hex digit.</summary>
    internal static readonly int[] HexValue = BuildHexValue();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsStructuralOrWhitespace(byte c)
        => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(StructuralOrWhitespace), c) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Unescape(byte c)
        => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(EscapeMap), c);

    /// <summary>Parses 4 hex digits; the result is negative when one of them is invalid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe int HexToInt(byte* p)
    {
        ref int table = ref MemoryMarshal.GetArrayDataReference(HexValue);
        return (Unsafe.Add(ref table, p[0]) << 12)
             | (Unsafe.Add(ref table, p[1]) << 8)
             | (Unsafe.Add(ref table, p[2]) << 4)
             | Unsafe.Add(ref table, p[3]);
    }

    private static byte[] BuildStructuralOrWhitespace()
    {
        var table = new byte[256];
        foreach (char c in " \t\n\r,:[]{}")
        {
            table[c] = 1;
        }
        return table;
    }

    private static byte[] BuildEscapeMap()
    {
        var table = new byte[256];
        table['"'] = (byte)'"';
        table['\\'] = (byte)'\\';
        table['/'] = (byte)'/';
        table['b'] = 0x08;
        table['f'] = 0x0C;
        table['n'] = 0x0A;
        table['r'] = 0x0D;
        table['t'] = 0x09;
        return table;
    }

    private static int[] BuildHexValue()
    {
        var table = new int[256];
        table.AsSpan().Fill(-1);
        for (int i = 0; i < 10; i++)
        {
            table['0' + i] = i;
        }
        for (int i = 0; i < 6; i++)
        {
            table['a' + i] = 10 + i;
            table['A' + i] = 10 + i;
        }
        return table;
    }
}
