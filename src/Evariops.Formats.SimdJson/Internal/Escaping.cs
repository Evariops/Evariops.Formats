using System.Buffers;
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
