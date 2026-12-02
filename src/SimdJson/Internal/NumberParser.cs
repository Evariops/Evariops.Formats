using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SimdJson.Internal;

/// <summary>
/// JSON number parsing (port of simdjson's numberparsing): integers to int64/uint64, floats with the
/// Clinger fast path then the Eisel-Lemire algorithm, exact fallback for numbers with more than 19 digits.
/// </summary>
internal static unsafe partial class NumberParser
{
    private static ReadOnlySpan<double> PowerOfTen =>
    [
        1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
        1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
    ];

    /// <summary>
    /// Parses the number at <paramref name="src"/> and writes two tape words to <paramref name="tape"/>.
    /// The caller guarantees that a byte that cannot belong to a number exists before <paramref name="end"/>.
    /// </summary>
    /// <returns><see cref="SimdJsonError.None"/> or <see cref="SimdJsonError.NumberError"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static SimdJsonError Parse(byte* src, byte* end, ulong* tape)
    {
        byte* p = src;
        bool negative = *p == (byte)'-';
        if (negative)
        {
            p++;
        }

        byte* startDigits = p;
        ulong i = 0;
        p = ParseDigitRun(p, end, ref i);

        long digitCount = p - startDigits;
        if (digitCount == 0 || (*startDigits == (byte)'0' && digitCount > 1))
        {
            return SimdJsonError.NumberError;
        }

        long exponent = 0;
        bool isFloat = false;
        if (*p == (byte)'.')
        {
            isFloat = true;
            p++;
            byte* firstAfterPeriod = p;
            p = ParseDigitRun(p, end, ref i);
            exponent = firstAfterPeriod - p;
            if (exponent == 0)
            {
                return SimdJsonError.NumberError;
            }
            digitCount = p - startDigits;
        }

        if ((*p | 0x20) == (byte)'e')
        {
            isFloat = true;
            p++;
            bool negativeExponent = *p == (byte)'-';
            if (negativeExponent || *p == (byte)'+')
            {
                p++;
            }
            byte* startExponent = p;
            long expNumber = 0;
            uint digit;
            while ((digit = (uint)(*p - (byte)'0')) <= 9)
            {
                expNumber = 10 * expNumber + digit;
                p++;
            }
            if (p == startExponent)
            {
                return SimdJsonError.NumberError;
            }
            if (p > startExponent + 18)
            {
                // Possible overflow: skip leading zeros, then saturate.
                while (*startExponent == (byte)'0')
                {
                    startExponent++;
                }
                if (p > startExponent + 18)
                {
                    expNumber = 999999999999999999;
                }
            }
            exponent += negativeExponent ? -expNumber : expNumber;
        }

        if (!CharTables.IsStructuralOrWhitespace(*p))
        {
            return SimdJsonError.NumberError;
        }

        if (isFloat)
        {
            return WriteFloat(src, p, negative, i, startDigits, digitCount, exponent, tape);
        }

        // Integers. The longest negative int64 has 19 digits, the longest uint64 has 20.
        long longestDigitCount = negative ? 19 : 20;
        if (digitCount >= longestDigitCount)
        {
            if (digitCount > longestDigitCount)
            {
                return WriteSlow(src, p, tape);
            }
            if (negative)
            {
                if (i > (ulong)long.MaxValue + 1)
                {
                    return WriteSlow(src, p, tape);
                }
            }
            else if (*startDigits != (byte)'1' || i <= (ulong)long.MaxValue)
            {
                // A 20-digit number that overflowed while accumulating.
                return WriteSlow(src, p, tape);
            }
        }

        if (negative)
        {
            tape[0] = TapeType.Make(TapeType.Int64, 0);
            tape[1] = 0 - i;
        }
        else if (i > long.MaxValue)
        {
            tape[0] = TapeType.Make(TapeType.UInt64, 0);
            tape[1] = i;
        }
        else
        {
            tape[0] = TapeType.Make(TapeType.Int64, 0);
            tape[1] = i;
        }
        return SimdJsonError.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static SimdJsonError WriteFloat(byte* src, byte* end, bool negative, ulong i, byte* startDigits, long digitCount, long exponent, ulong* tape)
    {
        // More than 19 significant digits: the mantissa may have overflowed.
        if (digitCount > 19 && SignificantDigits(startDigits, digitCount) > 19)
        {
            return WriteSlow(src, end, tape);
        }

        if (exponent < SmallestPower || exponent > LargestPower)
        {
            if (exponent < SmallestPower || i == 0)
            {
                tape[0] = TapeType.Make(TapeType.Double, 0);
                tape[1] = BitConverter.DoubleToUInt64Bits(negative ? -0.0 : 0.0);
                return SimdJsonError.None;
            }
            return SimdJsonError.NumberError; // infinite
        }

        double d = ComputeFloat64(exponent, i, negative);
        if (double.IsNaN(d))
        {
            return WriteSlow(src, end, tape);
        }

        tape[0] = TapeType.Make(TapeType.Double, 0);
        tape[1] = BitConverter.DoubleToUInt64Bits(d);
        return SimdJsonError.None;
    }

    private static ReadOnlySpan<ulong> PowerOfTenU64 =>
    [
        1UL, 10UL, 100UL, 1000UL, 10000UL, 100000UL, 1000000UL, 10000000UL, 100000000UL, 1000000000UL,
        10000000000UL, 100000000000UL, 1000000000000UL, 10000000000000UL, 100000000000000UL,
        1000000000000000UL, 10000000000000000UL,
    ];

    /// <summary>
    /// Accumulates the run of decimal digits at <paramref name="p"/> into <paramref name="value"/>
    /// (value = value * 10^n + digits, wrapping; callers detect overflow from the digit count).
    /// Returns the pointer to the first non-digit byte.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte* ParseDigitRun(byte* p, byte* end, ref ulong value)
    {
        if (Sse41.IsSupported && end - p >= 16)
        {
            // Branch-free: up to 16 digits with one vector sequence. The digit count varies from number to
            // number, so a per-digit loop mispredicts its exit; this keeps consecutive numbers overlapping.
            Vector128<byte> digits = Vector128.Load(p) - Vector128.Create((byte)'0');
            uint isDigit = Vector128.LessThan(digits, Vector128.Create((byte)10)).ExtractMostSignificantBits();
            int n = BitOperations.TrailingZeroCount(~isDigit); // 0..16

            // Right-align the n digits; lanes with a negative index (high bit set) are zeroed by pshufb.
            Vector128<byte> shuffle = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15)
                - Vector128.Create((byte)(16 - n));
            Vector128<byte> aligned = Ssse3.Shuffle(digits, shuffle);
            Vector128<short> pairs = Ssse3.MultiplyAddAdjacent(aligned, Vector128.Create((sbyte)10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1, 10, 1));
            Vector128<int> quads = Sse2.MultiplyAddAdjacent(pairs, Vector128.Create((short)100, 1, 100, 1, 100, 1, 100, 1));
            Vector128<ushort> packed = Sse41.PackUnsignedSaturate(quads, quads);
            Vector128<uint> eights = Sse2.MultiplyAddAdjacent(packed.AsInt16(), Vector128.Create((short)10000, 1, 10000, 1, 10000, 1, 10000, 1)).AsUInt32();
            ulong run = (ulong)eights.ToScalar() * 100000000 + eights.GetElement(1);

            value = value * Unsafe.Add(ref MemoryMarshal.GetReference(PowerOfTenU64), n) + run;
            p += n;
            if (n < 16)
            {
                return p;
            }
        }

        while (end - p >= 8 && IsMadeOfEightDigits(p))
        {
            value = value * 100000000 + ParseEightDigits(p);
            p += 8;
        }
        uint digit;
        while ((digit = (uint)(*p - (byte)'0')) <= 9)
        {
            value = 10 * value + digit;
            p++;
        }
        return p;
    }

    private static long SignificantDigits(byte* startDigits, long digitCount)
    {
        byte* start = startDigits;
        while (*start == (byte)'0' || *start == (byte)'.')
        {
            start++;
        }
        return digitCount - (start - startDigits);
    }

    /// <summary>Rare path (more than 19 digits, integers beyond 64 bits): exact parse with the BCL.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SimdJsonError WriteSlow(byte* src, byte* end, ulong* tape)
    {
        var text = new ReadOnlySpan<byte>(src, (int)(end - src));
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || !double.IsFinite(d))
        {
            return SimdJsonError.NumberError;
        }
        tape[0] = TapeType.Make(TapeType.Double, 0);
        tape[1] = BitConverter.DoubleToUInt64Bits(d);
        return SimdJsonError.None;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMadeOfEightDigits(byte* p)
    {
        ulong val = Unsafe.ReadUnaligned<ulong>(p);
        if (!BitConverter.IsLittleEndian)
        {
            val = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(val);
        }
        return ((val & 0xF0F0F0F0F0F0F0F0UL) | (((val + 0x0606060606060606UL) & 0xF0F0F0F0F0F0F0F0UL) >> 4)) == 0x3333333333333333UL;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ParseEightDigits(byte* p)
    {
        ulong val = Unsafe.ReadUnaligned<ulong>(p);
        if (!BitConverter.IsLittleEndian)
        {
            val = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(val);
        }
        val = (val & 0x0F0F0F0F0F0F0F0FUL) * 2561 >> 8;
        val = (val & 0x00FF00FF00FF00FFUL) * 6553601 >> 16;
        return (uint)((val & 0x0000FFFF0000FFFFUL) * 42949672960001UL >> 32);
    }

    /// <summary>Computes i * 10^power rounded to nearest (Clinger fast path, then Eisel-Lemire).</summary>
    /// <returns>The value, or NaN when it is out of range (the caller falls back to the exact slow path).</returns>
    internal static double ComputeFloat64(long power, ulong i, bool negative)
    {
        if (-22 <= power && power <= 22 && i <= 9007199254740991UL)
        {
            // i and 10^|power| are exact doubles, so a single IEEE operation gives the correctly rounded result.
            ref double powers = ref MemoryMarshal.GetReference(PowerOfTen);
            double d = i;
            d = power < 0 ? d / Unsafe.Add(ref powers, (nint)(-power)) : d * Unsafe.Add(ref powers, (nint)power);
            return negative ? -d : d;
        }

        if (i == 0)
        {
            return negative ? -0.0 : 0.0;
        }

        // floor(log2(5^power)) + power + 1024 + 63, valid for power in (-400, 350).
        long exponent = (((152170 + 65536) * power) >> 16) + 1024 + 63;

        int lz = BitOperations.LeadingZeroCount(i);
        i <<= lz;

        // The caller guarantees SmallestPower <= power <= LargestPower.
        ref ulong table = ref Unsafe.Add(ref MemoryMarshal.GetReference(PowerOfFive128), (nint)(2 * (power - SmallestPower)));
        ulong firstHigh = Math.BigMul(i, table, out ulong firstLow);

        if ((firstHigh & 0x1FF) == 0x1FF)
        {
            // Not enough exact bits: refine with the next 64 bits of 5^power (Mushtak & Lemire: always sufficient).
            ulong secondHigh = Math.BigMul(i, Unsafe.Add(ref table, 1), out _);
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
                return negative ? -0.0 : 0.0;
            }
            mantissa >>= (int)(-realExponent + 1);
            mantissa += mantissa & 1;
            mantissa >>= 1;
            realExponent = mantissa < (1UL << 52) ? 0 : 1;
            return ToDouble(mantissa, realExponent, negative);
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
            return double.NaN;
        }

        return ToDouble(mantissa, realExponent, negative);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double ToDouble(ulong mantissa, long realExponent, bool negative)
    {
        mantissa &= ~(1UL << 52);
        mantissa |= (ulong)realExponent << 52;
        mantissa |= (negative ? 1UL : 0UL) << 63;
        return BitConverter.UInt64BitsToDouble(mantissa);
    }
}
