using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Writes text as the content of a JSON string: transcodes it to UTF-8 and escapes it in the same pass.
/// </summary>
/// <remarks>
/// <para>
/// Each UTF-16 unit gets a lane of 32 bits, where its bytes are made: one to three, the last one always third in the lane, or
/// the two characters of a short escape (<c>\"</c>, <c>\n</c>). Both units of a surrogate pair make two of its four bytes.
/// What a lane does not use stays zero, which no text has: U+0000 is escaped. The zeros are then squeezed out, with
/// <c>vpcompressb</c> or with a shuffle from a table.
/// </para>
/// <para>
/// NEON has the same lanes, 8 units at a time, and narrower ones for the text that needs no more.
/// </para>
/// </remarks>
internal static partial class Utf16Text
{
    /// <summary>The bytes that a step may write from where it starts, whatever it keeps of them.</summary>
    private const int Room = 64;

    /// <summary>Whether <see cref="Write"/> can run.</summary>
    public static bool IsSupported => Avx2.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <summary>Whether the 512-bit code runs.</summary>
    private static bool Uses512 => Avx512Vbmi.IsSupported && Avx512Vbmi2.IsSupported && Avx512BW.IsSupported && Avx512F.IsSupported && Avx512BW.VL.IsSupported;

    /// <summary>
    /// Writes as much of a text as it can: it stops at a character escaped as <c>\uXXXX</c>, at a surrogate that is
    /// alone, near the end of <paramref name="destination"/> and, with AVX2, at a unit from U+0800 on.
    /// </summary>
    /// <param name="value">The text.</param>
    /// <param name="destination">Where to write it.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns>The units written.</returns>
    public static int Write<TEscapes>(ReadOnlySpan<char> value, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        ReadOnlySpan<ushort> source = CodeUnits.Of(value);
        return Uses512 ? Write512<TEscapes>(source, destination, out written)
            : AdvSimd.Arm64.IsSupported ? WriteNeon<TEscapes>(source, destination, out written)
            : Write256<TEscapes>(source, destination, out written);
    }

    // ------------------------------------------------------------------ 16 units at a time

    private static int Write512<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        int read = 0, position = 0;
        while (read <= source.Length - 16 && position <= destination.Length - Room)
        {
            Vector512<uint> units = Avx512F.ConvertToVector512UInt32(Vector256.Create(source.Slice(read)));
            Vector512<uint> made = Make(units);
            int done = 16;
            if (IsRare(units) || (typeof(TEscapes) == typeof(HtmlEscapes) && IsHtml(units) != Vector512<uint>.Zero))
            {
                made = MakeRare<TEscapes>(units, made, out int stop);
                done = stop;
            }
            Vector512<byte> kept = ~Vector512.Equals(made.AsByte(), Vector512<byte>.Zero);
            Avx512Vbmi2.Compress(Vector512<byte>.Zero, kept, made.AsByte()).CopyTo(destination.Slice(position));
            int count = BitOperations.PopCount(kept.ExtractMostSignificantBits());
            read += done;
            position += count;
            if (typeof(TEscapes) == typeof(HtmlEscapes) && done != 16)
            {
                int escape = Escaping.TryWriteLong(source[read], destination.Slice(position));
                if (escape != 0)
                {
                    read++;
                    position += escape;
                    continue;
                }
            }
            if (done == 0)
            {
                written = position;
                return read;
            }
            if (count == 16)
            {
                // Sixteen plain characters: the next ones may be too.
                while (read <= source.Length - 32 && position <= destination.Length - Room)
                {
                    Vector512<ushort> many = Vector512.Create(source.Slice(read));
                    if (Vector512.GreaterThanOrEqualAny(many - Vector512.Create((ushort)0x20), Vector512.Create((ushort)0x60))
                        || Vector512.EqualsAny(many, Vector512.Create((ushort)'"')) || Vector512.EqualsAny(many, Vector512.Create((ushort)'\\'))
                        || (typeof(TEscapes) == typeof(HtmlEscapes) && (Vector512.EqualsAny(many | Vector512.Create((ushort)2), Vector512.Create((ushort)'>')) || Vector512.EqualsAny(many | Vector512.Create((ushort)1), Vector512.Create((ushort)'\'')))))
                    {
                        break;
                    }
                    CodeUnits.ToBytes(many).CopyTo(destination.Slice(position));
                    read += 32;
                    position += 32;
                }
            }
        }
        while (read < source.Length && position <= destination.Length - Room && read > source.Length - 16)
        {
            read += WriteLast512<TEscapes>(source, read, destination.Slice(position), out int last);
            position += last;
            int escape = typeof(TEscapes) == typeof(HtmlEscapes) && read < source.Length ? Escaping.TryWriteLong(source[read], destination.Slice(position)) : 0;
            if (escape == 0)
            {
                break;
            }
            read++;
            position += escape;
        }
        written = position;
        return read;
    }

    /// <summary>Writes the units from <paramref name="read"/> on, fewer than 16.</summary>
    /// <remarks>Not in the loop of <see cref="Write512"/>, which keeps its registers without it.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WriteLast512<TEscapes>(ReadOnlySpan<ushort> source, int read, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        // They are the last lanes of the vector. A letter stands in for the others, and nothing is made of them.
        int absent = 16 - (source.Length - read);
        Vector512<uint> units = Avx512F.ConvertToVector512UInt32(source.Length >= 16 ? Vector256.Create(source.Slice(source.Length - 16)) : LoadShort(source));
        Vector512<uint> present = Vector512.GreaterThanOrEqual(Vector512<uint>.Indices, Vector512.Create((uint)absent));
        units = Vector512.ConditionalSelect(present, units, Vector512.Create((uint)'a'));
        Vector512<uint> made = Make(units);
        int done = 16;
        if (IsRare(units) || (typeof(TEscapes) == typeof(HtmlEscapes) && IsHtml(units) != Vector512<uint>.Zero))
        {
            made = MakeRare<TEscapes>(units, made, out int stop);
            done = stop;
        }
        made &= present;
        Vector512<byte> kept = ~Vector512.Equals(made.AsByte(), Vector512<byte>.Zero);
        Avx512Vbmi2.Compress(Vector512<byte>.Zero, kept, made.AsByte()).CopyTo(destination);
        written = BitOperations.PopCount(kept.ExtractMostSignificantBits());
        return done - absent;
    }

    /// <summary>The bytes of the units, for those that are neither to escape nor surrogates.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> Make(Vector512<uint> units)
    {
        // Eight bits of the unit from bit 12, from bit 6 and from bit 0, for the two lanes of 64 bits.
        Vector512<uint> parts = Avx512Vbmi.MultiShift(Vector512.Create(0x3820262C_1800060CUL).AsByte(), units.AsUInt64()).AsUInt32() & Vector512.Create(0x003F3F0Fu);
        Vector512<uint> made = parts | Vector512.ConditionalSelect(Vector512.LessThan(units, Vector512.Create(0x800u)), Vector512.Create(0x0080C000u), Vector512.Create(0x008080E0u));
        return Vector512.ConditionalSelect(Vector512.LessThan(units, Vector512.Create(0x80u)), units << 16, made);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsRare(Vector512<uint> units)
        => (IsEscaped(units) | Vector512.LessThan(units - Vector512.Create(0xD800u), Vector512.Create(0x800u))) != Vector512<uint>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> IsEscaped(Vector512<uint> units)
        => Vector512.LessThan(units, Vector512.Create(0x20u)) | Vector512.Equals(units, Vector512.Create((uint)'"')) | Vector512.Equals(units, Vector512.Create((uint)'\\'));

    /// <summary>The characters that only <see cref="HtmlEscapes"/> escape, all as <c>\uXXXX</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> IsHtml(Vector512<uint> units) => IsMarkup(units) | Vector512.Equals(units | Vector512.Create(1u), Vector512.Create(0x2029u));

    // Two comparisons for four characters: < and > differ in one bit, & and ' too.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> IsMarkup(Vector512<uint> units)
        => Vector512.Equals(units | Vector512.Create(2u), Vector512.Create((uint)'>')) | Vector512.Equals(units | Vector512.Create(1u), Vector512.Create((uint)'\''));

    /// <summary>Completes <see cref="Make"/> with the short escapes and the surrogate pairs.</summary>
    /// <param name="units">The units.</param>
    /// <param name="made">Their bytes, right for the other units.</param>
    /// <param name="stop">The units done: nothing is made of those from the first that is to be written another way.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> MakeRare<TEscapes>(Vector512<uint> units, Vector512<uint> made, out int stop)
        where TEscapes : struct
    {
        Vector512<uint> escaped = IsEscaped(units);
        Vector512<uint> letters = Vector512.ConditionalSelect(Vector512.LessThan(units, Vector512.Create(0x40u)), Avx512Vbmi.PermuteVar64x8(ShortForms512, units.AsByte()).AsUInt32(), units);
        made = Vector512.ConditionalSelect(escaped, (letters << 16) | Vector512.Create((uint)'\\' << 8), made);
        uint stops = (uint)(Vector512.Equals(letters, Vector512<uint>.Zero) & escaped).ExtractMostSignificantBits();
        if (typeof(TEscapes) == typeof(HtmlEscapes))
        {
            stops |= (uint)IsHtml(units).ExtractMostSignificantBits();
        }

        Vector512<uint> half = units & Vector512.Create(0xFC00u);
        Vector512<uint> isHigh = Vector512.Equals(half, Vector512.Create(0xD800u));
        Vector512<uint> isLow = Vector512.Equals(half, Vector512.Create(0xDC00u));
        ulong high = isHigh.ExtractMostSignificantBits(), low = isLow.ExtractMostSignificantBits();
        if ((high | low) != 0)
        {
            Vector512<uint> top = (units & Vector512.Create(0x3FFu)) + Vector512.Create(0x40u);   // the character, less its last 10 bits
            Vector512<uint> first = Vector512.Create(0x0080F000u) | (top & Vector512.Create(0x700u)) | ((top << 14) & Vector512.Create(0x3F0000u));
            Vector512<uint> before = Avx512F.AlignRight32(units, Vector512<uint>.Zero, 15);
            Vector512<uint> second = Vector512.Create(0x00808000u) | ((before & Vector512.Create(3u)) << 12) | ((units << 2) & Vector512.Create(0xF00u)) | ((units & Vector512.Create(0x3Fu)) << 16);
            made = Vector512.ConditionalSelect(isLow, second, Vector512.ConditionalSelect(isHigh, first, made));
        }
        stop = Stop(stops, (uint)high, (uint)low, 16);
        return stop == 16 ? made : made & Vector512.LessThan(Vector512<uint>.Indices, Vector512.Create((uint)stop));
    }

    /// <summary>The units before the first that is in <paramref name="stops"/>, or is a surrogate without the other.</summary>
    /// <remarks>A high surrogate in the last lane stops too: the next step starts with it, and has the low one.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Stop(uint stops, uint high, uint low, int lanes)
    {
        uint expected = high << 1;   // where the low surrogates must be
        uint wrong = stops | (low ^ expected);
        if (wrong == 0)
        {
            return lanes;
        }
        int at = BitOperations.TrailingZeroCount(wrong);
        return at - (int)((expected >> at) & 1);
    }

    /// <summary>The letters of the short escapes (<see cref="Escaping.ShortForm"/>) of the characters below U+0040.</summary>
    private static Vector512<byte> ShortForms512
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, (byte)'b', (byte)'t', (byte)'n', 0, (byte)'f', (byte)'r', 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, (byte)'"', 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    }

    /// <summary>A text of fewer than 16 units, in the last lanes. The others mean nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> LoadShort(ReadOnlySpan<ushort> source)
    {
        if (source.Length >= 8)
        {
            Vector256<ushort> both = Vector256.Create(Vector128.Create(source), Vector128.Create(source.Slice(source.Length - 8)));
            Vector256<ushort> lanes = Vector256<ushort>.Indices;
            return Avx512BW.VL.PermuteVar16x16(both, Vector256.ConditionalSelect(
                Vector256.LessThan(lanes, Vector256.Create((ushort)8)), lanes - Vector256.Create((ushort)(16 - source.Length)), lanes));
        }
        return Vector256.Create(Vector128<ushort>.Zero, LoadShort128(source));
    }

    /// <summary>A text of fewer than 8 units, in the last lanes. The others mean nothing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> LoadShort128(ReadOnlySpan<ushort> source)
    {
        if (source.Length >= 4)
        {
            // 8 - Length units are in both halves: the first half moves up by as many lanes.
            ulong first = Vector64.Create(source).AsUInt64().ToScalar(), last = Vector64.Create(source.Slice(source.Length - 4)).AsUInt64().ToScalar();
            return Vector128.Create(source.Length == 4 ? 0 : first << (16 * (8 - source.Length)), last).AsUInt16();
        }
        ulong units = 0;
        foreach (ushort unit in source)
        {
            units = (units >> 16) | ((ulong)unit << 48);
        }
        return Vector128.Create(0UL, units).AsUInt16();
    }

    // ------------------------------------------------------------------ 16 units below U+0800 at a time

    // Lanes of 16 bits: such a unit makes two bytes at most, and so does its escape. With lanes of 32 bits for the others,
    // 256-bit vectors were no faster than .NET.

    /// <summary><see cref="Write512"/> with vectors of 256 bits.</summary>
    private static int Write256<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        int read = 0, position = 0;
        if (source.IsEmpty || source[0] >= 0x800)
        {
            written = 0;
            return 0;
        }
        if (source.Length < 16)
        {
            return WriteShort256<TEscapes>(source, destination, out written);
        }
        while (read < source.Length && position <= destination.Length - Room)
        {
            // The last units come with some that are written already, which are written again: the same bytes, at the same
            // place.
            int from = Math.Min(read, source.Length - 16);
            Vector256<ushort> units = Vector256.Create(source.Slice(from));
            Vector256<ushort> made = MakePairs<TEscapes>(units, out uint two, out uint stops);
            position -= Length(two, read - from);
            int half = Length(two, 8);
            Squeeze(made.GetLower(), two & 0xFF).CopyTo(destination.Slice(position));
            Squeeze(made.GetUpper(), two >> 8).CopyTo(destination.Slice(position + half));
            if (stops != 0)
            {
                int stop = BitOperations.TrailingZeroCount(stops) / 2;
                read = from + stop;
                position += Length(two, stop);
                break;
            }
            read = from + 16;
            position += 16 + BitOperations.PopCount(two);
            if (two == 0)
            {
                // Sixteen plain characters: the next ones may be too.
                while (read <= source.Length - 16 && position <= destination.Length - Room)
                {
                    units = Vector256.Create(source.Slice(read));
                    if ((Vector256.GreaterThanOrEqual(units - Vector256.Create((ushort)0x20), Vector256.Create((ushort)0x60)) | IsQuoteOrBackslash(units)) != Vector256<ushort>.Zero
                        || (typeof(TEscapes) == typeof(HtmlEscapes) && IsMarkup(units) != Vector256<ushort>.Zero))
                    {
                        break;
                    }
                    CodeUnits.ToBytes(units).CopyTo(destination.Slice(position));
                    read += 16;
                    position += 16;
                }
            }
        }
        written = position;
        return read;
    }

    /// <summary><see cref="Write256"/> for fewer than 16 units.</summary>
    private static int WriteShort256<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        written = 0;
        if (destination.Length < Room)
        {
            return 0;
        }
        // The first 8 and the last 8, some of which are in both; or, of fewer than 8, all in the first half, completed with
        // letters that do not count.
        int again = Math.Max(16 - source.Length, 0);
        Vector256<ushort> units;
        if (source.Length >= 8)
        {
            units = Vector256.Create(Vector128.Create(source), Vector128.Create(source.Slice(source.Length - 8)));
        }
        else
        {
            again = 8;
            ulong first = 0, last = 0;
            for (int i = source.Length - 1; i >= 4; i--)
            {
                last = (last << 16) | source[i];
            }
            for (int i = Math.Min(source.Length, 4) - 1; i >= 0; i--)
            {
                first = (first << 16) | source[i];
            }
            units = Vector256.Create(first, last, 0, 0).AsUInt16();
            Vector256<ushort> present = Vector256.LessThan(Vector256<ushort>.Indices, Vector256.Create((ushort)source.Length));
            units = Vector256.ConditionalSelect(present, units, Vector256.Create((ushort)'a'));
        }
        Vector256<ushort> made = MakePairs<TEscapes>(units, out uint two, out uint stops);
        Squeeze(made.GetLower(), two & 0xFF).CopyTo(destination);
        int stop = stops == 0 ? 16 : BitOperations.TrailingZeroCount(stops) / 2;
        if (source.Length >= 8)
        {
            int second = Length(two, 8) - Length(two >> 8, again);
            Squeeze(made.GetUpper(), two >> 8).CopyTo(destination.Slice(second));
            written = stop <= 8 ? Length(two, stop) : second + Length(two >> 8, stop - 8);
            return stop <= 8 ? stop : stop - again;
        }
        stop = Math.Min(stop, source.Length);
        written = Length(two, stop);
        return stop;
    }

    /// <summary>The bytes of 16 units, two in each lane, of which the first is not always to be kept.</summary>
    /// <param name="units">The units.</param>
    /// <param name="two">The lanes whose two bytes are to be kept, one bit each.</param>
    /// <param name="stops">The units to be written another way, those from U+0800 on too, two bits each.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> MakePairs<TEscapes>(Vector256<ushort> units, out uint two, out uint stops)
        where TEscapes : struct
    {
        Vector256<ushort> one = LessThan(units, 0x80);
        Vector256<ushort> made = (units >> 6) | ((units << 8) & Vector256.Create((ushort)0x3F00)) | Vector256.Create((ushort)0x80C0);
        made = Vector256.ConditionalSelect(one, units << 8, made);
        Vector256<ushort> controls = LessThan(units, 0x20);
        Vector256<ushort> escaped = controls | IsQuoteOrBackslash(units);
        Vector256<ushort> beyond = Vector256.GreaterThan((units >> 11).AsInt16(), Vector256<short>.Zero).AsUInt16();
        if (typeof(TEscapes) == typeof(HtmlEscapes))
        {
            beyond |= IsMarkup(units); // escaped in six bytes, which this does not write
        }
        stops = 0;
        if ((escaped | beyond) != Vector256<ushort>.Zero)
        {
            Vector256<byte> shortForms = Vector256.Create(Vector128.Create((byte)0, 0, 0, 0, 0, 0, 0, 0, (byte)'b', (byte)'t', (byte)'n', 0, (byte)'f', (byte)'r', 0, 0));
            // From U+0010 to U+001F, no control has one: their last four bits would give that of another.
            Vector256<ushort> letters = Vector256.ConditionalSelect(controls, Avx2.Shuffle(shortForms, units.AsByte()).AsUInt16() & LessThan(units, 0x10), units);
            made = Vector256.ConditionalSelect(escaped, (letters << 8) | Vector256.Create((ushort)'\\'), made);
            one = Vector256.AndNot(one, escaped);
            stops = (Vector256.Equals(letters, Vector256<ushort>.Zero) | beyond).AsByte().ExtractMostSignificantBits();
        }
        // Each half packs its own lanes, twice: 8 bits, the same 8, then those of the other half.
        uint ones = Avx2.PackSignedSaturate(one.AsInt16(), one.AsInt16()).ExtractMostSignificantBits();
        two = ~((ones & 0xFF) | (ones >> 16 << 8)) & 0xFFFF;
        return made;
    }

    /// <summary>The bytes that the first <paramref name="units"/> make.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Length(uint two, int units) => units + BitOperations.PopCount(two & ((1u << units) - 1));

    /// <summary>The second byte of each lane of <paramref name="made"/>, and the first one of those whose bit is set in <paramref name="two"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Squeeze(Vector128<ushort> made, uint two)
        => Vector128.ShuffleNative(made.AsByte(), Vector128.Create(Pairs.Slice((int)(2 * (two & 0xFF)), 2)).AsByte());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> LessThan(Vector256<ushort> units, short limit) => Vector256.LessThan(units.AsInt16(), Vector256.Create(limit)).AsUInt16();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> IsQuoteOrBackslash(Vector256<ushort> units)
        => Vector256.Equals(units, Vector256.Create((ushort)'"')) | Vector256.Equals(units, Vector256.Create((ushort)'\\'));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ushort> IsMarkup(Vector256<ushort> units)
        => Vector256.Equals(units | Vector256.Create((ushort)2), Vector256.Create((ushort)'>')) | Vector256.Equals(units | Vector256.Create((ushort)1), Vector256.Create((ushort)'\''));
}
