using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Number parsing eight at a time with AVX-512 (<see cref="NumberBatchAvx2"/> without it): the tape builder only records
/// where the numbers are, and this class then parses all of them, in lanes rather than one by one.
/// </summary>
/// <remarks>
/// <para>
/// For eight numbers at a time, each read as a window starting at its first byte: 16 bytes (four windows per register)
/// as long as the numbers end within them, which is the common case (integers, floats of up to 15 characters),
/// 32 bytes (two per register) otherwise:
/// </para>
/// <list type="number">
/// <item>Structure: one comparison per class (digit, period, '0', structural or whitespace) gives one mask bit per
/// byte, and the structure of the eight numbers (<c>-?digits(.digits)?</c> followed by a structural or whitespace)
/// is read from the masks in 32-bit lanes: trailing zero counts and variable shifts instead of loops.</item>
/// <item>Digits: one byte permutation per window drops the sign and the period and right-aligns the digits
/// (<c>vpshufb</c> within 128-bit lanes for 16-byte windows, <c>vpermt2b</c> for 32-byte ones); <c>pmaddubsw</c> /
/// <c>pmaddwd</c> sum them by groups of 8, and a mantissa is high * 10^8 + low (16 bytes) or high * 10^16 + low.</item>
/// <item>Conversion, in 64-bit lanes: integers are negated where needed. A float is m / 10^f (f fraction digits,
/// at most 22 so that 10^f is exact). Below 2^53, m is an exact double and one division rounds correctly (Clinger),
/// which is always the case with 16-byte windows. Above, m = mh + ml with mh (the low 7 bits cleared) and ml exact
/// doubles: q = mh / 10^f rounded, its remainder mh - q * 10^f is exact (one FMA), and the correction
/// (remainder + ml) / 10^f, a few ulps of q, needs no exactness: q + correction rounds correctly unless it lies within
/// 2^-40 ulp of a rounding boundary, which Fast2Sum (its exact rounding error) detects. Powers of ten come from tables
/// held in registers (vpermt2q), not from gathers.</item>
/// </list>
/// <para>
/// The three steps run as separate passes over chunks of 64 numbers: one step for eight numbers is a long dependency
/// chain of a few hundred instructions, more than the reorder buffer holds, so a single loop would run the chains of
/// consecutive batches one after the other; separate passes have short iterations that overlap. Each pass is its
/// own method: in one large method the JIT runs out of inlining budget and calls even span conversions.
/// </para>
/// <para>
/// Lanes the vector path does not handle go through <see cref="NumberParser"/>: exponents, more than 18 digits or
/// 22 fraction digits, numbers of 31 bytes or more, invalid numbers, whitespace after a number other than the four
/// JSON ones... and the rare floats close to a rounding boundary.
/// </para>
/// </remarks>
internal static class NumberBatch
{
    private const int Chunk = 64; // numbers per pass
    private const int Hysteresis = 2; // see StructurePass

    /// <summary>Whether the CPU has the instructions of the batch path.</summary>
    public static bool IsSupported =>
        Avx512Vbmi.IsSupported && Avx512DQ.IsSupported && Avx512CD.IsSupported && Avx512CD.VL.IsSupported;

    /// <summary>10^-f for f = 0..31, rounded (only f &lt;= 22 is used).</summary>
    private static ReadOnlySpan<double> InversePowerOfTen =>
    [
        1e-0, 1e-1, 1e-2, 1e-3, 1e-4, 1e-5, 1e-6, 1e-7, 1e-8, 1e-9, 1e-10, 1e-11, 1e-12, 1e-13, 1e-14, 1e-15,
        1e-16, 1e-17, 1e-18, 1e-19, 1e-20, 1e-21, 1e-22, 1e-23, 1e-24, 1e-25, 1e-26, 1e-27, 1e-28, 1e-29, 1e-30, 1e-31,
    ];

    /// <summary>10^f for f = 0..31 (only f &lt;= 22 is used: exact powers of ten).</summary>
    private static ReadOnlySpan<double> PowerOfTen =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15,
        1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22, 1e23, 1e24, 1e25, 1e26, 1e27, 1e28, 1e29, 1e30, 1e31,
    ];

    /// <summary>Lane index within each 32-byte half.</summary>
    private static readonly Vector512<byte> s_iota = Vector512.Create(
        (byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);

    /// <summary>0 in the low half, 0x20 in the high half: makes the permute indices of the second window of a pair read it.</summary>
    private static readonly Vector512<byte> s_upperHalf = Vector512.Create(Vector256<byte>.Zero, Vector256.Create((byte)0x20));

    /// <summary>0 in the low half, 4 in the high half: selects the 32-bit lane of the second number of a pair.</summary>
    private static readonly Vector512<byte> s_pairLane = Vector512.Create(Vector256<byte>.Zero, Vector256.Create((byte)4));

    /// <summary>
    /// Parses the numbers recorded by <see cref="TapeBuilder.BuildDeferred"/>: <paramref name="records"/> holds one pair
    /// per number, in document order: its tape position, then its input offset. Writes their type and value words.
    /// </summary>
    /// <returns><see cref="SimdJsonError.None"/>, or <see cref="SimdJsonError.InvalidNumber"/> when one of them is invalid.</returns>
    public static SimdJsonError Parse<TOffsets>(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> records, ulong[] tape)
        where TOffsets : struct, INumberOffsets
    {
        int n = records.Length / 2;
        int k = 0;
        if (n >= 8)
        {
            k = ParseBatches<TOffsets>(buf, records, tape);
            if (k < 0)
            {
                return SimdJsonError.InvalidNumber;
            }
        }
        for (; k < n; k++)
        {
            ReadOnlySpan<uint> record = records.Slice(2 * k, 2);
            if (!ParseOne<TOffsets>(buf, (int)record[1], tape, (int)record[0]))
            {
                return SimdJsonError.InvalidNumber;
            }
        }
        return SimdJsonError.None;
    }

    /// <summary>
    /// The vector passes over chunks of 64 numbers (the last ones of a document, without a whole window, are left to the
    /// caller). Returns the number of numbers parsed, or -1 when one of them is invalid.
    /// </summary>
    private static int ParseBatches<TOffsets>(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> records, ulong[] tape)
        where TOffsets : struct, INumberOffsets
    {
        Span<uint> positions = stackalloc uint[Chunk];   // tape positions
        Span<uint> offsets = stackalloc uint[Chunk];     // input offsets
        Span<byte> digits = stackalloc byte[Chunk * 32]; // the windows minus '0' (saturated): 256 bytes per batch
        Span<uint> windows = stackalloc uint[Chunk];     // e - 33 | (32 - fraction digits) << 8 | negative << 16
        Span<ulong> mantissas = stackalloc ulong[Chunk];
        Span<byte> redo = stackalloc byte[Chunk / 8];
        Span<byte> wide = stackalloc byte[Chunk / 8];    // 1: 32-byte windows, 0: 16-byte windows
        int fit = Hysteresis;                            // see StructurePass

        int n = records.Length / 2;
        int k = 0;
        long last = (long)buf.Length - 32; // last offset with a whole window
        Vector512<uint> split = Vector512.Create(0u, 2, 4, 6, 8, 10, 12, 14, 1, 3, 5, 7, 9, 11, 13, 15);
        while (n - k >= 8)
        {
            int count = Math.Min(Chunk, n - k) & ~7;
            for (int i = 0; i < count; i += 8)
            {
                Vector512<uint> pairs = Avx512F.PermuteVar16x32(Vector512.Create(records.Slice(2 * (k + i), 16)), split);
                pairs.GetLower().CopyTo(positions.Slice(i, 8));
                pairs.GetUpper().CopyTo(offsets.Slice(i, 8));
            }
            int batches = count / 8;
            while (batches > 0 && offsets[batches * 8 - 1] > last)
            {
                batches--;
            }
            if (batches == 0)
            {
                break;
            }
            fit = StructurePass(buf, offsets, digits, windows, redo, wide, batches, fit);
            DigitsPass(digits, windows, mantissas, wide, batches);
            if (!ConvertPass<TOffsets>(buf, offsets, mantissas, windows, redo, positions, tape, batches))
            {
                return -1;
            }
            k += batches * 8;
        }
        return k;
    }

    /// <summary>
    /// Pass 1 over the batches of a chunk: 16-byte windows while the numbers fit in them, 32-byte windows otherwise.
    /// <paramref name="fit"/> counts the batches in a row whose numbers fitted in 16 bytes; after a batch that did not,
    /// 16-byte windows are tried again only from <see cref="Hysteresis"/> such batches on (documents that mix short
    /// and long numbers, such as identifiers and counts, would otherwise do many batches twice). Returns it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StructurePass(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> offsets, Span<byte> digits, Span<uint> windows,
        Span<byte> redo, Span<byte> wide, int batches, int fit)
    {
        for (int b = 0; b < batches; b++)
        {
            ReadOnlySpan<uint> o = offsets.Slice(b * 8, 8);
            Span<byte> d = digits.Slice(b * 256, 256);
            Span<uint> w = windows.Slice(b * 8, 8);
            uint r;
            if (fit >= Hysteresis)
            {
                r = Structure16(buf, o, d, w);
                wide[b] = 0;
                if (r > 0xFF)
                {
                    r = Structure(buf, o, d, w) & 0xFF;
                    wide[b] = 1;
                    fit = 0;
                }
            }
            else
            {
                r = Structure(buf, o, d, w);
                wide[b] = 1;
                fit = r > 0xFF ? fit + 1 : 0;
                r &= 0xFF;
            }
            redo[b] = (byte)r;
        }
        return fit;
    }

    /// <summary>Pass 2 over the batches of a chunk.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void DigitsPass(ReadOnlySpan<byte> digits, ReadOnlySpan<uint> windows, Span<ulong> mantissas, ReadOnlySpan<byte> wide, int batches)
    {
        for (int b = 0; b < batches; b++)
        {
            if (wide[b] == 0)
            {
                Digits16(digits.Slice(b * 256, 128), windows.Slice(b * 8, 8), mantissas.Slice(b * 8, 8));
            }
            else
            {
                Digits(digits.Slice(b * 256, 256), windows.Slice(b * 8, 8), mantissas.Slice(b * 8, 8));
            }
        }
    }

    /// <summary>Pass 3 over the batches of a chunk, then the scalar parser for the lanes to redo; false on an invalid number.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ConvertPass<TOffsets>(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> offsets, ReadOnlySpan<ulong> mantissas, ReadOnlySpan<uint> windows,
        ReadOnlySpan<byte> redo, ReadOnlySpan<uint> positions, ulong[] tape, int batches)
        where TOffsets : struct, INumberOffsets
    {
        ReadOnlySpan<double> p10 = PowerOfTen;
        Vector512<double> p10a = Vector512.Create(p10.Slice(0, 8)), p10b = Vector512.Create(p10.Slice(8, 8));
        Vector512<double> p10c = Vector512.Create(p10.Slice(16, 8)), p10d = Vector512.Create(p10.Slice(24, 8));
        ReadOnlySpan<double> i10 = InversePowerOfTen;
        Vector512<double> i10a = Vector512.Create(i10.Slice(0, 8)), i10b = Vector512.Create(i10.Slice(8, 8));
        Vector512<double> i10c = Vector512.Create(i10.Slice(16, 8)), i10d = Vector512.Create(i10.Slice(24, 8));
        for (int b = 0; b < batches; b++)
        {
            ReadOnlySpan<uint> at = positions.Slice(b * 8, 8);
            uint bad = redo[b] | Convert(mantissas.Slice(b * 8, 8), windows.Slice(b * 8, 8), at, tape, p10a, p10b, p10c, p10d, i10a, i10b, i10c, i10d);
            if (TOffsets.Keep)
            {
                KeepOffsets(at, offsets.Slice(b * 8, 8), tape);
            }
            while (bad != 0)
            {
                int lane = BitOperations.TrailingZeroCount(bad);
                if (!ParseOne<TOffsets>(buf, (int)offsets[b * 8 + lane], tape, (int)at[lane]))
                {
                    return false;
                }
                bad &= bad - 1;
            }
        }
        return true;
    }

    /// <summary>
    /// For typed reads: adds the input offsets of the numbers to their type words (see <see cref="TapeType"/>), after
    /// <c>Convert</c>, which plain parsing runs alone and unchanged. The lanes parsed again by <see cref="ParseOne"/>
    /// write their offset themselves.
    /// </summary>
    internal static void KeepOffsets(ReadOnlySpan<uint> positions, ReadOnlySpan<uint> offsets, ulong[] tape)
    {
        for (int lane = 0; lane < positions.Length; lane++)
        {
            tape[(int)positions[lane]] |= offsets[lane];
        }
    }

    /// <summary>Scalar parse of the number at input offset <paramref name="offset"/>, written at tape position <paramref name="t"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool ParseOne<TOffsets>(ReadOnlySpan<byte> buf, int offset, ulong[] tape, int t)
        where TOffsets : struct, INumberOffsets
    {
        if (NumberParser.Parse(buf, offset, out ulong type, out ulong value) != SimdJsonError.None)
        {
            return false;
        }
        Span<ulong> two = tape.AsSpan(t, 2);
        if (TOffsets.Keep)
        {
            type |= (uint)offset;
        }
        two[0] = type;
        two[1] = value;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Load(ReadOnlySpan<byte> buf, uint a, uint b)
        => Vector512.Create(Vector256.Create(buf.Slice((int)a, 32)), Vector256.Create(buf.Slice((int)b, 32)));

    /// <summary>Trailing zero count of each lane (-1 for 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> TrailingZeroCount(Vector256<uint> x)
        => Vector256.Create(31u) - Avx512CD.VL.LeadingZeroCount(x & (Vector256<uint>.Zero - x));

    /// <summary>Masks of a pair of 32-byte windows (one bit per byte, the second window in the high 32 bits).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Classify(Vector512<byte> z, out ulong digit, out ulong dot, out ulong zero, out ulong end)
    {
        // Structural or whitespace, as in stage 1: pshufb on the low nibble, then a comparison with the input.
        Vector512<byte> wsTable = Vector512.Create(
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100);
        Vector512<byte> opTable = Vector512.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0);

        Vector512<byte> c0 = Vector512.Create((byte)'0');
        digit = Vector512.LessThan(z - c0, Vector512.Create((byte)10)).ExtractMostSignificantBits();
        dot = Vector512.Equals(z, Vector512.Create((byte)'.')).ExtractMostSignificantBits();
        zero = Vector512.Equals(z, c0).ExtractMostSignificantBits();
        end = (Vector512.Equals(z, Avx512BW.Shuffle(wsTable, z))
            | Vector512.Equals(z | Vector512.Create((byte)0x20), Avx512BW.Shuffle(opTable, z))).ExtractMostSignificantBits();
    }

    /// <summary>Pass 1: structure of eight numbers; stores their digits and permute windows, returns the lanes to redo.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Structure(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> off, Span<byte> digits, Span<uint> windows)
    {
        Vector512<byte> z0 = Load(buf, off[0], off[1]);
        Vector512<byte> z1 = Load(buf, off[2], off[3]);
        Vector512<byte> z2 = Load(buf, off[4], off[5]);
        Vector512<byte> z3 = Load(buf, off[6], off[7]);
        Classify(z0, out ulong d0, out ulong p0, out ulong o0, out ulong t0);
        Classify(z1, out ulong d1, out ulong p1, out ulong o1, out ulong t1);
        Classify(z2, out ulong d2, out ulong p2, out ulong o2, out ulong t2);
        Classify(z3, out ulong d3, out ulong p3, out ulong o3, out ulong t3);
        // Digits become 0..9, '-' and '.' become 0 (the windows read no other byte).
        Vector512<byte> c0 = Vector512.Create((byte)'0');
        Avx512BW.SubtractSaturate(z0, c0).CopyTo(digits);
        Avx512BW.SubtractSaturate(z1, c0).CopyTo(digits.Slice(64));
        Avx512BW.SubtractSaturate(z2, c0).CopyTo(digits.Slice(128));
        Avx512BW.SubtractSaturate(z3, c0).CopyTo(digits.Slice(192));

        // One number per 32-bit lane. The first byte is '-' or a digit (the tape builder dispatched on it);
        // byte 31 never extends a number, so that every trailing zero count has a set bit to find.
        Vector256<uint> one = Vector256<uint>.One;
        Vector256<uint> nonDigit = ~Vector256.Create(d0, d1, d2, d3).AsUInt32() | Vector256.Create(0x80000000u);
        Vector256<uint> dots = Vector256.Create(p0, p1, p2, p3).AsUInt32();
        Vector256<uint> zeros = Vector256.Create(o0, o1, o2, o3).AsUInt32();
        Vector256<uint> ends = Vector256.Create(t0, t1, t2, t3).AsUInt32();

        Vector256<uint> sign = nonDigit & one;
        Vector256<uint> intEnd = TrailingZeroCount(nonDigit & ~one);
        Vector256<uint> isFloat = Avx2.ShiftRightLogicalVariable(dots, intEnd) & one;
        Vector256<uint> fracEnd = TrailingZeroCount(nonDigit & Avx2.ShiftLeftLogicalVariable(~one, intEnd));
        Vector256<uint> floats = Vector256.Equals(isFloat, one);
        Vector256<uint> end = Vector256.ConditionalSelect(floats, fracEnd, intEnd);
        Vector256<uint> fraction = (fracEnd - intEnd - one) & floats;
        Vector256<uint> intDigits = intEnd - sign;
        Vector256<uint> bad = Vector256.GreaterThan(end, Vector256.Create(30u))
            | Vector256.GreaterThan(intDigits + fraction, Vector256.Create(18u))
            | Vector256.Equals(intDigits, Vector256<uint>.Zero)
            | (floats & Vector256.Equals(fraction, Vector256<uint>.Zero))
            | (Vector256.GreaterThan(intDigits, one) & Vector256.Equals(Avx2.ShiftRightLogicalVariable(zeros, sign) & one, one))
            | Vector256.Equals(Avx2.ShiftRightLogicalVariable(ends, end) & one, Vector256<uint>.Zero);

        // Lane j of the aligned digits reads byte j + e - 33, where e = end + 1 for integers and end for floats,
        // plus one from lane 32 - fraction on (after the period); negative indices read zeros.
        (((end - isFloat - Vector256.Create(32u)) & Vector256.Create(0xFFu)) | ((Vector256.Create(32u) - fraction) << 8) | (sign << 16)).CopyTo(windows);
        // 0x100: every number ends within 16 bytes (the next batch can try 16-byte windows).
        return bad.ExtractMostSignificantBits() | (Vector256.LessThanOrEqual(end, Vector256.Create(15u)).ExtractMostSignificantBits() == 0xFF ? 0x100u : 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<byte> Load4(ReadOnlySpan<byte> buf, uint a, uint b, uint c, uint d)
        => Vector512.Create(
            Vector256.Create(Vector128.Create(buf.Slice((int)a, 16)), Vector128.Create(buf.Slice((int)b, 16))),
            Vector256.Create(Vector128.Create(buf.Slice((int)c, 16)), Vector128.Create(buf.Slice((int)d, 16))));

    /// <summary>The 16-bit masks of eight numbers (four per 64-bit mask), one per 32-bit lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Widen(ulong a, ulong b)
        => Avx2.ConvertToVector256Int32(Vector128.Create(a, b).AsUInt16()).AsUInt32();

    /// <summary>
    /// Pass 1 with 16-byte windows (four per register): same structure and same window encoding as
    /// <see cref="Structure"/>. Returns the lanes to redo, plus 0x100 when a number may not end within 16 bytes (the
    /// batch then takes 32-byte windows).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Structure16(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> off, Span<byte> digits, Span<uint> windows)
    {
        Vector512<byte> z0 = Load4(buf, off[0], off[1], off[2], off[3]);
        Vector512<byte> z1 = Load4(buf, off[4], off[5], off[6], off[7]);
        Classify(z0, out ulong d0, out ulong p0, out ulong o0, out ulong t0);
        Classify(z1, out ulong d1, out ulong p1, out ulong o1, out ulong t1);
        Vector512<byte> c0 = Vector512.Create((byte)'0');
        Avx512BW.SubtractSaturate(z0, c0).CopyTo(digits);
        Avx512BW.SubtractSaturate(z1, c0).CopyTo(digits.Slice(64));

        // Byte 15 never extends a number here.
        Vector256<uint> one = Vector256<uint>.One;
        Vector256<uint> nonDigit = Widen(~d0, ~d1) | Vector256.Create(0x8000u);
        Vector256<uint> dots = Widen(p0, p1);
        Vector256<uint> zeros = Widen(o0, o1);
        Vector256<uint> ends = Widen(t0, t1);

        Vector256<uint> sign = nonDigit & one;
        Vector256<uint> intEnd = TrailingZeroCount(nonDigit & ~one);
        Vector256<uint> isFloat = Avx2.ShiftRightLogicalVariable(dots, intEnd) & one;
        Vector256<uint> fracEnd = TrailingZeroCount(nonDigit & Avx2.ShiftLeftLogicalVariable(~one, intEnd));
        Vector256<uint> floats = Vector256.Equals(isFloat, one);
        Vector256<uint> end = Vector256.ConditionalSelect(floats, fracEnd, intEnd);
        Vector256<uint> fraction = (fracEnd - intEnd - one) & floats;
        Vector256<uint> intDigits = intEnd - sign;
        Vector256<uint> bad = Vector256.Equals(intDigits, Vector256<uint>.Zero)
            | (floats & Vector256.Equals(fraction, Vector256<uint>.Zero))
            | (Vector256.GreaterThan(intDigits, one) & Vector256.Equals(Avx2.ShiftRightLogicalVariable(zeros, sign) & one, one))
            | Vector256.Equals(Avx2.ShiftRightLogicalVariable(ends, end) & one, Vector256<uint>.Zero);
        Vector256<uint> tooLong = bad & Vector256.GreaterThanOrEqual(end, Vector256.Create(15u));

        (((end - isFloat - Vector256.Create(32u)) & Vector256.Create(0xFFu)) | ((Vector256.Create(32u) - fraction) << 8) | (sign << 16)).CopyTo(windows);
        return bad.ExtractMostSignificantBits() | (tooLong == Vector256<uint>.Zero ? 0 : 0x100u);
    }

    /// <summary>j + 16 in byte j of each 128-bit lane: the 32-byte window formula, read in 16-byte windows.</summary>
    private static readonly Vector512<byte> s_iota16 = Vector512.Create(
        (byte)16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31,
        16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);

    /// <summary>Byte 4i in each byte of the 128-bit lane i: the window word of the i-th number of the first four.</summary>
    private static readonly Vector512<byte> s_quadLane = Vector512.Create(
        Vector256.Create(Vector128.Create((byte)0), Vector128.Create((byte)4)), Vector256.Create(Vector128.Create((byte)8), Vector128.Create((byte)12)));

    /// <summary>Pass 2 with 16-byte windows: mantissas of eight numbers of at most 15 digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Digits16(ReadOnlySpan<byte> digits, ReadOnlySpan<uint> windowSpan, Span<ulong> mantissas)
    {
        Vector512<byte> windows = Vector256.Create(windowSpan).AsByte().ToVector512();
        Vector512<ulong> r0 = QuadMantissas(Vector512.Create(digits.Slice(0, 64)), windows, s_quadLane);
        Vector512<ulong> r1 = QuadMantissas(Vector512.Create(digits.Slice(64, 64)), windows, s_quadLane + Vector512.Create((byte)16));
        Avx512F.PermuteVar8x64x2(r0, Vector512.Create(0UL, 2, 4, 6, 8, 10, 12, 14), r1).CopyTo(mantissas);
    }

    /// <summary>
    /// Right-aligns the digits of four 16-byte windows within their 128-bit lanes (vpshufb: negative indices give
    /// zeros) and sums them: the mantissa of lane i is in 64-bit lane 2i.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> QuadMantissas(Vector512<byte> digits, Vector512<byte> windows, Vector512<byte> control)
    {
        Vector512<byte> start = Avx512Vbmi.PermuteVar64x8(windows, control);
        Vector512<byte> threshold = Avx512Vbmi.PermuteVar64x8(windows, control + Vector512<byte>.One);
        Vector512<byte> index = (s_iota16 + start) - Vector512.GreaterThanOrEqual(s_iota16, threshold);
        Vector512<byte> aligned = Avx512BW.Shuffle(digits, index);

        Vector512<short> pairs = Avx512BW.MultiplyAddAdjacent(aligned, Vector512.Create(
            10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1,
            10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, (sbyte)1));
        Vector512<int> quads = Avx512BW.MultiplyAddAdjacent(pairs, Vector512.Create(
            100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, (short)1));
        Vector512<ushort> packed = Avx512BW.PackUnsignedSaturate(quads, quads);
        Vector512<uint> eights = Avx512BW.MultiplyAddAdjacent(packed.AsInt16(), Vector512.Create(
            10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1,
            10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, (short)1)).AsUInt32();
        return Avx512F.Multiply(eights, Vector512.Create(100000000u)) + (eights.AsUInt64() >> 32);
    }

    /// <summary>Pass 2: mantissas of eight numbers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Digits(ReadOnlySpan<byte> digits, ReadOnlySpan<uint> windowSpan, Span<ulong> mantissas)
    {
        Vector512<byte> windows = Vector256.Create(windowSpan).AsByte().ToVector512();
        Vector512<ulong> r0 = PairMantissas(Vector512.Create(digits.Slice(0, 64)), windows, 0);
        Vector512<ulong> r1 = PairMantissas(Vector512.Create(digits.Slice(64, 64)), windows, 8);
        Vector512<ulong> r2 = PairMantissas(Vector512.Create(digits.Slice(128, 64)), windows, 16);
        Vector512<ulong> r3 = PairMantissas(Vector512.Create(digits.Slice(192, 64)), windows, 24);
        Vector512<ulong> x01 = Avx512F.PermuteVar8x64x2(r0, Vector512.Create(0UL, 4, 8, 12, 2, 6, 10, 14), r1);
        Vector512<ulong> x23 = Avx512F.PermuteVar8x64x2(r2, Vector512.Create(0UL, 4, 8, 12, 2, 6, 10, 14), r3);
        Vector512<ulong> high = Avx512F.PermuteVar8x64x2(x01, Vector512.Create(0UL, 1, 2, 3, 8, 9, 10, 11), x23);
        Vector512<ulong> low = Avx512F.PermuteVar8x64x2(x01, Vector512.Create(4UL, 5, 6, 7, 12, 13, 14, 15), x23);
        (high * Vector512.Create(10000000000000000UL) + low).CopyTo(mantissas);
    }

    /// <summary>
    /// Right-aligns the mantissa digits of a pair of windows and sums them by groups of 8: returns the 64-bit lanes
    /// [high, ., low, ., high', ., low', .], where a mantissa is high * 10^16 + low.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> PairMantissas(Vector512<byte> digits, Vector512<byte> windows, byte lane)
    {
        Vector512<byte> control = Vector512.Create(lane) + s_pairLane;
        Vector512<byte> start = Avx512Vbmi.PermuteVar64x8(windows, control);
        Vector512<byte> threshold = Avx512Vbmi.PermuteVar64x8(windows, control + Vector512<byte>.One);
        Vector512<byte> index = ((s_iota + start) - Vector512.GreaterThanOrEqual(s_iota, threshold)) | s_upperHalf;
        Vector512<byte> aligned = Avx512Vbmi.PermuteVar64x8x2(digits, index, Vector512<byte>.Zero);

        Vector512<short> pairs = Avx512BW.MultiplyAddAdjacent(aligned, Vector512.Create(
            10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1,
            10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, (sbyte)1));
        Vector512<int> quads = Avx512BW.MultiplyAddAdjacent(pairs, Vector512.Create(
            100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, (short)1));
        Vector512<ushort> packed = Avx512BW.PackUnsignedSaturate(quads, quads);
        Vector512<uint> eights = Avx512BW.MultiplyAddAdjacent(packed.AsInt16(), Vector512.Create(
            10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1,
            10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, (short)1)).AsUInt32();
        // Per 16 digits: [e0 e1 e0 e1] -> e0 * 10^8 + e1.
        return Avx512F.Multiply(eights, Vector512.Create(100000000u)) + (eights.AsUInt64() >> 32);
    }

    /// <summary>Pass 3: type and value words of eight numbers, written to the tape; returns the lanes to redo.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Convert(ReadOnlySpan<ulong> mantissaSpan, ReadOnlySpan<uint> windowSpan, ReadOnlySpan<uint> at, ulong[] tape,
        Vector512<double> p10a, Vector512<double> p10b, Vector512<double> p10c, Vector512<double> p10d,
        Vector512<double> i10a, Vector512<double> i10b, Vector512<double> i10c, Vector512<double> i10d)
    {
        Vector512<ulong> mantissa = Vector512.Create(mantissaSpan);
        Vector256<uint> w = Vector256.Create(windowSpan);
        Vector256<uint> fraction = Vector256.Create(32u) - ((w >> 8) & Vector256.Create(0xFFu));
        Vector512<ulong> negative = Avx512F.ConvertToVector512UInt64((w >> 16) & Vector256<uint>.One);
        Vector512<ulong> values = Vector512.ConditionalSelect(Vector512.Equals(negative, Vector512<ulong>.One), Vector512<ulong>.Zero - mantissa, mantissa);
        Vector512<ulong> types = Vector512.Create(TapeType.Make(TapeType.Int64, 0));
        Vector256<uint> floats = ~Vector256.Equals(fraction, Vector256<uint>.Zero);
        uint bad = 0;
        if (floats != Vector256<uint>.Zero)
        {
            Vector512<ulong> fraction64 = Avx512F.ConvertToVector512UInt64(fraction);
            Vector512<ulong> floats64 = Avx512F.ConvertToVector512UInt64(floats.AsInt32()).AsUInt64(); // sign extension
            Vector512<long> f = fraction64.AsInt64();
            Vector512<double> high = Vector512.GreaterThan(fraction64, Vector512.Create(15UL)).AsDouble();
            Vector512<double> scale = Vector512.ConditionalSelect(high, Avx512F.PermuteVar8x64x2(p10c, f, p10d), Avx512F.PermuteVar8x64x2(p10a, f, p10b));
            // 10^fraction is exact up to 10^22; beyond, the scalar parser.
            bad = (uint)(floats64 & Vector512.GreaterThan(fraction64, Vector512.Create(22UL))).ExtractMostSignificantBits();
            Vector512<ulong> big = floats64 & Vector512.GreaterThan(mantissa, Vector512.Create(9007199254740991UL));
            Vector512<double> bits;
            if (big == Vector512<ulong>.Zero)
            {
                // Clinger: the mantissa and 10^fraction are exact doubles, so one division rounds correctly.
                bits = Avx512DQ.ConvertToVector512Double(mantissa) / scale;
            }
            else
            {
                // Mantissas of 2^53 or more: m = mh + ml, mh (the low 7 bits cleared) and ml exact doubles. q = mh / 10^f
                // rounded; its remainder r = mh - q * 10^f is exact (one FMA); then m / 10^f = q + (r + ml) / 10^f, where the
                // correction is a few ulps of q at most and needs no exactness: s = q + correction is the correctly rounded
                // result unless q + correction is within 2^-40 ulp of a rounding boundary (Fast2Sum gives its exact
                // rounding error), which goes to the scalar parser. Lanes below 2^53 keep q: mh = m, so q is Clinger.
                Vector512<ulong> low = big & Vector512.Create(127UL);
                Vector512<double> mh = Avx512DQ.ConvertToVector512Double(Vector512.AndNot(mantissa, low));
                Vector512<double> ml = Avx512DQ.ConvertToVector512Double(mantissa & low);
                Vector512<double> inverse = Vector512.ConditionalSelect(high, Avx512F.PermuteVar8x64x2(i10c, f, i10d), Avx512F.PermuteVar8x64x2(i10a, f, i10b));
                Vector512<double> q = mh / scale;
                Vector512<double> correction = (Avx512F.FusedMultiplyAddNegated(q, scale, mh) + ml) * inverse;
                Vector512<double> s = q + correction;
                Vector512<double> error = correction - (s - q);
                Vector512<ulong> exponent = s.AsUInt64() & Vector512.Create(0x7FF0000000000000UL);
                Vector512<double> halfUlp = (exponent - Vector512.Create(53UL << 52)).AsDouble();
                Vector512<double> tolerance = (exponent - Vector512.Create(93UL << 52)).AsDouble();
                // A power of 2 has a closer neighbour below: also the scalar parser.
                Vector512<ulong> unsure = Vector512.LessThanOrEqual(halfUlp - Vector512.Abs(error), tolerance).AsUInt64()
                    | Vector512.Equals(s.AsUInt64() & Vector512.Create(0xFFFFFFFFFFFFFUL), Vector512<ulong>.Zero);
                bad |= (uint)(big & unsure).ExtractMostSignificantBits();
                bits = Vector512.ConditionalSelect(big.AsDouble(), s, q);
            }
            values = Vector512.ConditionalSelect(floats64, bits.AsUInt64() | (negative << 63), values);
            types = Vector512.ConditionalSelect(floats64, Vector512.Create(TapeType.Make(TapeType.Double, 0)), types);
        }

        // Each number takes two consecutive tape words: [type, value].
        Vector512<ulong> first = Avx512F.PermuteVar8x64x2(types, Vector512.Create(0UL, 8, 1, 9, 2, 10, 3, 11), values);
        Vector512<ulong> second = Avx512F.PermuteVar8x64x2(types, Vector512.Create(4UL, 12, 5, 13, 6, 14, 7, 15), values);
        int t0 = (int)at[0];
        if (at[7] - at[0] == 14)
        {
            // Consecutive numbers of an array.
            first.CopyTo(tape.AsSpan(t0, 8));
            second.CopyTo(tape.AsSpan(t0 + 8, 8));
        }
        else
        {
            first.GetLower().GetLower().CopyTo(tape.AsSpan(t0, 2));
            first.GetLower().GetUpper().CopyTo(tape.AsSpan((int)at[1], 2));
            first.GetUpper().GetLower().CopyTo(tape.AsSpan((int)at[2], 2));
            first.GetUpper().GetUpper().CopyTo(tape.AsSpan((int)at[3], 2));
            second.GetLower().GetLower().CopyTo(tape.AsSpan((int)at[4], 2));
            second.GetLower().GetUpper().CopyTo(tape.AsSpan((int)at[5], 2));
            second.GetUpper().GetLower().CopyTo(tape.AsSpan((int)at[6], 2));
            second.GetUpper().GetUpper().CopyTo(tape.AsSpan((int)at[7], 2));
        }
        return bad;
    }
}
