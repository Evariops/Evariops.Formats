using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SimdJson.Internal;

/// <summary>
/// <see cref="NumberBatch"/> for CPUs without AVX-512: the same three passes over the numbers recorded by
/// <see cref="TapeBuilder.BuildDeferred"/>, eight numbers at a time in 256-bit registers (AVX2 and FMA).
/// </summary>
/// <remarks>
/// <para>
/// The windows, their encoding and the checks are those of <see cref="NumberBatch"/>. What AVX-512 does in one
/// instruction takes a few here:
/// </para>
/// <list type="bullet">
/// <item>Masks: one <c>vpmovmskb</c> per class and register, then the masks of the eight numbers are gathered into the
/// 32-bit lanes of one register. Trailing zero counts are the exponent of the lowest set bit converted to float.</item>
/// <item>Digits of 32-byte windows: <c>vpshufb</c> stays within 128-bit lanes, so both halves of a window are
/// shuffled with the same indices and bit 4 of the index picks the result (<c>vpblendvb</c>).</item>
/// <item>Conversion: no 64-bit integer to double instruction (the two-part magic-number conversion, correctly
/// rounded), no 64-bit multiply (two <c>vpmuludq</c>), and the powers of ten are read from the tables lane by lane
/// (a gather needs a pointer).</item>
/// </list>
/// </remarks>
internal static class NumberBatchAvx2
{
    private const int Chunk = 64; // numbers per pass
    private const int Hysteresis = 2; // see StructurePass

    /// <summary>Whether the CPU has the instructions of the batch path.</summary>
    public static bool IsSupported => Avx2.IsSupported && Fma.IsSupported;

    /// <summary>Byte lane index within the register.</summary>
    private static readonly Vector256<byte> s_iota = Vector256.Create(
        (byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);

    /// <summary>j + 16 in byte j of each 128-bit lane: the 32-byte window formula, read in 16-byte windows.</summary>
    private static readonly Vector256<byte> s_iota16 = Vector256.Create(
        (byte)16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31);

    /// <summary>Byte 0 of each 32-bit lane in its four bytes.</summary>
    private static readonly Vector256<byte> s_byte0 = Vector256.Create(
        (byte)0, 0, 0, 0, 4, 4, 4, 4, 8, 8, 8, 8, 12, 12, 12, 12, 0, 0, 0, 0, 4, 4, 4, 4, 8, 8, 8, 8, 12, 12, 12, 12);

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
            if (!NumberBatch.ParseOne<TOffsets>(buf, (int)record[1], tape, (int)record[0]))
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
        Vector256<uint> split = Vector256.Create(0u, 2, 4, 6, 1, 3, 5, 7);
        while (n - k >= 8)
        {
            int count = Math.Min(Chunk, n - k) & ~7;
            for (int i = 0; i < count; i += 4)
            {
                Vector256<uint> pairs = Avx2.PermuteVar8x32(Vector256.Create(records.Slice(2 * (k + i), 8)), split);
                pairs.GetLower().CopyTo(positions.Slice(i, 4));
                pairs.GetUpper().CopyTo(offsets.Slice(i, 4));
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
    /// Pass 1 over the batches of a chunk: 16-byte windows while the numbers fit in them, 32-byte windows otherwise,
    /// with the hysteresis of <see cref="NumberBatch"/>. Returns <paramref name="fit"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StructurePass(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> offsets, Span<byte> digits, Span<uint> windows,
        Span<byte> redo, Span<byte> wide, int batches, int fit)
    {
        // Runs of batches of one window size, each in its own method: the JIT does not inline the large kernels into a
        // loop that calls both, and a call per batch costs about 10% of the pass.
        int b = 0;
        while (b < batches)
        {
            if (fit >= Hysteresis)
            {
                b = NarrowRun(buf, offsets, digits, windows, redo, wide, b, batches);
                if (b == batches)
                {
                    break;
                }
                fit = -1; // the batch that did not fit takes 32-byte windows and leaves fit at 0
            }
            b = WideRun(buf, offsets, digits, windows, redo, wide, b, batches, ref fit);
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
        for (int b = 0; b < batches; b++)
        {
            int i = b * 8;
            Vector256<uint> w = Vector256.Create(windows.Slice(i, 8));
            Vector256<int> fraction = (Vector256.Create(32u) - ((w >> 8) & Vector256.Create(0xFFu))).AsInt32(); // digits after the period
            Vector256<uint> negative = (w >> 16) & Vector256<uint>.One;
            Vector256<double> scaleLow = default, scaleHigh = default;
            if (fraction != Vector256<int>.Zero)
            {
                // 10^f = 10^(f mod 8) * 10^8 (f >= 8) * 10^8 (f >= 16): exact float factors, exact products up to 10^22.
                Vector256<float> units = Avx2.PermuteVar8x32(s_powers, fraction);
                Vector256<float> eights = Avx2.PermuteVar8x32(s_powers8, fraction >>> 3);
                Vector256<float> sixteens = Avx2.PermuteVar8x32(s_powers8, fraction >>> 4);
                scaleLow = Avx.ConvertToVector256Double(units.GetLower()) * Avx.ConvertToVector256Double(eights.GetLower())
                    * Avx.ConvertToVector256Double(sixteens.GetLower());
                scaleHigh = Avx.ConvertToVector256Double(units.GetUpper()) * Avx.ConvertToVector256Double(eights.GetUpper())
                    * Avx.ConvertToVector256Double(sixteens.GetUpper());
            }
            uint bad = redo[b]
                | Convert<TOffsets>(mantissas.Slice(i, 4), fraction.GetLower(), negative.GetLower(), scaleLow, positions.Slice(i, 4), offsets.Slice(i, 4), tape)
                | (Convert<TOffsets>(mantissas.Slice(i + 4, 4), fraction.GetUpper(), negative.GetUpper(), scaleHigh, positions.Slice(i + 4, 4), offsets.Slice(i + 4, 4), tape) << 4);
            while (bad != 0)
            {
                int lane = BitOperations.TrailingZeroCount(bad);
                if (!NumberBatch.ParseOne<TOffsets>(buf, (int)offsets[i + lane], tape, (int)positions[i + lane]))
                {
                    return false;
                }
                bad &= bad - 1;
            }
        }
        return true;
    }

    /// <summary>Trailing zero count of each lane, 0 to 31 (129 for 0): the exponent of its lowest set bit as a float.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> TrailingZeroCount(Vector256<int> x)
    {
        Vector256<float> lowest = Avx.ConvertToVector256Single(x & (Vector256<int>.Zero - x));
        return (Vector256.ShiftRightLogical(lowest.AsInt32(), 23) - Vector256.Create(127)) & Vector256.Create(0xFF);
    }

    /// <summary>
    /// Masks of a register (one bit per byte): non-digits; periods, plus the zeros among the bytes selected by
    /// <paramref name="first"/>; structurals and whitespace.
    /// </summary>
    /// <remarks>
    /// <paramref name="first"/> selects the first two bytes of each number: the zeros only matter there (a leading zero
    /// is the first digit, after the sign if any), and a period there either follows a digit (byte 1, where a zero would
    /// be a digit, not the end of the integer part) or makes the number invalid anyway ("-.5"). One mask less to move
    /// out of the vector registers.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Classify(Vector256<byte> z, Vector256<byte> first, out uint nonDigit, out uint dot, out uint end)
    {
        // Structural or whitespace, as in stage 1: pshufb on the low nibble, then a comparison with the input.
        Vector256<byte> wsTable = Vector256.Create(
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100,
            (byte)' ', 100, 100, 100, 17, 100, 113, 2, 100, (byte)'\t', (byte)'\n', 112, 100, (byte)'\r', 100, 100);
        Vector256<byte> opTable = Vector256.Create(
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0,
            (byte)0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)':', (byte)'{', (byte)',', (byte)'}', 0, 0);

        // '0'..'9' + 0x50 is 0x80..0x89, the ten smallest signed bytes.
        nonDigit = Avx2.CompareGreaterThan((z + Vector256.Create((byte)0x50)).AsSByte(), Vector256.Create((sbyte)-119)).ExtractMostSignificantBits();
        dot = (Vector256.Equals(z, Vector256.Create((byte)'.')) | (Vector256.Equals(z, Vector256.Create((byte)'0')) & first)).ExtractMostSignificantBits();
        end = (Vector256.Equals(z, Avx2.Shuffle(wsTable, z))
            | Vector256.Equals(z | Vector256.Create((byte)0x20), Avx2.Shuffle(opTable, z))).ExtractMostSignificantBits();
    }

    /// <summary>The first two bytes of a 32-byte window.</summary>
    private static readonly Vector256<byte> s_first32 = Vector256.Create(0xFFFFUL, 0, 0, 0).AsByte();

    /// <summary>The first two bytes of each 16-byte window.</summary>
    private static readonly Vector256<byte> s_first16 = Vector256.Create(0xFFFFUL, 0, 0xFFFFUL, 0).AsByte();

    /// <summary>Loads a 32-byte window, stores its digits (minus '0', saturated) and returns its masks.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Window(ReadOnlySpan<byte> buf, uint offset, Span<byte> digits, out uint nonDigit, out uint dot, out uint end)
    {
        Vector256<byte> z = Vector256.Create(buf.Slice((int)offset, 32));
        Classify(z, s_first32, out nonDigit, out dot, out end);
        Avx2.SubtractSaturate(z, Vector256.Create((byte)'0')).CopyTo(digits);
    }

    /// <summary>
    /// Pass 1 with 32-byte windows, from batch <paramref name="b"/> on: structure of eight numbers at a time; stores
    /// their digits and windows, and the lanes to redo. Stops when <paramref name="fit"/> batches in a row fitted in
    /// 16 bytes; returns the next batch.
    /// </summary>
    /// <remarks>The kernels have too many locals to be inlined: each runs its own loop.</remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WideRun(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> offsets, Span<byte> digitSpan, Span<uint> windowSpan,
        Span<byte> redo, Span<byte> wide, int b, int batches, ref int fit)
    {
        int f = fit;
        for (; b < batches && f < Hysteresis; b++)
        {
            ReadOnlySpan<uint> off = offsets.Slice(b * 8, 8);
            Span<byte> digits = digitSpan.Slice(b * 256, 256);
            Span<uint> windows = windowSpan.Slice(b * 8, 8);
            uint last = off[7]; // one bounds check for the eight offsets
            Window(buf, off[0], digits, out uint d0, out uint p0, out uint t0);
            Window(buf, off[1], digits.Slice(32), out uint d1, out uint p1, out uint t1);
            Window(buf, off[2], digits.Slice(64), out uint d2, out uint p2, out uint t2);
            Window(buf, off[3], digits.Slice(96), out uint d3, out uint p3, out uint t3);
            Window(buf, off[4], digits.Slice(128), out uint d4, out uint p4, out uint t4);
            Window(buf, off[5], digits.Slice(160), out uint d5, out uint p5, out uint t5);
            Window(buf, off[6], digits.Slice(192), out uint d6, out uint p6, out uint t6);
            Window(buf, last, digits.Slice(224), out uint d7, out uint p7, out uint t7);

            // One number per 32-bit lane; byte 31 never extends a number. The counts are small: signed comparisons.
            Vector256<int> one = Vector256<int>.One;
            Vector256<int> nonDigit = Vector256.Create(d0, d1, d2, d3, d4, d5, d6, d7).AsInt32() | Vector256.Create(int.MinValue);
            Vector256<int> dots = Vector256.Create(p0, p1, p2, p3, p4, p5, p6, p7).AsInt32(); // and leading zeros
            Vector256<int> ends = Vector256.Create(t0, t1, t2, t3, t4, t5, t6, t7).AsInt32();

            Vector256<int> sign = nonDigit & one;
            Vector256<int> intEnd = TrailingZeroCount(nonDigit & ~one);
            Vector256<int> isFloat = Avx2.ShiftRightLogicalVariable(dots, intEnd.AsUInt32()) & one;
            Vector256<int> fracEnd = TrailingZeroCount(nonDigit & Avx2.ShiftLeftLogicalVariable(~one, intEnd.AsUInt32()));
            Vector256<int> floats = Vector256.Equals(isFloat, one);
            Vector256<int> end = Vector256.ConditionalSelect(floats, fracEnd, intEnd);
            Vector256<int> fraction = (fracEnd - intEnd - one) & floats;
            Vector256<int> intDigits = intEnd - sign;
            Vector256<int> bad = Vector256.GreaterThan(end, Vector256.Create(30))
                | Vector256.GreaterThan(intDigits + fraction, Vector256.Create(18))
                | Vector256.Equals(intDigits, Vector256<int>.Zero)
                | (floats & Vector256.Equals(fraction, Vector256<int>.Zero))
                | (Vector256.GreaterThan(intDigits, one) & Vector256.Equals(Avx2.ShiftRightLogicalVariable(dots, sign.AsUInt32()) & one, one))
                | Vector256.Equals(Avx2.ShiftRightLogicalVariable(ends, end.AsUInt32()) & one, Vector256<int>.Zero);

            // Lane j of the aligned digits reads byte j + e - 33, where e = end + 1 for integers and end for floats,
            // plus one from lane 32 - fraction on (after the period); negative indices read zeros.
            (((end - isFloat - Vector256.Create(32)) & Vector256.Create(0xFF)) | ((Vector256.Create(32) - fraction) << 8) | (sign << 16)).AsUInt32().CopyTo(windows);
            redo[b] = (byte)bad.AsUInt32().ExtractMostSignificantBits();
            wide[b] = 1;
            // Every number ends within 16 bytes: one more batch towards 16-byte windows.
            f = Vector256.LessThanOrEqual(end, Vector256.Create(15)).ExtractMostSignificantBits() == 0xFF ? f + 1 : 0;
        }
        fit = f;
        return b;
    }

    /// <summary>Two 16-byte windows in one register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<byte> Load2(ReadOnlySpan<byte> buf, uint a, uint b)
        => Vector256.Create(Vector128.Create(buf.Slice((int)a, 16)), Vector128.Create(buf.Slice((int)b, 16)));

    /// <summary>The 16-bit masks of eight numbers (two per 32-bit mask), one per 32-bit lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Widen(uint a, uint b, uint c, uint d)
        => Avx2.ConvertToVector256Int32(Vector128.Create(a, b, c, d).AsUInt16());

    /// <summary>
    /// Pass 1 with 16-byte windows (two per register: number 2r in the low 128-bit lane of register r, 2r + 1 in the
    /// high one), from batch <paramref name="b"/> on: same structure and same window encoding as
    /// <see cref="WideRun"/>. Stops at the first batch with a number that may not end within 16 bytes, and returns it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int NarrowRun(ReadOnlySpan<byte> buf, ReadOnlySpan<uint> offsets, Span<byte> digitSpan, Span<uint> windowSpan,
        Span<byte> redo, Span<byte> wide, int b, int batches)
    {
        for (; b < batches; b++)
        {
            ReadOnlySpan<uint> off = offsets.Slice(b * 8, 8);
            Span<byte> digits = digitSpan.Slice(b * 256, 128);
            Span<uint> windows = windowSpan.Slice(b * 8, 8);
            uint last = off[7]; // one bounds check for the eight offsets
            Vector256<byte> z0 = Load2(buf, off[0], off[1]);
            Vector256<byte> z1 = Load2(buf, off[2], off[3]);
            Vector256<byte> z2 = Load2(buf, off[4], off[5]);
            Vector256<byte> z3 = Load2(buf, off[6], last);
            Classify(z0, s_first16, out uint d0, out uint p0, out uint t0);
            Classify(z1, s_first16, out uint d1, out uint p1, out uint t1);
            Classify(z2, s_first16, out uint d2, out uint p2, out uint t2);
            Classify(z3, s_first16, out uint d3, out uint p3, out uint t3);
            Vector256<byte> c0 = Vector256.Create((byte)'0');
            Avx2.SubtractSaturate(z0, c0).CopyTo(digits);
            Avx2.SubtractSaturate(z1, c0).CopyTo(digits.Slice(32));
            Avx2.SubtractSaturate(z2, c0).CopyTo(digits.Slice(64));
            Avx2.SubtractSaturate(z3, c0).CopyTo(digits.Slice(96));

            // Byte 15 never extends a number here.
            Vector256<int> one = Vector256<int>.One;
            Vector256<int> nonDigit = Widen(d0, d1, d2, d3) | Vector256.Create(0x8000);
            Vector256<int> dots = Widen(p0, p1, p2, p3); // and leading zeros
            Vector256<int> ends = Widen(t0, t1, t2, t3);

            Vector256<int> sign = nonDigit & one;
            Vector256<int> intEnd = TrailingZeroCount(nonDigit & ~one);
            Vector256<int> isFloat = Avx2.ShiftRightLogicalVariable(dots, intEnd.AsUInt32()) & one;
            Vector256<int> fracEnd = TrailingZeroCount(nonDigit & Avx2.ShiftLeftLogicalVariable(~one, intEnd.AsUInt32()));
            Vector256<int> floats = Vector256.Equals(isFloat, one);
            Vector256<int> end = Vector256.ConditionalSelect(floats, fracEnd, intEnd);
            Vector256<int> fraction = (fracEnd - intEnd - one) & floats;
            Vector256<int> intDigits = intEnd - sign;
            Vector256<int> bad = Vector256.Equals(intDigits, Vector256<int>.Zero)
                | (floats & Vector256.Equals(fraction, Vector256<int>.Zero))
                | (Vector256.GreaterThan(intDigits, one) & Vector256.Equals(Avx2.ShiftRightLogicalVariable(dots, sign.AsUInt32()) & one, one))
                | Vector256.Equals(Avx2.ShiftRightLogicalVariable(ends, end.AsUInt32()) & one, Vector256<int>.Zero);
            Vector256<int> tooLong = bad & Vector256.GreaterThan(end, Vector256.Create(14));

            (((end - isFloat - Vector256.Create(32)) & Vector256.Create(0xFF)) | ((Vector256.Create(32) - fraction) << 8) | (sign << 16)).AsUInt32().CopyTo(windows);
            if (tooLong != Vector256<int>.Zero)
            {
                break;
            }
            redo[b] = (byte)bad.AsUInt32().ExtractMostSignificantBits();
            wide[b] = 0;
        }
        return b;
    }

    /// <summary>Pass 2 with 16-byte windows: mantissas of eight numbers of at most 15 digits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Digits16(ReadOnlySpan<byte> digits, ReadOnlySpan<uint> windowSpan, Span<ulong> mantissas)
    {
        // The window words of numbers 0, 2, 4, 6 in the low lane and of 1, 3, 5, 7 in the high one: word r of each lane
        // belongs to the number in that lane of register r.
        Vector256<byte> windows = Avx2.PermuteVar8x32(Vector256.Create(windowSpan), Vector256.Create(0u, 2, 4, 6, 1, 3, 5, 7)).AsByte();
        Vector256<int> q0 = Quads16(Vector256.Create(digits.Slice(0, 32)), windows, 0);
        Vector256<int> q1 = Quads16(Vector256.Create(digits.Slice(32, 32)), windows, 4);
        Vector256<int> q2 = Quads16(Vector256.Create(digits.Slice(64, 32)), windows, 8);
        Vector256<int> q3 = Quads16(Vector256.Create(digits.Slice(96, 32)), windows, 12);
        // Numbers [0, 2, 1, 3] and [4, 6, 5, 7].
        Avx2.Permute4x64(Eights(q0, q1), 0b11_01_10_00).CopyTo(mantissas);
        Avx2.Permute4x64(Eights(q2, q3), 0b11_01_10_00).CopyTo(mantissas.Slice(4));
    }

    /// <summary>
    /// Right-aligns the digits of two 16-byte windows within their 128-bit lanes (vpshufb: negative indices give
    /// zeros) and sums them by groups of four: four 32-bit lanes per number.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Quads16(Vector256<byte> digits, Vector256<byte> windows, byte word)
    {
        Vector256<byte> start = Avx2.Shuffle(windows, Vector256.Create(word));
        Vector256<byte> threshold = Avx2.Shuffle(windows, Vector256.Create((byte)(word + 1)));
        // index = iota + start, plus one from the threshold on: iota + 1 + start, minus one below it.
        Vector256<byte> index = s_iota16 + Vector256<byte>.One + start + Avx2.CompareGreaterThan(threshold.AsSByte(), s_iota16.AsSByte()).AsByte();
        return SumQuads(Avx2.Shuffle(digits, index));
    }

    /// <summary>Pass 2: mantissas of eight numbers in 32-byte windows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Digits(ReadOnlySpan<byte> digits, ReadOnlySpan<uint> windowSpan, Span<ulong> mantissas)
    {
        // Start and threshold of each number in the four bytes of its 32-bit lane.
        Vector256<byte> windows = Vector256.Create(windowSpan).AsByte();
        Vector256<uint> starts = Avx2.Shuffle(windows, s_byte0).AsUInt32();
        Vector256<uint> thresholds = Avx2.Shuffle(windows, s_byte0 + Vector256<byte>.One).AsUInt32();
        Vector256<int> q0 = Quads(Vector256.Create(digits.Slice(0, 32)), starts, thresholds, 0);
        Vector256<int> q1 = Quads(Vector256.Create(digits.Slice(32, 32)), starts, thresholds, 1);
        Vector256<int> q2 = Quads(Vector256.Create(digits.Slice(64, 32)), starts, thresholds, 2);
        Vector256<int> q3 = Quads(Vector256.Create(digits.Slice(96, 32)), starts, thresholds, 3);
        Vector256<int> q4 = Quads(Vector256.Create(digits.Slice(128, 32)), starts, thresholds, 4);
        Vector256<int> q5 = Quads(Vector256.Create(digits.Slice(160, 32)), starts, thresholds, 5);
        Vector256<int> q6 = Quads(Vector256.Create(digits.Slice(192, 32)), starts, thresholds, 6);
        Vector256<int> q7 = Quads(Vector256.Create(digits.Slice(224, 32)), starts, thresholds, 7);
        Mantissa(Eights(q0, q1), Eights(q2, q3)).CopyTo(mantissas);
        Mantissa(Eights(q4, q5), Eights(q6, q7)).CopyTo(mantissas.Slice(4));
    }

    /// <summary>
    /// Right-aligns the mantissa digits of a 32-byte window and sums them by groups of four: the low 128-bit lane holds
    /// digits 0 to 15 of the 32 aligned ones, the high lane digits 16 to 31.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Quads(Vector256<byte> digits, Vector256<uint> starts, Vector256<uint> thresholds, uint lane)
    {
        Vector256<uint> select = Vector256.Create(lane);
        Vector256<byte> start = Avx2.PermuteVar8x32(starts, select).AsByte();
        Vector256<byte> threshold = Avx2.PermuteVar8x32(thresholds, select).AsByte();
        Vector256<byte> index = s_iota + Vector256<byte>.One + start + Avx2.CompareGreaterThan(threshold.AsSByte(), s_iota.AsSByte()).AsByte();
        // vpshufb stays within 128-bit lanes: both halves of the window, shuffled with the same indices; bit 4 of the
        // index (moved to bit 7) picks one.
        Vector256<byte> low = Avx2.Permute4x64(digits.AsUInt64(), 0b01_00_01_00).AsByte();
        Vector256<byte> high = Avx2.Permute4x64(digits.AsUInt64(), 0b11_10_11_10).AsByte();
        Vector256<byte> aligned = Avx2.BlendVariable(Avx2.Shuffle(low, index), Avx2.Shuffle(high, index), Avx2.ShiftLeftLogical(index.AsUInt16(), 3).AsByte());
        return SumQuads(aligned);
    }

    /// <summary>Sums 32 digits by groups of four (pmaddubsw, pmaddwd).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> SumQuads(Vector256<byte> aligned)
    {
        Vector256<short> pairs = Avx2.MultiplyAddAdjacent(aligned, Vector256.Create(
            10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, (sbyte)1));
        return Avx2.MultiplyAddAdjacent(pairs, Vector256.Create(100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, 1, 100, (short)1));
    }

    /// <summary>
    /// Groups of 16 digits from the quads of two registers a and b: the 64-bit lanes [a low, b low, a high, b high],
    /// where low and high are the 128-bit lanes of each register.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Eights(Vector256<int> a, Vector256<int> b)
    {
        Vector256<ushort> packed = Avx2.PackUnsignedSaturate(a, b);
        Vector256<uint> eights = Avx2.MultiplyAddAdjacent(packed.AsInt16(), Vector256.Create(
            10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, 1, 10000, (short)1)).AsUInt32();
        // [e0 e1] -> e0 * 10^8 + e1.
        return Avx2.Multiply(eights, Vector256.Create(100000000u)) + (eights.AsUInt64() >> 32);
    }

    /// <summary>
    /// Mantissas of four numbers in 32-byte windows from <see cref="Eights"/> of numbers 0 and 1 and of numbers 2 and 3:
    /// high * 10^16 + low.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Mantissa(Vector256<ulong> first, Vector256<ulong> second)
    {
        Vector256<uint> high = Avx2.Permute2x128(first, second, 0x20).AsUInt32();
        Vector256<ulong> low = Avx2.Permute2x128(first, second, 0x31);
        // high < 100 (at most 18 digits): two 32 x 32-bit products.
        const ulong E16 = 10000000000000000;
        return Avx2.Multiply(high, Vector256.Create((uint)(E16 & 0xFFFFFFFF)))
            + (Avx2.Multiply(high, Vector256.Create((uint)(E16 >> 32))) << 32)
            + low;
    }

    /// <summary>Unsigned 64-bit integers to double, correctly rounded.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> ToDouble(Vector256<ulong> x)
    {
        // 2^84 + high * 2^32 and 2^52 + low are exact doubles: (2^84 + high * 2^32) - (2^84 + 2^52) is exact, and
        // adding 2^52 + low rounds once.
        Vector256<double> high = ((x >> 32) | Vector256.Create(0x4530000000000000UL)).AsDouble() - Vector256.Create(0x4530000000100000UL).AsDouble();
        Vector256<double> low = Avx2.Blend(x.AsUInt32(), Vector256.Create(0x4330000000000000UL).AsUInt32(), 0b1010_1010).AsDouble();
        return high + low;
    }

    /// <summary>10^0 to 10^7: exact floats.</summary>
    private static readonly Vector256<float> s_powers = Vector256.Create(1f, 1e1f, 1e2f, 1e3f, 1e4f, 1e5f, 1e6f, 1e7f);

    /// <summary>1, then 10^8 (an exact float).</summary>
    private static readonly Vector256<float> s_powers8 = Vector256.Create(1f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f);

    /// <summary>
    /// Pass 3: type and value words of four numbers, written to the tape; returns the lanes to redo.
    /// <paramref name="scale"/> is 10^<paramref name="fraction"/> where the numbers are floats.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Convert<TOffsets>(ReadOnlySpan<ulong> mantissaSpan, Vector128<int> fraction, Vector128<uint> negative32, Vector256<double> scale,
        ReadOnlySpan<uint> at, ReadOnlySpan<uint> offsetSpan, ulong[] tape)
        where TOffsets : struct, INumberOffsets
    {
        Vector256<ulong> mantissa = Vector256.Create(mantissaSpan);
        Vector256<ulong> negative = Avx2.ConvertToVector256Int64(negative32).AsUInt64();
        Vector256<ulong> values = (mantissa ^ (Vector256<ulong>.Zero - negative)) + negative;
        Vector256<ulong> types = Vector256.Create(TapeType.Make(TapeType.Int64, 0));
        Vector128<int> floats32 = ~Vector128.Equals(fraction, Vector128<int>.Zero);
        uint bad = 0;
        if (floats32 != Vector128<int>.Zero)
        {
            Vector256<ulong> floats = Avx2.ConvertToVector256Int64(floats32).AsUInt64(); // sign extension
            // 10^fraction is exact up to 10^22; beyond, the scalar parser.
            bad = Vector128.GreaterThan(fraction, Vector128.Create(22)).ExtractMostSignificantBits();
            Vector256<ulong> big = floats & Vector256.GreaterThan(mantissa.AsInt64(), Vector256.Create(9007199254740991L)).AsUInt64();
            Vector256<double> bits;
            if (big == Vector256<ulong>.Zero)
            {
                // Clinger: the mantissa and 10^fraction are exact doubles, so one division rounds correctly.
                bits = ToDouble(mantissa) / scale;
            }
            else
            {
                // As in NumberBatch: m = mh + ml, q = mh / 10^f, the exact remainder (one FMA), a correction of a few
                // ulps, and Fast2Sum to send the values next to a rounding boundary to the scalar parser. The correction
                // is divided rather than multiplied by a table inverse: no lane-by-lane table reads.
                Vector256<ulong> low = big & Vector256.Create(127UL);
                Vector256<double> mh = ToDouble(Vector256.AndNot(mantissa, low));
                Vector256<double> ml = ((mantissa & low) | Vector256.Create(0x4330000000000000UL)).AsDouble() - Vector256.Create(4503599627370496.0);
                Vector256<double> q = mh / scale;
                Vector256<double> correction = (Fma.MultiplyAddNegated(q, scale, mh) + ml) / scale;
                Vector256<double> s = q + correction;
                Vector256<double> error = correction - (s - q);
                Vector256<ulong> exponent = s.AsUInt64() & Vector256.Create(0x7FF0000000000000UL);
                Vector256<double> halfUlp = (exponent - Vector256.Create(53UL << 52)).AsDouble();
                Vector256<double> tolerance = (exponent - Vector256.Create(93UL << 52)).AsDouble();
                // A power of 2 has a closer neighbour below: also the scalar parser.
                Vector256<ulong> unsure = Vector256.LessThanOrEqual(halfUlp - Vector256.Abs(error), tolerance).AsUInt64()
                    | Vector256.Equals(s.AsUInt64() & Vector256.Create(0xFFFFFFFFFFFFFUL), Vector256<ulong>.Zero);
                bad |= (uint)(big & unsure).ExtractMostSignificantBits();
                bits = Vector256.ConditionalSelect(big.AsDouble(), s, q);
            }
            values = Vector256.ConditionalSelect(floats, bits.AsUInt64() | (negative << 63), values);
            types = Vector256.ConditionalSelect(floats, Vector256.Create(TapeType.Make(TapeType.Double, 0)), types);
        }
        if (TOffsets.Keep)
        {
            // The type words carry the input offset of each number's text (see TapeType).
            types |= Avx2.ConvertToVector256Int64(Vector128.Create(offsetSpan)).AsUInt64();
        }

        // Each number takes two consecutive tape words: [type, value].
        Vector256<ulong> even = Avx2.UnpackLow(types, values); // numbers 0 and 2
        Vector256<ulong> odd = Avx2.UnpackHigh(types, values); // numbers 1 and 3
        int t0 = (int)at[0];
        if (at[3] - at[0] == 6)
        {
            // Consecutive numbers of an array.
            Avx2.Permute2x128(even, odd, 0x20).CopyTo(tape.AsSpan(t0, 4));
            Avx2.Permute2x128(even, odd, 0x31).CopyTo(tape.AsSpan(t0 + 4, 4));
        }
        else
        {
            even.GetLower().CopyTo(tape.AsSpan(t0, 2));
            odd.GetLower().CopyTo(tape.AsSpan((int)at[1], 2));
            even.GetUpper().CopyTo(tape.AsSpan((int)at[2], 2));
            odd.GetUpper().CopyTo(tape.AsSpan((int)at[3], 2));
        }
        return bad;
    }
}
