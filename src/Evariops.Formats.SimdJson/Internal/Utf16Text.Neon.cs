using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

// NEON: 8 units at a time, in one of two ways. Units below U+0800 with nothing to escape make two bytes at most, in lanes of
// 16 bits. All the others go through lanes of 32 bits, as with AVX-512: three bytes at most, the last one always third.
internal static partial class Utf16Text
{
    /// <summary><see cref="Write512"/> with NEON.</summary>
    private static int WriteNeon<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        int read = 0, position = 0;
        bool wide = false;
        while (read < source.Length && position <= destination.Length - Room)
        {
            int left = source.Length - read;
            if (left >= 16 && !wide && TryWritePairs<TEscapes>(source, ref read, destination, ref position))
            {
                continue;
            }
            // The last units, when they are fewer than 8, are followed by letters that do not count.
            left = source.Length - read;
            uint two;
            Vector128<ushort> units = left >= 8 ? Vector128.Create(source.Slice(read)) : LoadLast(source, left);
            Vector128<ushort> one = Vector128.LessThan(units, Vector128.Create((ushort)0x80));
            Vector128<ushort> beyond = Vector128.GreaterThanOrEqual(units, Vector128.Create((ushort)0x800));
            Vector128<ushort> special = Vector128.LessThan(units, Vector128.Create((ushort)0x20))
                | Vector128.Equals(units, Vector128.Create((ushort)'"')) | Vector128.Equals(units, Vector128.Create((ushort)'\\'));
            if (typeof(TEscapes) == typeof(HtmlEscapes))
            {
                special |= Vector128.Equals(units | Vector128.Create((ushort)2), Vector128.Create((ushort)'>')) | Vector128.Equals(units | Vector128.Create((ushort)1), Vector128.Create((ushort)'\''));
            }
            int some = Math.Min(left, 8);
            // Text with characters beyond U+0800 goes on in the wider lanes: no branch tells which blocks have some.
            if (wide || (beyond | special) != Vector128<ushort>.Zero)
            {
                wide |= beyond != Vector128<ushort>.Zero;
                int done = WriteAnyNeon<TEscapes>(source, read, units, one, beyond, special, some, destination.Slice(position, Room), out int count);
                read += done;
                position += count;
                if (done < some)
                {
                    int escape = Escaping.TryWriteLong(source[read], destination.Slice(position));
                    if (escape == 0)
                    {
                        break; // a surrogate that is alone
                    }
                    read++;
                    position += escape;
                    continue;
                }
                if (count != 8)
                {
                    continue;
                }
                two = 0;
            }
            else
            {
                Vector128<ushort> pairs = (units >>> 6) | ((units << 8) & Vector128.Create((ushort)0x3F00)) | Vector128.Create((ushort)0x80C0);
                pairs = Vector128.ConditionalSelect(one, units << 8, pairs);
                two = AdvSimd.Arm64.AddAcross(Vector128.AndNot(Vector128.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128), one)).ToScalar();
                Squeeze(pairs, two).CopyTo(destination.Slice(position));
                position += 16 + AdvSimd.Arm64.AddAcross(one.AsInt16()).ToScalar(); // -1 for each unit of one byte
                if (left < 8)
                {
                    position -= 8 - left;
                    read = source.Length;
                    break;
                }
                read += 8;
            }
            if (two == 0)
            {
                // Eight plain characters: the next ones may be too.
                while (read <= source.Length - 16 && position <= destination.Length - Room)
                {
                    Vector128<byte> bytes = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(Vector128.Create(source.Slice(read))), Vector128.Create(source.Slice(read + 8)));
                    if (Vector128.GreaterThanOrEqual(bytes, Vector128.Create((byte)0x80)) != Vector128<byte>.Zero
                        || (typeof(TEscapes) == typeof(HtmlEscapes) && (Utf8StringWriter.Escaped(bytes) | Utf8StringWriter.Html(bytes)) != Vector128<byte>.Zero))
                    {
                        break;
                    }
                    if (typeof(TEscapes) != typeof(HtmlEscapes) && Utf8StringWriter.Escaped(bytes) != Vector128<byte>.Zero)
                    {
                        int done = Utf8StringWriter.WriteEscaped(bytes, destination.Slice(position, Room), out int count);
                        read += done;
                        position += count;
                        if (done != 16)
                        {
                            break;
                        }
                        continue;
                    }
                    bytes.CopyTo(destination.Slice(position));
                    read += 16;
                    position += 16;
                }
            }
        }
        if (read != 0 && read < source.Length && source[read - 1] >> 10 == 0xD800 >> 10)
        {
            // No room left, between the two halves of a pair: the next call would take the second one for a lone surrogate.
            read--;
            position -= 2;
        }
        written = position;
        return read;
    }

    /// <summary>Writes units below U+0800, with nothing to escape, 16 at a time: all those that come before another one.</summary>
    /// <returns>Whether it wrote some.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryWritePairs<TEscapes>(ReadOnlySpan<ushort> source, ref int read, Span<byte> destination, ref int position)
        where TEscapes : struct
    {
        int from = read, to = position;
        int plain = from;   // where to look for plain characters: one branch for 32 units, whatever the text
        while (from <= source.Length - 16 && to <= destination.Length - Room)
        {
            if (from >= plain && from <= source.Length - 32)
            {
                if (TryCopyPlain<TEscapes>(source.Slice(from, 32), destination.Slice(to, 32)))
                {
                    from += 32;
                    to += 32;
                    continue;
                }
                plain = from + 32;
            }
            ReadOnlySpan<ushort> some = source.Slice(from, 16);
            Vector128<ushort> first = Vector128.Create(some), second = Vector128.Create(some.Slice(8));
            // As bytes, those beyond U+00FF as 0xFF.
            Vector128<byte> bytes = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(first), second);
            Vector128<byte> stops = Utf8StringWriter.Escaped(bytes) | Vector128.GreaterThanOrEqual(Vector128.Max(first, second), Vector128.Create((ushort)0x800)).AsByte();
            if (stops != Vector128<byte>.Zero || (typeof(TEscapes) == typeof(HtmlEscapes) && (Utf8StringWriter.Html(bytes) & Vector128.LessThan(bytes, Vector128.Create((byte)0x80))) != Vector128<byte>.Zero))
            {
                break;
            }
            // Both bytes of each unit, the first one to be dropped when the unit is ASCII.
            Vector128<byte> ascii = Vector128.LessThan(bytes, Vector128.Create((byte)0x80));
            Vector128<byte> last = Vector128.ConditionalSelect(ascii, bytes, (AdvSimd.Arm64.UnzipEven(first.AsByte(), second.AsByte()) & Vector128.Create((byte)0x3F)) | Vector128.Create((byte)0x80));
            Vector128<byte> lead = AdvSimd.ShiftRightLogicalNarrowingUpper(AdvSimd.ShiftRightLogicalNarrowingLower(first, 6), second, 6) | Vector128.Create((byte)0xC0);
            Vector128<byte> bits = Vector128.AndNot(Vector128.Create(0x8040201008040201UL).AsByte(), ascii);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            uint masks = bits.AsUInt16().ToScalar(), counts = AdvSimd.PopCount(bits.GetLower()).AsUInt16().ToScalar();
            Span<byte> room = destination.Slice(to, Room);
            int half = 8 + (int)(counts & 0xF);
            Squeeze(AdvSimd.Arm64.ZipLow(lead, last).AsUInt16(), masks & 0xFF).CopyTo(room);
            Squeeze(AdvSimd.Arm64.ZipHigh(lead, last).AsUInt16(), masks >> 8).CopyTo(room.Slice(half));
            from += 16;
            to += half + 8 + (int)(counts >> 8);
        }
        bool any = from != read;
        read = from;
        position = to;
        return any;
    }

    /// <summary>Writes 32 units if they are ASCII, with nothing to escape.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCopyPlain<TEscapes>(ReadOnlySpan<ushort> source, Span<byte> destination)
        where TEscapes : struct
    {
        Vector128<byte> first = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(Vector128.Create(source)), Vector128.Create(source.Slice(8)));
        Vector128<byte> second = AdvSimd.ExtractNarrowingSaturateUpper(AdvSimd.ExtractNarrowingSaturateLower(Vector128.Create(source.Slice(16))), Vector128.Create(source.Slice(24)));
        first.CopyTo(destination);
        second.CopyTo(destination.Slice(16));
        return (Utf8StringWriter.Escaped(first) | Utf8StringWriter.Escaped(second) | Vector128.GreaterThanOrEqual(first | second, Vector128.Create((byte)0x80))) == Vector128<byte>.Zero
            && (typeof(TEscapes) != typeof(HtmlEscapes) || (Utf8StringWriter.Html(first) | Utf8StringWriter.Html(second)) == Vector128<byte>.Zero);
    }

    /// <summary>Writes 8 units, whatever they are.</summary>
    /// <param name="source">The text.</param>
    /// <param name="read">Where the units are in the text.</param>
    /// <param name="units">The units.</param>
    /// <param name="one">Those below U+0080.</param>
    /// <param name="beyond">Those from U+0800 on.</param>
    /// <param name="special">Those to escape, but for U+2028 and U+2029.</param>
    /// <param name="count">How many units count.</param>
    /// <param name="destination">Where to write.</param>
    /// <param name="written">The bytes written.</param>
    /// <returns>The units written: less than <paramref name="count"/> when one is to be written another way.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteAnyNeon<TEscapes>(ReadOnlySpan<ushort> source, int read, Vector128<ushort> units, Vector128<ushort> one, Vector128<ushort> beyond, Vector128<ushort> special, int count, Span<byte> destination, out int written)
        where TEscapes : struct
    {
        // The first two bytes of three, or the first of two in the second place; then the last one.
        Vector128<ushort> first = (units >>> 12) | ((units << 2) & Vector128.Create((ushort)0x3F00)) | Vector128.Create((ushort)0x80E0) | Vector128.AndNot(Vector128.Create((ushort)0x4000), beyond);
        Vector128<ushort> last = Vector128.ConditionalSelect(one, units, (units & Vector128.Create((ushort)0x3F)) | Vector128.Create((ushort)0x80));
        Vector128<ushort> second = ~one, third = beyond;
        Vector128<ushort> bits = Vector128.Create((ushort)1, 2, 4, 8, 16, 32, 64, 128);
        int stop = count;
        if (special != Vector128<ushort>.Zero || typeof(TEscapes) == typeof(HtmlEscapes))
        {
            // The lookup gives zero beyond U+000F, as for a control that has no short form.
            Vector128<byte> shortForms = Vector128.Create((byte)0, 0, 0, 0, 0, 0, 0, 0, (byte)'b', (byte)'t', (byte)'n', 0, (byte)'f', (byte)'r', 0, 0);
            Vector128<ushort> letters = Vector128.ConditionalSelect(
                Vector128.LessThan(units, Vector128.Create((ushort)0x20)), AdvSimd.Arm64.VectorTableLookup(shortForms, units.AsByte()).AsUInt16(), units);
            Vector128<ushort> stops = Vector128.Equals(letters, Vector128<ushort>.Zero);
            if (typeof(TEscapes) == typeof(HtmlEscapes))
            {
                stops |= Vector128.AndNot(special, Vector128.LessThan(units, Vector128.Create((ushort)0x20)) | Vector128.Equals(units, Vector128.Create((ushort)'"')) | Vector128.Equals(units, Vector128.Create((ushort)'\\')))
                    | Vector128.Equals(units | Vector128.Create((ushort)1), Vector128.Create((ushort)0x2029));
            }
            first = Vector128.ConditionalSelect(special, Vector128.Create((ushort)('\\' << 8)), first);
            last = Vector128.ConditionalSelect(special, letters, last);
            second |= special;
            // A branch, here and below: the next units are read without waiting for these.
            if (stops != Vector128<ushort>.Zero)
            {
                stop = Math.Min(stop, BitOperations.TrailingZeroCount((uint)AdvSimd.Arm64.AddAcross(stops & bits).ToScalar()));
            }
        }
        Vector128<ushort> half = units & Vector128.Create((ushort)0xFC00);
        Vector128<ushort> isHigh = Vector128.Equals(half, Vector128.Create((ushort)0xD800)), isLow = Vector128.Equals(half, Vector128.Create((ushort)0xDC00));
        if ((isHigh | isLow) != Vector128<ushort>.Zero)
        {
            // Two bytes of the four for each half, which may be in two blocks: the first one was checked with the unit after it.
            Vector128<ushort> top = (units & Vector128.Create((ushort)0x3FF)) + Vector128.Create((ushort)0x40);   // the character, less its last 10 bits
            uint earlier = read == 0 ? 0u : source[read - 1];
            Vector128<ushort> before = AdvSimd.ExtractVector128(Vector128.Create((ushort)earlier), units, 7);
            first = Vector128.ConditionalSelect(isHigh, Vector128.Create((ushort)0xF000) | (top & Vector128.Create((ushort)0x700)), first);
            first = Vector128.ConditionalSelect(isLow, Vector128.Create((ushort)0x8000) | ((before & Vector128.Create((ushort)3)) << 12) | ((units << 2) & Vector128.Create((ushort)0xF00)), first);
            last = Vector128.ConditionalSelect(isHigh, Vector128.Create((ushort)0x80) | ((top >>> 2) & Vector128.Create((ushort)0x3F)), last);
            third = Vector128.AndNot(third, isHigh | isLow);
            uint high = AdvSimd.Arm64.AddAcross(isHigh & bits).ToScalar(), low = AdvSimd.Arm64.AddAcross(isLow & bits).ToScalar();
            uint later = read + 8 < source.Length ? source[read + 8] : 0u;
            uint expected = (high << 1) | (earlier >> 10 == 0xD800 >> 10 ? 1u : 0);   // where the low surrogates must be
            low |= later >> 10 == 0xDC00 >> 10 ? 0x100u & expected : 0;
            if (low != expected)
            {
                int at = BitOperations.TrailingZeroCount(low ^ expected);
                stop = Math.Min(stop, at - (int)((expected >> at) & 1));
            }
        }

        // Two bits for each unit, one for each byte before its last: they choose the shuffle, and count the bytes.
        Vector128<ushort> more = (second & Vector128.Create((ushort)1, 4, 16, 64, 1, 4, 16, 64)) | (third & Vector128.Create((ushort)2, 8, 32, 128, 2, 8, 32, 128));
        more = AdvSimd.Arm64.AddPairwise(more, more);
        more = AdvSimd.Arm64.AddPairwise(more, more);
        uint masks = more.AsUInt32().ToScalar(), counts = AdvSimd.PopCount(more.AsByte()).AsUInt32().ToScalar();
        int middle = 4 + (int)(counts & 0xFF);
        SqueezeTriples(AdvSimd.Arm64.ZipLow(first, last), masks & 0xFF).CopyTo(destination);
        SqueezeTriples(AdvSimd.Arm64.ZipHigh(first, last), masks >> 16).CopyTo(destination.Slice(middle));
        written = stop == 8 ? middle + 4 + (int)(counts >> 16) : stop + BitOperations.PopCount((masks | (masks >> 8)) & ((1u << (2 * stop)) - 1));
        return stop;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> SqueezeTriples(Vector128<ushort> made, uint more)
        => AdvSimd.Arm64.VectorTableLookup(made.AsByte(), Vector128.Create(Triples.Slice((int)(2 * (more & 0xFF)), 2)).AsByte());

    /// <summary>The last <paramref name="left"/> units of a text, fewer than 8, in the first lanes, then letters.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> LoadLast(ReadOnlySpan<ushort> source, int left)
    {
        Vector128<ushort> units;
        if (source.Length >= 8)
        {
            Vector128<byte> index = Vector128<byte>.Indices + Vector128.Create((byte)(2 * (8 - left)));
            units = AdvSimd.Arm64.VectorTableLookup(Vector128.Create(source.Slice(source.Length - 8)).AsByte(), index).AsUInt16();
        }
        else
        {
            units = LoadFewer(source.Slice(source.Length - left));
        }
        return Vector128.ConditionalSelect(Vector128.LessThan(Vector128<ushort>.Indices, Vector128.Create((ushort)left)), units, Vector128.Create((ushort)'a'));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> LoadFewer(ReadOnlySpan<ushort> source)
    {
        if (source.Length >= 4)
        {
            // 8 - Length units are in both halves: the last half moves down by as many lanes.
            ulong first = Vector64.Create(source).AsUInt64().ToScalar(), last = Vector64.Create(source.Slice(source.Length - 4)).AsUInt64().ToScalar();
            return FreshVector.Create(first, source.Length == 4 ? 0 : last >> (16 * (8 - source.Length))).AsUInt16();
        }
        ulong units = 0;
        for (int i = source.Length - 1; i >= 0; i--)
        {
            units = (units << 16) | source[i];
        }
        return Vector128.CreateScalar(units).AsUInt16();
    }
}
