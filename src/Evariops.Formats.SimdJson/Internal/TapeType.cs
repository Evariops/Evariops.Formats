using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Tape layout (same idea as simdjson's DOM tape).</summary>
/// <remarks>
/// Each tape word is 64 bits: the top 8 bits hold the type character, the low 56 bits the payload.
/// <list type="bullet">
/// <item><c>r</c>: root. Word 0 points one past the final root word; the final root word points to 0. The documents
/// of a stream that one call of the tape builder builds follow one another, each one ending with a root word that
/// holds the structural after it (see <c>TapeBuilder.BuildNext</c>).</item>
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

    /// <summary>The payload of a word, below its type byte (tests).</summary>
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
