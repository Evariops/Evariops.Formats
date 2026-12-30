using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// JSON number parsing (port of simdjson's numberparsing): integers to int64/uint64, floats with the
/// Clinger fast path then the Eisel-Lemire algorithm, exact fallback for numbers with more than 19 digits.
/// </summary>
internal static partial class NumberParser
{
    /// <summary>
    /// "No value": returned by <see cref="ComputeFloat64Bits"/> when the exact slow path is needed, and by the slow
    /// paths when the number is invalid. It is a NaN pattern, never produced for a valid number.
    /// </summary>
    /// <remarks>
    /// The slow paths return bits instead of writing an <c>out</c> parameter on purpose: passing the address of a
    /// local to a method that is not inlined forces that local into memory on the hot path too.
    /// </remarks>
    internal const ulong NeedsFallback = ulong.MaxValue;

    private static ReadOnlySpan<double> PowerOfTen =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

    private static ReadOnlySpan<ulong> PowerOfTenU64 =>
    [
        1UL, 10UL, 100UL, 1000UL, 10000UL, 100000UL, 1000000UL, 10000000UL, 100000000UL, 1000000000UL,
        10000000000UL, 100000000000UL, 1000000000000UL, 10000000000000UL, 100000000000000UL,
        1000000000000000UL, 10000000000000000UL,
    ];

    /// <summary>
    /// Sliding window of pshufb indices: the 16 bytes at offset n right-align n digits
    /// (lane j reads byte j - (16 - n); indices with the high bit set produce zero).
    /// </summary>
    private static ReadOnlySpan<byte> ShuffleWindow =>
    [
        240, 241, 242, 243, 244, 245, 246, 247, 248, 249, 250, 251, 252, 253, 254, 255,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
    ];

    /// <summary>
    /// Rows of pshufb indices: row k drops byte k and moves the bytes after it down by one (the last lane reads zero).
    /// </summary>
    private static ReadOnlySpan<byte> DropByte =>
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 7, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 9, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 14, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 15, 128,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 128,
    ];

    /// <summary>
    /// Parses a number of at most 16 bytes that fills <c>buf[src..end]</c> and is an integer or a decimal without an
    /// exponent (<c>-?[0-9]+(\.[0-9]+)?</c>): in a minified document a number ends where the next structural starts, so
    /// the structural index gives its length.
    /// </summary>
    /// <returns>
    /// false for any other number (an exponent, more bytes, whitespace before the next structural, an invalid number,
    /// the end of the input near), with the outputs undefined: <see cref="Parse"/> parses the number then, or reports
    /// it invalid.
    /// </returns>
    /// <remarks>
    /// One vector holds the number. With the length known, its conversion does not wait for a scan of its digits, and
    /// its sign costs no branch (a branch on a random sign is mispredicted half the time). A decimal has at most 15
    /// digits, exact in a double: one division by a power of ten rounds it correctly (Clinger's fast path, as in
    /// <see cref="ComputeFloat64Bits"/>).
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseShort(ReadOnlySpan<byte> buf, int src, int end, out ulong typeWord, out ulong value)
    {
        typeWord = value = 0;
        int length = end - src;
        // One range test, in the form of the slice's own: the reads below are in the slice, of constant length, and
        // test nothing more.
        if (!HasDigitVectors || (uint)(length - 1) >= 16 || (ulong)(uint)src + 16 > (ulong)(uint)buf.Length)
        {
            return false;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            return TryParseShortArm(buf.Slice(src, 16), length, out typeWord, out value);
        }

        ReadOnlySpan<byte> bytes = buf.Slice(src, 16);
        Vector128<byte> digits = Vector128.Create(bytes) - Vector128.Create((byte)'0');
        Vector128<byte> isDigit = IsDigit(digits);
        int sign = bytes[0] == (byte)'-' ? 1 : 0;
        // The bytes of the number that are not digits, the minus aside; the first one ends the integer part.
        uint other = LowBits(~(isDigit.ExtractMostSignificantBits() | (uint)sign), length);
        Vector128<byte> kept = digits & isDigit; // the minus reads as a leading zero
        if (other == 0)
        {
            // An integer: a digit after the sign, and a leading zero only alone.
            if (length == sign || (bytes[sign & 1] == (byte)'0' && length - sign > 1))
            {
                return false;
            }
            ulong magnitude = EightDigitPairs(Ssse3.Shuffle(kept, RightAlign(length)));
            ulong negate = 0 - (ulong)sign;
            typeWord = TapeType.Make(TapeType.Int64, 0);
            value = (magnitude ^ negate) - negate;
            return true;
        }

        // A decimal: digits, a period, then digits up to the end. integerEnd is below the length, at most 16: the mask
        // of its read only tells the JIT so.
        int integerEnd = BitOperations.TrailingZeroCount(other);
        if (integerEnd == sign || (bytes[sign & 1] == (byte)'0' && integerEnd - sign > 1)
            || (other & (other - 1)) != 0 || bytes[integerEnd & 15] != (byte)'.' || integerEnd == length - 1)
        {
            return false;
        }
        Vector128<byte> joined = Ssse3.Shuffle(kept, Vector128.Create(DropByte.Slice(16 * integerEnd, 16)));
        ulong mantissa = EightDigitPairs(Ssse3.Shuffle(joined, RightAlign(length - 1)));
        double d = mantissa / PowerOfTen[length - 1 - integerEnd];
        typeWord = TapeType.Make(TapeType.Double, 0);
        value = BitConverter.DoubleToUInt64Bits(d) | ((ulong)sign << 63);
        return true;
    }

    /// <summary><see cref="TryParseShort"/> for a <see cref="decimal"/>, with the scale of the text.</summary>
    /// <returns>false for zero too, which may have a sign and a scale.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseShortDecimal(ReadOnlySpan<byte> buf, int src, int end, out decimal value)
    {
        if (!TryParseShortDigits(buf, src, end, out ulong mantissa, out int scale, out int sign))
        {
            value = 0;
            return false;
        }
        value = new decimal((int)(uint)mantissa, (int)(uint)(mantissa >> 32), 0, sign != 0, (byte)scale);
        return mantissa != 0;
    }

    /// <summary><see cref="TryParseShort"/> for a <see cref="double"/>: the nearest one, of integers too.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseShortDouble(ReadOnlySpan<byte> buf, int src, int end, out double value)
    {
        if (!TryParseShortDigits(buf, src, end, out ulong mantissa, out int scale, out int sign))
        {
            value = 0;
            return false;
        }
        // The sign is that of the divisor.
        value = mantissa / SignedPowers[(2 * scale) + sign];
        return true;
    }

    /// <summary><see cref="TryParseShort"/> for an integer: false for a decimal, even without a fraction.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseShortInteger(ReadOnlySpan<byte> buf, int src, int end, out long value)
    {
        value = 0;
        int length = end - src;
        if (!HasDigitVectors || (uint)(length - 1) >= 16 || (ulong)(uint)src + 16 > (ulong)(uint)buf.Length)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = buf.Slice(src, 16);
        Vector128<byte> digits = Vector128.Create(bytes) - Vector128.Create((byte)'0');
        Vector128<byte> isDigit = IsDigit(digits);
        int sign = bytes[0] == (byte)'-' ? 1 : 0;
        ulong other = AdvSimd.Arm64.IsSupported
            ? ~(ByteMask.Of(isDigit) | (0xFUL & (0 - (ulong)sign))) & ByteMask.FirstBytes(length)
            : LowBits(~(isDigit.ExtractMostSignificantBits() | (uint)sign), length);
        if (other != 0 || length == sign || (bytes[sign] == (byte)'0' && length - sign > 1))
        {
            return false;
        }
        long magnitude = (long)EightDigitPairs(Vector128.ShuffleNative(digits & isDigit, RightAlign(length))); // the minus reads as a leading zero
        value = (magnitude ^ -sign) + sign;
        return true;
    }

    /// <summary>1, -1, 10, -10, 100... up to 10^15.</summary>
    private static ReadOnlySpan<double> SignedPowers =>
    [
        1e0, -1e0, 1e1, -1e1, 1e2, -1e2, 1e3, -1e3, 1e4, -1e4, 1e5, -1e5, 1e6, -1e6, 1e7, -1e7,
        1e8, -1e8, 1e9, -1e9, 1e10, -1e10, 1e11, -1e11, 1e12, -1e12, 1e13, -1e13, 1e14, -1e14, 1e15, -1e15,
    ];

    /// <summary>
    /// The digits of a number that <see cref="TryParseShort"/> accepts, whether it has a fraction or not: no branch tells.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseShortDigits(ReadOnlySpan<byte> buf, int src, int end, out ulong mantissa, out int scale, out int sign)
    {
        mantissa = 0;
        scale = sign = 0;
        int length = end - src;
        if (!HasDigitVectors || (uint)(length - 1) >= 16 || (ulong)(uint)src + 16 > (ulong)(uint)buf.Length)
        {
            return false;
        }
        ReadOnlySpan<byte> bytes = buf.Slice(src, 16);
        Vector128<byte> text = Vector128.Create(bytes);
        Vector128<byte> digits = text - Vector128.Create((byte)'0');
        Vector128<byte> isDigit = IsDigit(digits);
        sign = bytes[0] == (byte)'-' ? 1 : 0;
        // The bytes of the number that are not digits, the minus aside: one period, or none. An integer reads as if a period
        // followed it.
        int integerEnd;
        bool isOther;
        if (AdvSimd.Arm64.IsSupported)
        {
            ulong inside = ByteMask.FirstBytes(length);
            ulong other = ~(ByteMask.Of(isDigit) | (0xFUL & (0 - (ulong)sign))) & inside;
            integerEnd = Math.Min(ByteMask.First(other), length);
            isOther = other != (ByteMask.Of(Vector128.Equals(text, Vector128.Create((byte)'.'))) & inside) || (other & (other - 1) & ~(0xFUL << (4 * integerEnd))) != 0;
        }
        else
        {
            uint other = LowBits(~(isDigit.ExtractMostSignificantBits() | (uint)sign), length);
            integerEnd = BitOperations.TrailingZeroCount(other | (1u << length));
            isOther = other != LowBits(Vector128.Equals(text, Vector128.Create((byte)'.')).ExtractMostSignificantBits(), length) || (other & (other - 1)) != 0;
        }
        if (isOther || integerEnd == length - 1 || integerEnd == sign || (bytes[sign] == (byte)'0' && integerEnd - sign > 1))
        {
            return false;
        }
        int whole = integerEnd == length ? 1 : 0;
        // One shuffle lines the digits up on the right and drops the period: the lanes that would read the period or a byte
        // before it read the byte before that one (the comparison is -1 there). The minus reads as a leading zero.
        Vector128<byte> index = RightAlign(length + whole);
        index += Vector128.GreaterThan(Vector128.Create((sbyte)(integerEnd + 1)), index.AsSByte()).AsByte();
        mantissa = EightDigitPairs(Vector128.ShuffleNative(digits & isDigit, index));
        scale = length + whole - 1 - integerEnd;
        return true;
    }

    /// <summary>The bytes of <paramref name="digits"/>, less '0', that are digits.</summary>
    /// <remarks>AVX-512 compares into a mask register, and back: two instructions of one cycle are faster.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> IsDigit(Vector128<byte> digits)
        => AdvSimd.IsSupported ? Vector128.LessThan(digits, Vector128.Create((byte)10)) : Vector128.Equals(Vector128.Min(digits, Vector128.Create((byte)9)), digits);

    /// <summary>
    /// <see cref="TryParseShort"/> with NEON: the same steps, on masks of four bits per byte (<see cref="ByteMask"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryParseShortArm(ReadOnlySpan<byte> bytes, int length, out ulong typeWord, out ulong value)
    {
        typeWord = value = 0;
        Vector128<byte> digits = Vector128.Create(bytes) - Vector128.Create((byte)'0');
        Vector128<byte> isDigit = Vector128.LessThan(digits, Vector128.Create((byte)10));
        int sign = bytes[0] == (byte)'-' ? 1 : 0;
        ulong other = ~(ByteMask.Of(isDigit) | (0xFUL & (0 - (ulong)sign))) & ByteMask.FirstBytes(length);
        Vector128<byte> kept = digits & isDigit; // the minus reads as a leading zero
        if (other == 0)
        {
            if (length == sign || (bytes[sign & 1] == (byte)'0' && length - sign > 1))
            {
                return false;
            }
            ulong magnitude = EightDigitPairs(AdvSimd.Arm64.VectorTableLookup(kept, RightAlign(length)));
            ulong negate = 0 - (ulong)sign;
            typeWord = TapeType.Make(TapeType.Int64, 0);
            value = (magnitude ^ negate) - negate;
            return true;
        }

        int integerEnd = ByteMask.First(other);
        if (integerEnd == sign || (bytes[sign & 1] == (byte)'0' && integerEnd - sign > 1)
            || (other >> (integerEnd * ByteMask.PerByte)) != 0xF || bytes[integerEnd & 15] != (byte)'.' || integerEnd == length - 1)
        {
            return false;
        }
        // One lookup lines the digits up on the right and drops the period: the lanes that would read the period or a byte
        // before it read the byte before that one (the comparison is -1 there).
        Vector128<byte> index = RightAlign(length);
        Vector128<byte> beforePeriod = Vector128.LessThanOrEqual(index.AsSByte(), Vector128.Create((sbyte)integerEnd)).AsByte();
        ulong mantissa = EightDigitPairs(AdvSimd.Arm64.VectorTableLookup(kept, index + beforePeriod));
        double d = mantissa / PowerOfTen[length - 1 - integerEnd];
        typeWord = TapeType.Make(TapeType.Double, 0);
        value = BitConverter.DoubleToUInt64Bits(d) | ((ulong)sign << 63);
        return true;
    }

    /// <summary>
    /// <see cref="TryParseShort"/> for 17 to 21 bytes: an integer of 17 to 19 digits, or a decimal of 19 digits at most whose period
    /// is in the first 16 bytes, as coordinates are. ARM64 only; false elsewhere.
    /// </summary>
    /// <remarks>
    /// <see cref="Parse"/> reads such a number in two runs of digits, and the second waits for the length of the first. Here two
    /// registers hold the number whole, which <c>TBL</c> reads as one table: the digits line up in one step, period dropped.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryParseLong(ReadOnlySpan<byte> buf, int src, int end, out ulong typeWord, out ulong value)
    {
        typeWord = value = 0;
        int length = end - src;
        if (!AdvSimd.Arm64.IsSupported || (uint)(length - 17) > 4 || (ulong)(uint)src + 32 > (ulong)(uint)buf.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> bytes = buf.Slice(src, 32);
        Vector128<byte> first = Vector128.Create(bytes) - Vector128.Create((byte)'0');
        Vector128<byte> second = Vector128.Create(bytes.Slice(16)) - Vector128.Create((byte)'0');
        int sign = bytes[0] == (byte)'-' ? 1 : 0;
        // The bytes that are not digits, the minus aside: none in the second register, the period alone in the first one.
        Vector128<byte> isDigit = Vector128.LessThan(first, Vector128.Create((byte)10));
        ulong other = ~(ByteMask.Of(isDigit) | (0xFUL & (0 - (ulong)sign)));
        ulong otherSecond = ~ByteMask.Of(Vector128.LessThan(second, Vector128.Create((byte)10))) & ByteMask.FirstBytes(length - 16);
        int integerEnd = ByteMask.First(other); // 16 without a period
        if (otherSecond != 0 || integerEnd == sign || (bytes[sign & 1] == (byte)'0' && integerEnd - sign > 1))
        {
            return false;
        }
        first &= isDigit; // the minus reads as a leading zero

        // The last 16 digits, and the four before them, of which one is always a zero.
        Vector128<byte> low = Vector128<byte>.Indices + Vector128.Create((byte)(length - 16));
        Vector128<byte> high = low - Vector128.Create((byte)4);
        if (other == 0)
        {
            if (length - sign > 19)
            {
                return false; // may not fit in 64 bits
            }
            ulong magnitude = TwentyDigits(first, second, high, low);
            if (magnitude > long.MaxValue)
            {
                return false; // the tape has another type for it, or it is the one negative number that has no opposite
            }
            ulong negate = 0 - (ulong)sign;
            typeWord = TapeType.Make(TapeType.Int64, 0);
            value = (magnitude ^ negate) - negate;
            return true;
        }
        if (length - sign > 20 || (other >> (integerEnd * ByteMask.PerByte)) != 0xF || bytes[integerEnd & 15] != (byte)'.')
        {
            return false;
        }

        // As in TryParseShortArm: the lanes that would read the period or a byte before it read the byte before that one.
        Vector128<sbyte> period = Vector128.Create((sbyte)integerEnd);
        low += Vector128.LessThanOrEqual(low.AsSByte(), period).AsByte();
        high += Vector128.LessThanOrEqual(high.AsSByte(), period).AsByte();
        typeWord = TapeType.Make(TapeType.Double, 0);
        value = EiselLemireOfDecimal(integerEnd + 1 - length, TwentyDigits(first, second, high, low), (ulong)sign << 63);
        return true;
    }

    /// <summary>
    /// The value of the digits of two registers that the first four lanes of <paramref name="high"/>, then <paramref name="low"/>,
    /// pick: 19 at most, the first one is not counted.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong TwentyDigits(Vector128<byte> first, Vector128<byte> second, Vector128<byte> high, Vector128<byte> low)
    {
        Vector128<byte> top = AdvSimd.Arm64.VectorTableLookup((first, second), high);
        ushort above = AdvSimd.Arm64.AddAcross(AdvSimd.MultiplyWideningLower(top.GetLower(), Vector64.Create((byte)0, 100, 10, 1, 0, 0, 0, 0))).ToScalar();
        return above * 10_000_000_000_000_000UL + EightDigitPairs(AdvSimd.Arm64.VectorTableLookup((first, second), low));
    }

    /// <summary>Whether the CPU has the instructions of <see cref="EightDigitPairs"/> and of what lines the digits up for it.</summary>
    private static bool HasDigitVectors => Sse41.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <summary>The low <paramref name="count"/> bits of <paramref name="bits"/> (<paramref name="count"/> from 1 to 16).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LowBits(uint bits, int count)
        => Bmi2.IsSupported ? Bmi2.ZeroHighBits(bits, (uint)count) : bits & ((1u << count) - 1);

    /// <summary>
    /// The pshufb indices that right-align the first <paramref name="count"/> bytes (1 to 16), as a row of
    /// <see cref="ShuffleWindow"/>: lane j reads byte j - (16 - count), and the lanes before them, whose index has its
    /// high bit set, read zero. Computed rather than read from the table: no range test, no load.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<byte> RightAlign(int count) => Vector128<byte>.Indices + Vector128.Create((byte)(240 + count));

    /// <summary>
    /// Whether <see cref="TapeBuilder.Build{TOffsets}"/> leaves the numbers of arrays to <see cref="ParseRun{TOffsets}"/>: on
    /// ARM64, which has no batches for documents full of numbers.
    /// </summary>
    internal static bool HasRuns => AdvSimd.Arm64.IsSupported;

    /// <summary>
    /// Parses the numbers of an array from structural <paramref name="pos"/> (a number) on, as long as a comma and
    /// another number follow, into <c>tape[tp..]</c> (two words each).
    /// </summary>
    /// <returns>How many numbers, or -1 when one is invalid.</returns>
    /// <remarks>
    /// The caller guarantees a structural after each value (the array closes). Out of line, with the numbers that follow
    /// in one call: in a tape builder's whole state machine, the register allocator spills around every number.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ParseRun<TOffsets>(ReadOnlySpan<byte> buf, uint[] idx, int pos, ulong[] tape, int tp)
        where TOffsets : struct, INumberOffsets
    {
        int count = 0;
        while (true)
        {
            int at = (int)idx[pos];
            int end = (int)idx[pos + 1];
            if (!TryParseShort(buf, at, end, out ulong typeWord, out ulong value)
                && !TryParseLong(buf, at, end, out typeWord, out value)
                && Parse(buf, at, out typeWord, out value) != SimdJsonError.None)
            {
                return -1;
            }
            Span<ulong> two = tape.AsSpan(tp, 2);
            if (TOffsets.Keep)
            {
                typeWord |= (uint)at;
            }
            two[0] = typeWord;
            two[1] = value;
            count++;
            tp += 2;
            if (buf[end] != (byte)',')
            {
                return count;
            }
            byte c = buf[(int)idx[pos + 2]];
            if (((uint)(c - '0') > 9) & (c != (byte)'-')) // & rather than &&: no branch on the sign, often random
            {
                return count;
            }
            pos += 2;
        }
    }

    /// <summary>
    /// Parses the number starting at <c>buf[src]</c> into two tape words.
    /// The caller guarantees that a byte that cannot belong to a number exists before the end of <paramref name="buf"/>.
    /// </summary>
    /// <returns><see cref="SimdJsonError.None"/> or <see cref="SimdJsonError.InvalidNumber"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimdJsonError Parse(ReadOnlySpan<byte> buf, int src, out ulong typeWord, out ulong value)
    {
        int p = src;
        bool negative = buf[p] == (byte)'-';
        if (negative)
        {
            p++;
        }

        int startDigits = p;
        ulong i = 0;
        p = ParseDigitRun(buf, p, ref i);

        int digitCount = p - startDigits;
        if (digitCount == 0 || (buf[startDigits] == (byte)'0' && digitCount > 1))
        {
            typeWord = value = 0;
            return SimdJsonError.InvalidNumber;
        }

        long exponent = 0;
        bool isFloat = false;
        byte next = buf[p];
        if (next == (byte)'.')
        {
            isFloat = true;
            p++;
            int firstAfterPeriod = p;
            p = ParseDigitRun(buf, p, ref i);
            exponent = firstAfterPeriod - p;
            if (exponent == 0)
            {
                typeWord = value = 0;
                return SimdJsonError.InvalidNumber;
            }
            digitCount = p - startDigits;
            next = buf[p];
        }

        if ((next | 0x20) == (byte)'e')
        {
            isFloat = true;
            p = ParseExponent(buf, p + 1, ref exponent);
            if (p < 0)
            {
                typeWord = value = 0;
                return SimdJsonError.InvalidNumber;
            }
            next = buf[p];
        }

        if (!CharTables.IsStructuralOrWhitespace(next))
        {
            typeWord = value = 0;
            return SimdJsonError.InvalidNumber;
        }

        ulong bits;
        if (isFloat)
        {
            typeWord = TapeType.Make(TapeType.Double, 0);
            bits = NeedsFallback;
            if (digitCount <= 19 && (ulong)(exponent - SmallestPower) <= (ulong)(LargestPower - SmallestPower))
            {
                bits = ComputeFloat64Bits(exponent, i, negative);
            }
            if (bits == NeedsFallback)
            {
                bits = FloatSlow(buf, src);
            }
            value = bits;
            return bits != NeedsFallback ? SimdJsonError.None : SimdJsonError.InvalidNumber;
        }

        // Integers. The longest negative int64 has 19 digits, the longest uint64 has 20 (and starts with 1).
        if (digitCount >= 19)
        {
            int longestDigitCount = negative ? 19 : 20;
            if (digitCount > longestDigitCount
                || (negative ? i > (ulong)long.MaxValue + 1 : digitCount == 20 && (buf[src] != (byte)'1' || i <= (ulong)long.MaxValue)))
            {
                // Out of range, or a 20-digit number that overflowed while accumulating.
                typeWord = TapeType.Make(TapeType.Double, 0);
                bits = IntegerSlow(buf, src);
                value = bits;
                return bits != NeedsFallback ? SimdJsonError.None : SimdJsonError.InvalidNumber;
            }
        }

        if (negative)
        {
            typeWord = TapeType.Make(TapeType.Int64, 0);
            value = 0 - i;
        }
        else
        {
            typeWord = TapeType.Make(i > long.MaxValue ? TapeType.UInt64 : TapeType.Int64, 0);
            value = i;
        }
        return SimdJsonError.None;
    }

    /// <summary>Parses the exponent digits after 'e' and adds them to <paramref name="exponent"/>. Returns the next offset, or -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParseExponent(ReadOnlySpan<byte> buf, int p, ref long exponent)
    {
        bool negativeExponent = buf[p] == (byte)'-';
        if (negativeExponent || buf[p] == (byte)'+')
        {
            p++;
        }
        int startExponent = p;
        long expNumber = 0;
        uint digit;
        while ((digit = (uint)(buf[p] - (byte)'0')) <= 9)
        {
            expNumber = 10 * expNumber + digit;
            p++;
        }
        if (p == startExponent)
        {
            return -1;
        }
        if (p > startExponent + 18)
        {
            // Possible overflow: skip leading zeros, then saturate.
            while (buf[startExponent] == (byte)'0')
            {
                startExponent++;
            }
            if (p > startExponent + 18)
            {
                expNumber = 999999999999999999;
            }
        }
        exponent += negativeExponent ? -expNumber : expNumber;
        return p;
    }

    /// <summary>
    /// Floats outside the fast path: more than 19 digits, exponents out of the table range, rounding fallback.
    /// Returns the double bits, or <see cref="NeedsFallback"/> when the number is invalid (infinite).
    /// </summary>
    /// <remarks>
    /// Parses the number again (<see cref="Parse"/> has validated it) rather than taking the fast path's
    /// intermediate values as arguments: those would then stay live through the inlined fast path, where
    /// registers are scarce.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong FloatSlow(ReadOnlySpan<byte> buf, int src)
    {
        int end = src;
        bool negative = buf[end] == (byte)'-';
        if (negative)
        {
            end++;
        }
        int startDigits = end;
        ulong i = 0;
        end = ParseDigitRun(buf, end, ref i);
        long exponent = 0;
        if (buf[end] == (byte)'.')
        {
            end++;
            int firstAfterPeriod = end;
            end = ParseDigitRun(buf, end, ref i);
            exponent = firstAfterPeriod - end;
        }
        int digitCount = end - startDigits; // includes the period, like the fast path
        if ((buf[end] | 0x20) == (byte)'e')
        {
            end = ParseExponent(buf, end + 1, ref exponent);
        }

        // More than 19 significant digits: the mantissa may have overflowed.
        if (digitCount > 19 && SignificantDigits(buf, startDigits, digitCount) > 19)
        {
            return ParseWithBcl(buf, src, end);
        }

        if (exponent < SmallestPower || exponent > LargestPower)
        {
            if (exponent < SmallestPower || i == 0)
            {
                return negative ? 1UL << 63 : 0UL;
            }
            return NeedsFallback; // infinite
        }

        ulong bits = ComputeFloat64Bits(exponent, i, negative);
        return bits != NeedsFallback ? bits : ParseWithBcl(buf, src, end);
    }

    /// <summary>
    /// Integers out of the 64-bit range: exact parse with the BCL, as a double (finds the end of the number again,
    /// for the same reason as <see cref="FloatSlow"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong IntegerSlow(ReadOnlySpan<byte> buf, int src)
    {
        int end = src + 1; // after the sign or the first digit
        while ((uint)(buf[end] - (byte)'0') <= 9)
        {
            end++;
        }
        return ParseWithBcl(buf, src, end);
    }

    /// <summary>
    /// Accumulates the run of decimal digits at <c>buf[p]</c> into <paramref name="value"/>
    /// (value = value * 10^n + digits, wrapping; callers detect overflow from the digit count).
    /// Returns the offset of the first non-digit byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ParseDigitRun(ReadOnlySpan<byte> buf, int p, ref ulong value)
    {
        if (HasDigitVectors && buf.Length - p >= 16)
        {
            // Branch-free: up to 16 digits with one vector sequence. The digit count varies from number to
            // number, so a per-digit loop mispredicts its exit; this keeps consecutive numbers overlapping.
            Vector128<byte> digits = Vector128.Create(buf.Slice(p, 16)) - Vector128.Create((byte)'0');
            Vector128<byte> isDigit = Vector128.LessThan(digits, Vector128.Create((byte)10));
            int n = AdvSimd.IsSupported
                ? ByteMask.First(~ByteMask.Of(isDigit))
                : BitOperations.TrailingZeroCount(~isDigit.ExtractMostSignificantBits()); // 0..16

            Vector128<byte> aligned = AdvSimd.Arm64.IsSupported
                ? AdvSimd.Arm64.VectorTableLookup(digits, RightAlign(n))
                : Ssse3.Shuffle(digits, Vector128.Create(ShuffleWindow.Slice(n, 16)));
            ulong run = EightDigitPairs(aligned);

            value = value * PowerOfTenU64[n] + run;
            p += n;
            if (n < 16)
            {
                return p;
            }
        }

        while (buf.Length - p >= 8)
        {
            ulong eight = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(p, 8));
            if (!IsMadeOfEightDigits(eight))
            {
                break;
            }
            value = value * 100000000 + ParseEightDigits(eight);
            p += 8;
        }
        uint digit;
        while ((digit = (uint)(buf[p] - (byte)'0')) <= 9)
        {
            value = 10 * value + digit;
            p++;
        }
        return p;
    }

    private static int SignificantDigits(ReadOnlySpan<byte> buf, int startDigits, int digitCount)
    {
        int start = startDigits;
        while (buf[start] == (byte)'0' || buf[start] == (byte)'.')
        {
            start++;
        }
        return digitCount - (start - startDigits);
    }

    /// <summary>
    /// Rare path (more than 19 digits, integers beyond 64 bits): exact parse with the BCL.
    /// Returns the double bits, or <see cref="NeedsFallback"/> when the number is invalid or not finite.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong ParseWithBcl(ReadOnlySpan<byte> buf, int src, int end)
    {
        if (!double.TryParse(buf.Slice(src, end - src), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d))
        {
            return NeedsFallback;
        }
        return BitConverter.DoubleToUInt64Bits(d);
    }

    /// <summary>
    /// High 64 bits of the 128-bit product. <c>mulx</c> / <c>umulh</c> return it in a register, while
    /// <see cref="Math.BigMul(ulong, ulong, out ulong)"/> goes through memory for the low half and the
    /// <see cref="UInt128"/> overload needs operator calls that are not always inlined in large methods.
    /// The low half is a plain multiplication (<c>a * b</c>), which runs in parallel.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MultiplyHigh(ulong a, ulong b)
    {
        if (Bmi2.X64.IsSupported)
        {
            return Bmi2.X64.MultiplyNoFlags(a, b);
        }
        if (ArmBase.Arm64.IsSupported)
        {
            return ArmBase.Arm64.MultiplyHigh(a, b);
        }
        return Math.BigMul(a, b, out _);
    }

    /// <summary>The value of 16 right-aligned digits (0 to 9 each, zeros before fewer digits).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong EightDigitPairs(Vector128<byte> aligned)
    {
        if (AdvSimd.Arm64.IsSupported)
        {
            // Each step weighs the left one of two neighbours, then adds them into a lane twice as wide.
            Vector128<ushort> twos = AdvSimd.AddPairwiseWidening(aligned * Vector128.Create((byte)10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1));
            Vector128<uint> fours = AdvSimd.AddPairwiseWidening(twos * Vector128.Create((ushort)100, 1, 100, 1, 100, 1, 100, 1));
            Vector128<ulong> halves = AdvSimd.AddPairwiseWidening(fours * Vector128.Create(10000u, 1, 10000, 1));
            return halves.ToScalar() * 100000000 + halves.GetElement(1);
        }
        Vector128<short> pairs = Ssse3.MultiplyAddAdjacent(aligned, Vector128.Create((sbyte)10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1));
        Vector128<int> quads = Sse2.MultiplyAddAdjacent(pairs, Vector128.Create((short)100, 1, 100, 1, 100, 1, 100, 1));
        Vector128<ushort> packed = Sse41.PackUnsignedSaturate(quads, quads);
        Vector128<uint> eights = Sse2.MultiplyAddAdjacent(packed.AsInt16(), Vector128.Create((short)10000, 1, 10000, 1, 10000, 1, 10000, 1)).AsUInt32();
        return (ulong)eights.ToScalar() * 100000000 + eights.GetElement(1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMadeOfEightDigits(ulong val)
        => ((val & 0xF0F0F0F0F0F0F0F0UL) | (((val + 0x0606060606060606UL) & 0xF0F0F0F0F0F0F0F0UL) >> 4)) == 0x3333333333333333UL;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ParseEightDigits(ulong val)
    {
        val = (val & 0x0F0F0F0F0F0F0F0FUL) * 2561 >> 8;
        val = (val & 0x00FF00FF00FF00FFUL) * 6553601 >> 16;
        return (uint)((val & 0x0000FFFF0000FFFFUL) * 42949672960001UL >> 32);
    }

    /// <summary>
    /// IEEE bits of <paramref name="i"/> * 10^<paramref name="power"/>, rounded to nearest (Clinger fast path,
    /// then Eisel-Lemire). Requires <c>SmallestPower &lt;= power &lt;= LargestPower</c>.
    /// </summary>
    /// <returns>The bits, or <see cref="NeedsFallback"/> when the exact slow path is needed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong ComputeFloat64Bits(long power, ulong i, bool negative)
    {
        ulong sign = negative ? 1UL << 63 : 0UL;
        if (-22 <= power && power <= 22 && i <= 9007199254740991UL)
        {
            // i and 10^|power| are exact doubles, so a single IEEE operation gives the correctly rounded result.
            double d = i;
            d = power < 0 ? d / PowerOfTen[(int)-power] : d * PowerOfTen[(int)power];
            return BitConverter.DoubleToUInt64Bits(d) | sign;
        }
        return EiselLemire(power, i, sign);
    }

    /// <summary>
    /// <see cref="EiselLemire"/> for a <paramref name="power"/> from -22 to 0: the result is neither subnormal nor too large, and no
    /// branch tells. The general method does the rare numbers: zero, those that need more bits, and those halfway between two values.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong EiselLemireOfDecimal(int power, ulong i, ulong sign)
    {
        int zeros = BitOperations.LeadingZeroCount(i);
        ulong shifted = i << zeros;
        ulong factor = PowerOfFive128[2 * (power - (int)SmallestPower)];
        ulong upper = MultiplyHigh(shifted, factor);
        if ((upper & 0x1FF) == 0x1FF || shifted * factor <= 1)
        {
            return EiselLemireOutOfLine(power, i, sign);
        }
        int upperBit = (int)(upper >> 63);
        ulong mantissa = upper >> (upperBit + 9);
        mantissa = (mantissa + (mantissa & 1)) >> 1;
        // The leading bit of the mantissa adds one to the exponent, and two when rounding up gave the next power of two.
        long exponent = (((152170 + 65536) * power) >> 16) + 1024 + 63 - 2 + upperBit - zeros;
        return (mantissa + ((ulong)exponent << 52)) | sign;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong EiselLemireOutOfLine(long power, ulong i, ulong sign) => EiselLemire(power, i, sign);

    /// <summary>
    /// <see cref="ComputeFloat64Bits"/> without its fast path: right for any <paramref name="i"/>, and one branch less.
    /// <paramref name="sign"/> is the sign bit of the result, in its place.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong EiselLemire(long power, ulong i, ulong sign)
    {
        if (i == 0)
        {
            return sign;
        }

        // floor(log2(5^power)) + power + 1024 + 63, valid for power in (-400, 350).
        long exponent = (((152170 + 65536) * power) >> 16) + 1024 + 63;

        int lz = BitOperations.LeadingZeroCount(i);
        i <<= lz;

        int tableIndex = (int)(2 * (power - SmallestPower));
        ReadOnlySpan<ulong> table = PowerOfFive128;
        ulong factor = table[tableIndex];
        ulong firstHigh = MultiplyHigh(i, factor);
        ulong firstLow = i * factor;

        if ((firstHigh & 0x1FF) == 0x1FF)
        {
            // Not enough exact bits: refine with the next 64 bits of 5^power (Mushtak & Lemire: always sufficient).
            ulong secondHigh = MultiplyHigh(i, table[tableIndex + 1]);
            firstLow += secondHigh;
            if (secondHigh > firstLow)
            {
                firstHigh++;
            }
        }

        ulong lower = firstLow;
        ulong upper = firstHigh;
        int upperBit = (int)(upper >> 63);
        ulong mantissa = upper >> (upperBit + 9);
        lz += 1 ^ upperBit;

        long realExponent = exponent - lz;
        if (realExponent <= 0)
        {
            // Subnormal.
            if (-realExponent + 1 >= 64)
            {
                return sign;
            }
            mantissa >>= (int)(-realExponent + 1);
            mantissa += mantissa & 1;
            mantissa >>= 1;
            realExponent = mantissa < (1UL << 52) ? 0 : 1;
            return (mantissa & ~(1UL << 52)) | ((ulong)realExponent << 52) | sign;
        }

        // Round to even when exactly between two floats.
        if (lower <= 1 && power >= -4 && power <= 23 && (mantissa & 3) == 1)
        {
            if ((mantissa << (upperBit + 64 - 53 - 2)) == upper)
            {
                mantissa &= ~1UL;
            }
        }

        mantissa += mantissa & 1;
        mantissa >>= 1;
        if (mantissa >= (1UL << 53))
        {
            mantissa = 1UL << 52;
            realExponent++;
        }
        mantissa &= ~(1UL << 52);

        if (realExponent > 2046)
        {
            return NeedsFallback;
        }

        return mantissa | ((ulong)realExponent << 52) | sign;
    }
}
