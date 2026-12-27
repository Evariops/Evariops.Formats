using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Makes strings of UTF-8 text that stage 1 has already validated, where .NET's decoder validates it again, then goes
/// character by character through what is not ASCII.
/// </summary>
/// <remarks>
/// <para>
/// A character is made where its last byte is, from that byte and the two before it, whatever its length: the block of
/// bytes is loaded four times, one byte apart, and each lane has all it needs. A character can then lie across two blocks.
/// The lanes of the other bytes are squeezed out, with <c>vpcompressw</c> or with a shuffle from a table. A character
/// beyond U+FFFF, of four bytes and two UTF-16 units, has the first one made at its third byte.
/// </para>
/// <para>
/// The units go to a buffer, and from there to a string of their number: counting them first to write into the string took
/// longer, and so did an end of the string that no whole vector fits.
/// </para>
/// </remarks>
internal sealed partial class Utf8Text
{
    /// <summary>What a vector store may write past the last unit.</summary>
    private const int Slack = 32;

    /// <summary>The longest text, in bytes, whose units go to the buffer that is kept.</summary>
    private const int KeptText = 1024;

    private char[]? _units;

    /// <summary>Whether this class has code of its own for this CPU.</summary>
    public static bool IsSupported => ByteMask.HasShuffle;

    /// <summary>Whether the 512-bit code runs.</summary>
    private static bool Uses512 => Avx512Vbmi2.IsSupported && Avx512BW.IsSupported;

    /// <summary>The bytes that the buffer holds.</summary>
    public int Bytes => (_units?.Length ?? 0) * sizeof(char);

    /// <summary>A new string of a text, for a caller that alone uses the parser.</summary>
    /// <param name="input">Bytes that have the text, valid UTF-8, with whatever is around it.</param>
    /// <param name="start">The offset of the text.</param>
    /// <param name="length">The length of the text, which holds whole characters.</param>
    public string NewString(ReadOnlySpan<byte> input, int start, int length)
    {
        if (!Fits(input, start, length))
        {
            return Encoding.UTF8.GetString(input.Slice(start, length));
        }
        return length <= KeptText ? NewString(input, start, length, _units ??= new char[KeptText + Slack]) : NewLongString(input, start, length);
    }

    /// <summary>
    /// <see cref="NewString(ReadOnlySpan{byte}, int, int)"/> for the readers of a parsed document, which several threads may
    /// read at once.
    /// </summary>
    /// <param name="strings">The strings of the document.</param>
    /// <param name="text">One of them, or a part of one that holds whole characters.</param>
    public string NewStringShared(ReadOnlySpan<byte> strings, ReadOnlySpan<byte> text)
    {
        int length = text.Length;
        if (!strings.Overlaps(text, out int start) || !Fits(strings, start, length))
        {
            return Encoding.UTF8.GetString(text);
        }
        if (length > KeptText)
        {
            return NewLongString(strings, start, length);
        }
        char[] units = Interlocked.Exchange(ref _units, null) ?? new char[KeptText + Slack];
        string value = NewString(strings, start, length, units);
        Volatile.Write(ref _units, units);
        return value;
    }

    /// <summary>
    /// Whether the blocks stay within the input: they start 3 bytes before the text, and end 32 after it at most. None of
    /// these 3 bytes may be the first one of a character of four: it would claim the start of the text. In JSON a quote comes
    /// before, but in the strings of a document it may be the length of a long string, or what another document has left.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Fits(ReadOnlySpan<byte> input, int start, int length)
    {
        if (!IsSupported || start < 3 || length > input.Length - start - 32)
        {
            return false;
        }
        uint before = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(start - 3));
        return (before & (before << 1) & (before << 2) & (before << 3) & 0x808080) == 0;   // four bits set at the top of a byte
    }

    private static string NewLongString(ReadOnlySpan<byte> input, int start, int length)
    {
        char[] units = ArrayPool<char>.Shared.Rent(length + Slack);
        string text = NewString(input, start, length, units);
        ArrayPool<char>.Shared.Return(units);
        return text;
    }

    private static string NewString(ReadOnlySpan<byte> input, int start, int length, char[] units)
        => new(units, 0, Uses512 ? Transcode512(input, start, length, CodeUnits.Of(units.AsSpan()))
            : AdvSimd.Arm64.IsSupported ? TranscodeNeon(input, start, length, CodeUnits.Of(units.AsSpan()))
            : Transcode128(input, start, length, CodeUnits.Of(units.AsSpan())));

    // ------------------------------------------------------------------ 32 bytes at a time

    /// <summary>Writes the UTF-16 units of a text, and up to <see cref="Slack"/> more. Returns their number.</summary>
    private static int Transcode512(ReadOnlySpan<byte> input, int start, int length, Span<ushort> units)
    {
        int written = 0;
        for (int i = 0; i < length; i += 32)
        {
            ReadOnlySpan<byte> window = input.Slice(start + i - 3, 3 + 32 + 1);
            Vector256<byte> before2 = Vector256.Create(window.Slice(1));
            Vector256<byte> before3 = Vector256.Create(window);
            Vector256<byte> ends = IsNotContinuation(Vector256.Create(window.Slice(4)));
            Vector512<ushort> b0 = Avx512BW.ConvertToVector512UInt16(Vector256.Create(window.Slice(3)));
            Vector512<ushort> b1 = Avx512BW.ConvertToVector512UInt16(Vector256.Create(window.Slice(2)));
            Vector512<ushort> b2 = Avx512BW.ConvertToVector512UInt16(before2);

            // Six bits of each of the last two bytes: a lead of two bytes, 110xxxxx, has a 0 above its five.
            Vector512<ushort> six = Vector512.Create((ushort)0x3F);
            Vector512<ushort> made = (b0 & six) | ((b1 & six) << 6);
            // Three bytes when the second to last is no lead: the shift drops the 1110 of the first one.
            made |= Vector512.LessThan(b1, Vector512.Create((ushort)0xC0)) & (b2 << 12);
            made = Vector512.ConditionalSelect(Vector512.LessThan(b0, Vector512.Create((ushort)0x80)), b0, made);

            Vector256<byte> lead4 = Vector256.Create((byte)0xF0);
            if (Vector256.GreaterThanOrEqualAny(Vector256.Max(before2, before3), lead4))
            {
                Vector256<byte> third = Vector256.GreaterThanOrEqual(before2, lead4);
                Vector256<byte> fourth = Vector256.GreaterThanOrEqual(before3, lead4);
                // 0xD800 + ((c - 0x10000) >> 10), then 0xDC00 + (c & 0x3FF).
                Vector512<ushort> high = Vector512.Create((ushort)(0xD800 - 0x40)) + (((b2 & Vector512.Create((ushort)7)) << 8) | ((b1 & six) << 2) | ((b0 & six) >> 4));
                Vector512<ushort> low = Vector512.Create((ushort)0xDC00) | ((b1 & Vector512.Create((ushort)0xF)) << 6) | (b0 & six);
                made = Vector512.ConditionalSelect(Widen(third), high, made);
                made = Vector512.ConditionalSelect(Widen(fourth), low, made);
                ends |= third;
            }
            if (length - i <= 32)
            {
                // The last character ends whatever follows it, which may be left over from another text.
                Vector256<byte> left = Vector256.Create((byte)(length - i));
                ends = (ends | Vector256.Equals(Vector256<byte>.Indices, left - Vector256<byte>.One)) & Vector256.LessThan(Vector256<byte>.Indices, left);
            }
            Avx512Vbmi2.Compress(Vector512<ushort>.Zero, Widen(ends), made).CopyTo(units.Slice(written));
            written += BitOperations.PopCount(ends.ExtractMostSignificantBits());
        }
        return written;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> IsNotContinuation(Vector256<byte> bytes)
        => Vector256.GreaterThan(bytes.AsSByte(), Vector256.Create(unchecked((sbyte)0xBF))).AsByte();

    /// <summary>A mask of bytes as one of 16-bit lanes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ushort> Widen(Vector256<byte> mask) => Avx512BW.ConvertToVector512Int16(mask.AsSByte()).AsUInt16();

    // ------------------------------------------------------------------ 16 bytes at a time

    /// <summary><see cref="Transcode512"/> with vectors of 128 bits, eight characters in each.</summary>
    private static int Transcode128(ReadOnlySpan<byte> input, int start, int length, Span<ushort> units)
    {
        int written = 0;
        for (int i = 0; i < length; i += 16)
        {
            ReadOnlySpan<byte> window = input.Slice(start + i - 3, 3 + 16 + 1);
            Vector128<byte> b0 = Vector128.Create(window.Slice(3));
            Vector128<byte> b1 = Vector128.Create(window.Slice(2));
            Vector128<byte> b2 = Vector128.Create(window.Slice(1));
            Vector128<byte> b3 = Vector128.Create(window);
            uint ends = Vector128.GreaterThan(Vector128.Create(window.Slice(4)).AsSByte(), Vector128.Create(unchecked((sbyte)0xBF))).ExtractMostSignificantBits();

            Vector128<ushort> first = Make(Vector128.WidenLower(b0), Vector128.WidenLower(b1), Vector128.WidenLower(b2));
            Vector128<ushort> second = Make(Vector128.WidenUpper(b0), Vector128.WidenUpper(b1), Vector128.WidenUpper(b2));

            Vector128<byte> lead4 = Vector128.Create((byte)0xF0);
            Vector128<byte> third = Vector128.Equals(Vector128.Max(b2, lead4), b2);
            Vector128<byte> fourth = Vector128.Equals(Vector128.Max(b3, lead4), b3);
            if ((third | fourth) != Vector128<byte>.Zero)
            {
                first = MakePair(first, Vector128.WidenLower(b0), Vector128.WidenLower(b1), Vector128.WidenLower(b2), Vector128.WidenLower(third.AsSByte()), Vector128.WidenLower(fourth.AsSByte()));
                second = MakePair(second, Vector128.WidenUpper(b0), Vector128.WidenUpper(b1), Vector128.WidenUpper(b2), Vector128.WidenUpper(third.AsSByte()), Vector128.WidenUpper(fourth.AsSByte()));
                ends |= third.ExtractMostSignificantBits();
            }
            if (length - i <= 16)
            {
                // The last character ends whatever follows it, which may be left over from another text.
                uint last = 1u << (length - i - 1);
                ends = (ends | last) & (last | (last - 1));
            }
            Squeeze(first, ends & 0xFF).CopyTo(units.Slice(written));
            written += BitOperations.PopCount(ends & 0xFF);
            Squeeze(second, ends >> 8).CopyTo(units.Slice(written));
            written += BitOperations.PopCount(ends >> 8);
        }
        return written;
    }

    /// <summary>
    /// <see cref="Transcode128"/> with NEON: the two bytes of each unit are made apart, sixteen units at a time, then zipped.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int TranscodeNeon(ReadOnlySpan<byte> input, int start, int length, Span<ushort> units)
    {
        int written = 0;
        for (int i = 0; i < length; i += 16)
        {
            ReadOnlySpan<byte> window = input.Slice(start + i - 3, 3 + 16 + 1);
            Vector128<byte> b0 = Vector128.Create(window.Slice(3));
            Vector128<byte> b1 = Vector128.Create(window.Slice(2));
            Vector128<byte> b2 = Vector128.Create(window.Slice(1));
            Vector128<byte> b3 = Vector128.Create(window);
            Vector128<byte> ends = Vector128.GreaterThan(Vector128.Create(window.Slice(4)).AsSByte(), Vector128.Create(unchecked((sbyte)0xBF))).AsByte();

            // yyxxxxxx, then zzzzyyyy, whose zzzz are not there when the byte before is the first of two. ASCII as it is.
            Vector128<byte> beyond = Vector128.LessThan(b0.AsSByte(), Vector128<sbyte>.Zero).AsByte();
            Vector128<byte> low = Vector128.ConditionalSelect(beyond, AdvSimd.ShiftLeftAndInsert(b0, b1, 6), b0);
            Vector128<byte> high = Vector128.AndNot(AdvSimd.ShiftLeftAndInsert(b1 >>> 2, b2, 4), Vector128.GreaterThanOrEqual(b1, Vector128.Create((byte)0xC0)) & Vector128.Create((byte)0xF0)) & beyond;
            Vector128<ushort> first = AdvSimd.Arm64.ZipLow(low, high).AsUInt16();
            Vector128<ushort> second = AdvSimd.Arm64.ZipHigh(low, high).AsUInt16();

            Vector128<byte> lead4 = Vector128.Create((byte)0xF0);
            if (AdvSimd.Arm64.MaxAcross(Vector128.Max(b2, b3)).ToScalar() >= 0xF0)
            {
                Vector128<byte> third = Vector128.GreaterThanOrEqual(b2, lead4), fourth = Vector128.GreaterThanOrEqual(b3, lead4);
                first = MakePair(first, Vector128.WidenLower(b0), Vector128.WidenLower(b1), Vector128.WidenLower(b2), Vector128.WidenLower(third.AsSByte()), Vector128.WidenLower(fourth.AsSByte()));
                second = MakePair(second, Vector128.WidenUpper(b0), Vector128.WidenUpper(b1), Vector128.WidenUpper(b2), Vector128.WidenUpper(third.AsSByte()), Vector128.WidenUpper(fourth.AsSByte()));
                ends |= third;
            }
            if (length - i <= 16)
            {
                // The last character ends whatever follows it, which may be left over from another text.
                Vector128<byte> left = Vector128.Create((byte)(length - i));
                ends = (ends | Vector128.Equals(Vector128<byte>.Indices, left - Vector128<byte>.One)) & Vector128.LessThan(Vector128<byte>.Indices, left);
            }
            // One bit for each lane kept, a byte for each half, then the number of them.
            Vector128<byte> bits = ends & Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 1, 2, 4, 8, 16, 32, 64, 128);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            bits = AdvSimd.Arm64.AddPairwise(bits, bits);
            uint masks = bits.AsUInt16().ToScalar(), counts = AdvSimd.PopCount(bits.GetLower()).AsUInt16().ToScalar();
            Squeeze(first, masks & 0xFF).CopyTo(units.Slice(written));
            written += (int)(counts & 0xFF);
            Squeeze(second, masks >> 8).CopyTo(units.Slice(written));
            written += (int)(counts >> 8);
        }
        return written;
    }

    /// <summary>The characters that end at each lane, for those of three bytes at most.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Make(Vector128<ushort> b0, Vector128<ushort> b1, Vector128<ushort> b2)
    {
        Vector128<ushort> six = Vector128.Create((ushort)0x3F);
        Vector128<ushort> made = (b0 & six) | ((b1 & six) << 6) | (Vector128.LessThan(b1.AsInt16(), Vector128.Create((short)0xC0)).AsUInt16() & (b2 << 12));
        return Vector128.ConditionalSelect(Vector128.LessThan(b0.AsInt16(), Vector128.Create((short)0x80)).AsUInt16(), b0, made);
    }

    /// <summary>The two units of the characters of four bytes, at their third and fourth.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> MakePair(Vector128<ushort> made, Vector128<ushort> b0, Vector128<ushort> b1, Vector128<ushort> b2, Vector128<short> third, Vector128<short> fourth)
    {
        Vector128<ushort> six = Vector128.Create((ushort)0x3F);
        Vector128<ushort> high = Vector128.Create((ushort)(0xD800 - 0x40)) + (((b2 & Vector128.Create((ushort)7)) << 8) | ((b1 & six) << 2) | ((b0 & six) >> 4));
        Vector128<ushort> low = Vector128.Create((ushort)0xDC00) | ((b1 & Vector128.Create((ushort)0xF)) << 6) | (b0 & six);
        return Vector128.ConditionalSelect(fourth.AsUInt16(), low, Vector128.ConditionalSelect(third.AsUInt16(), high, made));
    }

    /// <summary>The lanes of <paramref name="units"/> whose bit is set in <paramref name="mask"/>, side by side.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<ushort> Squeeze(Vector128<ushort> units, uint mask)
    {
        // The table has the offset of the first byte of each lane kept: 2 bytes each make the shuffle.
        Vector128<byte> offsets = Vector128.CreateScalarUnsafe(Lanes[(int)(mask & 0xFF)]).AsByte();
        Vector128<byte> shuffle = Vector128.ShuffleNative(offsets, Vector128.Create((byte)0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7)) | Vector128.Create((ushort)0x0100).AsByte();
        return Vector128.ShuffleNative(units.AsByte(), shuffle).AsUInt16();
    }
}
