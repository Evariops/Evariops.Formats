using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The characters a JSON string must escape (RFC 8259): <c>"</c>, <c>\</c> and the controls below U+0020; with
/// <see cref="SimdJsonWriter.EscapeHtml"/>, also those that matter when JSON is embedded in HTML or a script:
/// <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, <c>'</c>, U+2028 and U+2029.
/// </summary>
internal static class Escaping
{
    public static readonly SearchValues<char> Utf16 = SearchValues.Create(Characters());

    public static readonly SearchValues<byte> Utf8 = SearchValues.Create(Bytes());

    public static readonly SearchValues<char> Utf16Html = SearchValues.Create(Characters() + "<>&'\u2028\u2029");

    /// <summary>
    /// <see cref="Utf8"/> and the HTML-sensitive bytes; 0xE2, which starts U+2028 and U+2029 (E2 80 A8, E2 80 A9) and
    /// other characters, which the writer copies as they are.
    /// </summary>
    public static readonly SearchValues<byte> Utf8Html = SearchValues.Create([.. Bytes(), (byte)'<', (byte)'>', (byte)'&', (byte)'\'', 0xE2]);

    /// <summary>The letter of the two-character escape of <paramref name="c"/> (<c>n</c> for a line feed), 0 when it has none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte ShortForm(char c) => c < ShortForms.Length ? ShortForms[c] : (byte)0;

    /// <summary>Writes a character as <c>\uXXXX</c>, if that is how <see cref="HtmlEscapes"/> escape it.</summary>
    /// <param name="c">The character.</param>
    /// <param name="destination">Where to write it: 8 bytes, of which 6 count.</param>
    /// <returns>The bytes written: 0 for a character that is not escaped, or is in two.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int TryWriteLong(uint c, Span<byte> destination)
    {
        if (c < 0x20 ? ShortForms[(int)c] != 0 : (c | 2) != '>' && (c | 1) != '\'' && (c | 1) != 0x2029)
        {
            return 0;
        }
        // The four digits as numbers, the first one in the lowest byte, the second one always 0; then as characters, where
        // those from ten on are letters.
        uint digits = (c >> 12) | ((c & 0xF0) << 12) | ((c & 0xF) << 24);
        digits += 0x30303030 + ((((digits + 0x06060606) >> 4) & 0x01010101) * ('A' - '9' - 1));
        BinaryPrimitives.WriteUInt64LittleEndian(destination, ((ulong)digits << 16) | ('u' << 8) | '\\');
        return 6;
    }

    private static ReadOnlySpan<byte> ShortForms =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, (byte)'b', (byte)'t', (byte)'n', 0, (byte)'f', (byte)'r', 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, (byte)'"', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)'\\', 0, 0, 0,
    ];

    private static string Characters()
    {
        char[] chars = new char[34];
        for (int i = 0; i < 32; i++)
        {
            chars[i] = (char)i;
        }
        chars[32] = '"';
        chars[33] = '\\';
        return new string(chars);
    }

    private static byte[] Bytes()
    {
        byte[] bytes = new byte[34];
        for (int i = 0; i < 32; i++)
        {
            bytes[i] = (byte)i;
        }
        bytes[32] = (byte)'"';
        bytes[33] = (byte)'\\';
        return bytes;
    }
}

// The characters that strings escape, as a type: the vector loops are compiled for each. They are told apart by typeof, which
// the JIT resolves without inlining anything: a static member of an interface would take from the budget of the loops.

/// <summary>The minimal escaping: <see cref="Escaping.Utf16"/>, <see cref="Escaping.Utf8"/>.</summary>
internal readonly struct MinimalEscapes;

/// <summary>That of <see cref="SimdJsonWriter.EscapeHtml"/>: <see cref="Escaping.Utf16Html"/>, <see cref="Escaping.Utf8Html"/>.</summary>
internal readonly struct HtmlEscapes;
