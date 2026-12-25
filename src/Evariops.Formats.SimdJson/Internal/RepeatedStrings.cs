using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// The last strings read for the members marked <see cref="SimdJsonRepeatedAttribute"/>, shared by every thread: a value that
/// comes again gives the string of the time before.
/// </summary>
/// <remarks>
/// <para>
/// A table where each string has one place, given by its bytes, and takes it from the one that was there. What it holds is
/// bounded, nothing has to be cleaned, and a string that is not found is created as it would be without the table.
/// Those it never keeps, long or not ASCII, are left to the reader, which has a transcoder for them.
/// </para>
/// <para>
/// No lock: a place is read once and written once, and a string is immutable. Two threads that miss the same one at the same
/// time each get their own, equal.
/// </para>
/// </remarks>
internal static class RepeatedStrings
{
    /// <summary>The longest string kept: an image with its digest fits. The table then holds 1.2 MB at most.</summary>
    internal const int MaxLength = 128;

    private const int IndexBits = 12;

    private static readonly string?[] s_strings = new string?[1 << IndexBits];

    /// <summary>
    /// The string whose UTF-8 bytes are <paramref name="utf8"/>, which are valid; <c>null</c> for one that the table does not
    /// keep: empty, longer than <see cref="MaxLength"/>, or not all ASCII.
    /// </summary>
    public static string? Get(ReadOnlySpan<byte> utf8)
    {
        if ((uint)(utf8.Length - 1) >= MaxLength)
        {
            return null;
        }
        ref string? place = ref s_strings[Index(utf8)];
        string? last = place;
        // Never equal when a byte is not ASCII: those strings are not kept, since their length is not that of their bytes.
        if (last is not null && last.Length == utf8.Length && Ascii.Equals(utf8, last))
        {
            return last;
        }
        if (!Ascii.IsValid(utf8))
        {
            return null;
        }
        string value = Encoding.Latin1.GetString(utf8);
        place = value;
        return value;
    }

    /// <summary>
    /// The place of a string of 1 to <see cref="MaxLength"/> bytes. All of them count: names of one kind often differ by a few
    /// characters in the middle.
    /// </summary>
    internal static int Index(ReadOnlySpan<byte> utf8)
    {
        const ulong Factor = 0x9E37_79B9_7F4A_7C15; // 2^64 divided by the golden ratio
        ulong hash = (ulong)utf8.Length;
        if (utf8.Length >= 8)
        {
            ReadOnlySpan<byte> rest = utf8;
            while (rest.Length > 8)
            {
                hash = BitOperations.RotateLeft((hash ^ BinaryPrimitives.ReadUInt64LittleEndian(rest)) * Factor, 29);
                rest = rest.Slice(8);
            }
            hash ^= BinaryPrimitives.ReadUInt64LittleEndian(utf8.Slice(utf8.Length - 8)); // overlaps the word before
        }
        else if (utf8.Length >= 4)
        {
            hash ^= BinaryPrimitives.ReadUInt32LittleEndian(utf8) | ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(utf8.Slice(utf8.Length - 4)) << 32);
        }
        else
        {
            hash ^= ((ulong)utf8[0] << 8) | ((ulong)utf8[utf8.Length >> 1] << 16) | ((ulong)utf8[^1] << 24);
        }
        hash *= Factor;
        return (int)((hash ^ (hash >> 32)) * Factor >> (64 - IndexBits));
    }
}
