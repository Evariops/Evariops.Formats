using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Writes a finite double in the shortest form that parses back to it, byte for byte as <c>double.TryFormat</c> (and so
/// System.Text.Json) writes it, about three times as fast.
/// </summary>
/// <remarks>
/// <para>
/// The digits come from Ryu (U. Adams, <i>Ryu: fast float-to-string conversion</i>, PLDI 2018): the shortest decimal
/// in the interval of values that round to the double, the closest to it, ties to an even digit. .NET (Grisu3, with
/// Dragon4 as its fallback) picks the same digits.
/// </para>
/// <para>
/// The layout is .NET's "R" / default "G" format: with n digits and the decimal point after the s-th one
/// (value = 0.d1...dn x 10^s), plain notation when -3 &lt;= s &lt;= max(n, 17) (on .NET 10 and 11: 1E+16 is written in full, 1E+17 is not), otherwise <c>d1.d2...dnE+XX</c> (an
/// exponent of at least two digits, with its sign). Negative zero is <c>-0</c>.
/// </para>
/// </remarks>
internal static partial class DoubleFormatter
{
    /// <summary>
    /// The room the formatter needs at the destination: the longest output (<c>-2.2250738585072014E-308</c>, 24 bytes)
    /// plus the slack of its fixed-size copies, which write past the output (the caller keeps only what is returned).
    /// </summary>
    public const int BufferLength = 64;

    /// <summary>The digits right-aligned in the first 24 bytes, then room for a 32-byte copy from any of them.</summary>
    private const int ScratchLength = 56;

    private const int MantissaBits = 52;
    private const int Bias = 1023;
    private const int Pow5InvBitCount = 125;
    private const int Pow5BitCount = 125;

    /// <summary>"00" to "99".</summary>
    private static ReadOnlySpan<byte> DigitPairs =>
        "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869707172737475767778798081828384858687888990919293949596979899"u8;

    /// <summary>Formats <paramref name="value"/> (finite) into <paramref name="destination"/> (at least <see cref="BufferLength"/> bytes).</summary>
    /// <returns>The bytes written.</returns>
    public static int Format(double value, Span<byte> destination)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        bool negative = (long)bits < 0;
        ulong mantissa = bits & ((1UL << MantissaBits) - 1);
        uint exponent = (uint)(bits >> MantissaBits) & 0x7FF;

        int position = 0;
        if (negative)
        {
            destination[position++] = (byte)'-';
        }
        if (exponent == 0 && mantissa == 0)
        {
            destination[position] = (byte)'0';
            return position + 1;
        }

        ulong digits;
        int decimalExponent;
        int e2 = (int)exponent - Bias - MantissaBits;
        ulong m2 = (1UL << MantissaBits) | mantissa;
        if (exponent != 0 && e2 <= 0 && e2 >= -MantissaBits && (m2 & ((1UL << -e2) - 1)) == 0)
        {
            // An integer in [1, 2^53): its own digits are the shortest (the spacing of doubles is at most 1 there),
            // trailing zeros moved to the exponent.
            digits = m2 >> -e2;
            decimalExponent = 0;
            while (digits % 10 == 0)
            {
                digits /= 10;
                decimalExponent++;
            }
        }
        else
        {
            ShortestDecimal(mantissa, exponent, out digits, out decimalExponent);
        }
        return position + Layout(digits, decimalExponent, destination.Slice(position));
    }

    /// <summary>The shortest decimal <paramref name="digits"/> x 10^<paramref name="decimalExponent"/> that rounds to the double (Ryu's d2d).</summary>
    private static void ShortestDecimal(ulong ieeeMantissa, uint ieeeExponent, out ulong digits, out int decimalExponent)
    {
        int e2;
        ulong m2;
        if (ieeeExponent == 0)
        {
            // Subnormal; 2 is subtracted so that the bounds have two more bits.
            e2 = 1 - Bias - MantissaBits - 2;
            m2 = ieeeMantissa;
        }
        else
        {
            e2 = (int)ieeeExponent - Bias - MantissaBits - 2;
            m2 = (1UL << MantissaBits) | ieeeMantissa;
        }
        bool acceptBounds = (m2 & 1) == 0;

        // The interval of valid representations: [mm, mp] around mv, in units of 2^e2.
        ulong mv = 4 * m2;
        uint mmShift = ieeeMantissa != 0 || ieeeExponent <= 1 ? 1u : 0u;

        // Converted to a decimal power base with 128-bit arithmetic.
        ulong vr, vp, vm;
        int e10;
        bool vmIsTrailingZeros = false;
        bool vrIsTrailingZeros = false;
        ReadOnlySpan<ulong> pow5Inv = Pow5Inv;
        ReadOnlySpan<ulong> pow5 = Pow5;
        if (e2 >= 0)
        {
            int q = Log10Pow2(e2) - (e2 > 3 ? 1 : 0);
            e10 = q;
            int k = Pow5InvBitCount + Pow5Bits(q) - 1;
            int i = -e2 + q + k;
            vr = MulShiftAll(m2, pow5Inv[2 * q], pow5Inv[(2 * q) + 1], i, mmShift, out vp, out vm);
            if (q <= 21)
            {
                // Only one of mp, mv and mm can be a multiple of 5, if any.
                if (mv % 5 == 0)
                {
                    vrIsTrailingZeros = MultipleOfPowerOf5(mv, q);
                }
                else if (acceptBounds)
                {
                    vmIsTrailingZeros = MultipleOfPowerOf5(mv - 1 - mmShift, q);
                }
                else
                {
                    vp -= MultipleOfPowerOf5(mv + 2, q) ? 1UL : 0UL;
                }
            }
        }
        else
        {
            int q = Log10Pow5(-e2) - (-e2 > 1 ? 1 : 0);
            e10 = q + e2;
            int i = -e2 - q;
            int k = Pow5Bits(i) - Pow5BitCount;
            int j = q - k;
            vr = MulShiftAll(m2, pow5[2 * i], pow5[(2 * i) + 1], j, mmShift, out vp, out vm);
            if (q <= 1)
            {
                // mv = 4 * m2 has at least two trailing zero bits.
                vrIsTrailingZeros = true;
                if (acceptBounds)
                {
                    // mm = mv - 1 - mmShift has one trailing zero bit if and only if mmShift is 1.
                    vmIsTrailingZeros = mmShift == 1;
                }
                else
                {
                    // mp = mv + 2 always has at least one trailing zero bit.
                    vp--;
                }
            }
            else if (q < 63)
            {
                vrIsTrailingZeros = (mv & ((1UL << q) - 1)) == 0;
            }
        }

        // The shortest representation in the interval.
        int removed = 0;
        ulong output;
        if (vmIsTrailingZeros || vrIsTrailingZeros)
        {
            // The general case, which happens rarely (~0.7%).
            int lastRemovedDigit = 0;
            while (true)
            {
                ulong vpDiv10 = vp / 10;
                ulong vmDiv10 = vm / 10;
                if (vpDiv10 <= vmDiv10)
                {
                    break;
                }
                ulong vrDiv10 = vr / 10;
                vmIsTrailingZeros &= vm - (vmDiv10 * 10) == 0;
                vrIsTrailingZeros &= lastRemovedDigit == 0;
                lastRemovedDigit = (int)(vr - (vrDiv10 * 10));
                vr = vrDiv10;
                vp = vpDiv10;
                vm = vmDiv10;
                removed++;
            }
            if (vmIsTrailingZeros)
            {
                while (true)
                {
                    ulong vmDiv10 = vm / 10;
                    if (vm - (vmDiv10 * 10) != 0)
                    {
                        break;
                    }
                    ulong vrDiv10 = vr / 10;
                    vrIsTrailingZeros &= lastRemovedDigit == 0;
                    lastRemovedDigit = (int)(vr - (vrDiv10 * 10));
                    vr = vrDiv10;
                    vp /= 10;
                    vm = vmDiv10;
                    removed++;
                }
            }
            if (vrIsTrailingZeros && lastRemovedDigit == 5 && vr % 2 == 0)
            {
                // Exactly halfway (...50...0): round to even.
                lastRemovedDigit = 4;
            }
            // vr + 1 when vr is out of the interval or must round up.
            output = vr + ((vr == vm && (!acceptBounds || !vmIsTrailingZeros)) || lastRemovedDigit >= 5 ? 1UL : 0UL);
        }
        else
        {
            // The common case (~99.3%): the exact value is not a tie, so the removed digits round up when they are at
            // least half of their unit. They are removed four, then two, then one at a time (the reference removes two
            // once, then one at a time: twelve steps for a short decimal such as 123.45).
            bool roundUp = false;
            while (vp / 10000 > vm / 10000)
            {
                ulong vrDiv = vr / 10000;
                roundUp = vr - (vrDiv * 10000) >= 5000;
                vr = vrDiv;
                vp /= 10000;
                vm /= 10000;
                removed += 4;
            }
            if (vp / 100 > vm / 100)
            {
                ulong vrDiv = vr / 100;
                roundUp = vr - (vrDiv * 100) >= 50;
                vr = vrDiv;
                vp /= 100;
                vm /= 100;
                removed += 2;
            }
            if (vp / 10 > vm / 10)
            {
                ulong vrDiv = vr / 10;
                roundUp = vr - (vrDiv * 10) >= 5;
                vr = vrDiv;
                vm /= 10;
                removed++;
            }
            output = vr + (vr == vm || roundUp ? 1UL : 0UL);
        }
        digits = output;
        decimalExponent = e10 + removed;
    }

    /// <summary>
    /// Writes <paramref name="digits"/> x 10^<paramref name="exponent"/> in .NET's layout (see the remarks of the class).
    /// </summary>
    private static int Layout(ulong digits, int exponent, Span<byte> destination)
    {
        int count = DigitCount(digits);
        Span<byte> scratch = stackalloc byte[ScratchLength];
        ReadOnlySpan<byte> text = Digits(digits, count, scratch);
        int scale = count + exponent; // value = 0.d1...dn x 10^scale
        if (scale > Math.Max(count, 17) || scale < -3)
        {
            // d1.d2...dnE+XX
            destination[0] = text[0];
            int position = 1;
            if (count > 1)
            {
                destination[1] = (byte)'.';
                Copy32(text.Slice(1), destination.Slice(2));
                position = count + 1;
            }
            int e = scale - 1;
            destination[position++] = (byte)'E';
            destination[position++] = e < 0 ? (byte)'-' : (byte)'+';
            e = Math.Abs(e);
            if (e >= 100)
            {
                destination[position++] = (byte)('0' + (e / 100));
                e %= 100;
            }
            destination[position++] = DigitPairs[2 * e];
            destination[position++] = DigitPairs[(2 * e) + 1];
            return position;
        }
        if (scale <= 0)
        {
            // 0.000ddd
            int zeros = -scale;
            destination[0] = (byte)'0';
            destination[1] = (byte)'.';
            destination.Slice(2, zeros).Fill((byte)'0');
            Copy32(text, destination.Slice(2 + zeros));
            return 2 + zeros + count;
        }
        if (scale >= count)
        {
            // ddd000
            Copy32(text, destination);
            destination.Slice(count, scale - count).Fill((byte)'0');
            return scale;
        }
        // ddd.ddd
        Copy32(text, destination);
        destination[scale] = (byte)'.';
        Copy32(text.Slice(scale), destination.Slice(scale + 1));
        return count + 1;
    }

    /// <summary>
    /// Copies 32 bytes: the parts of the output are at most 17 digits, and both spans have room past them. Two 16-byte
    /// vector moves instead of a variable-length copy (a call).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy32(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        Vector128.Create(source).CopyTo(destination);
        Vector128.Create(source.Slice(16)).CopyTo(destination.Slice(16));
    }

    /// <summary>
    /// The <paramref name="count"/> digits of <paramref name="value"/> (at most 24), right-aligned in the first 24 bytes of
    /// <paramref name="scratch"/>; the span returned runs to the end of the scratch, so that 32 bytes can be copied from it.
    /// </summary>
    private static ReadOnlySpan<byte> Digits(ulong value, int count, Span<byte> scratch)
    {
        if (count <= 8)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(scratch.Slice(16), EightDigits((uint)value));
        }
        else
        {
            ulong high = value / 100_000_000;
            BinaryPrimitives.WriteUInt64LittleEndian(scratch.Slice(16), EightDigits((uint)(value - (high * 100_000_000))));
            if (count <= 16)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(scratch.Slice(8), EightDigits((uint)high));
            }
            else
            {
                ulong top = high / 100_000_000;
                BinaryPrimitives.WriteUInt64LittleEndian(scratch.Slice(8), EightDigits((uint)(high - (top * 100_000_000))));
                BinaryPrimitives.WriteUInt64LittleEndian(scratch, EightDigits((uint)top));
            }
        }
        return scratch.Slice(24 - count);
    }

    /// <summary>
    /// The eight ASCII digits of <paramref name="value"/> (below 10^8, zero-padded), most significant first in memory
    /// (little-endian), computed in the lanes of one 64-bit register: four-digit halves, then pairs (x / 100 as
    /// x * 10486 &gt;&gt; 20, exact below 10^4), then digits (x / 10 as x * 103 &gt;&gt; 10, exact below 100).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong EightDigits(uint value)
    {
        uint high = value / 10_000;
        ulong halves = high | ((ulong)(value - (high * 10_000)) << 32);
        ulong hundreds = ((halves * 10486) >> 20) & 0x0000007F0000007FUL;
        ulong pairs = hundreds | ((halves - (hundreds * 100)) << 16);
        ulong tens = ((pairs * 103) >> 10) & 0x000F000F000F000FUL;
        ulong digits = tens | ((pairs - (tens * 10)) << 8);
        return digits + 0x3030303030303030UL;
    }

    /// <summary>10^k for k in [0, 19].</summary>
    internal static ReadOnlySpan<ulong> PowersOfTen =>
    [
        1, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000, 1000000000, 10000000000, 100000000000,
        1000000000000, 10000000000000, 100000000000000, 1000000000000000, 10000000000000000, 100000000000000000,
        1000000000000000000, 10000000000000000000,
    ];

    /// <summary>The number of decimal digits of <paramref name="value"/> (not 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int DigitCount(ulong value)
    {
        // floor(log10(2) * bits) is the digit count of the smallest value of that bit length, minus one at most.
        int guess = ((64 - BitOperations.LeadingZeroCount(value)) * 1233) >> 12;
        return guess + (value >= PowersOfTen[guess] ? 1 : 0);
    }

    /// <summary>
    /// vr = (4m * mul) &gt;&gt; shift, vp = ((4m + 2) * mul) &gt;&gt; shift and vm = ((4m - 1 - mmShift) * mul) &gt;&gt; shift,
    /// with mul = (high, low): one 192-bit product, 2m * mul, and the others derived from it by additions (Ryu's
    /// mulShiftAll64 without a 128-bit type: two multiplications rather than six).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MulShiftAll(ulong m, ulong low, ulong high, int shift, uint mmShift, out ulong vp, out ulong vm)
    {
        m <<= 1; // at most 55 bits
        ulong carry = Math.BigMul(m, low, out ulong lo);
        ulong hi = Math.BigMul(m, high, out ulong midLow);
        ulong mid = carry + midLow;
        hi += mid < carry ? 1UL : 0UL;

        // (2m + 1) * mul
        ulong lo2 = lo + low;
        ulong mid2 = mid + high + (lo2 < lo ? 1UL : 0UL);
        ulong hi2 = hi + (mid2 < mid ? 1UL : 0UL);
        vp = ShiftRight128(mid2, hi2, shift - 64 - 1);

        if (mmShift == 1)
        {
            // (2m - 1) * mul
            ulong lo3 = lo - low;
            ulong mid3 = mid - high - (lo3 > lo ? 1UL : 0UL);
            ulong hi3 = hi - (mid3 > mid ? 1UL : 0UL);
            vm = ShiftRight128(mid3, hi3, shift - 64 - 1);
        }
        else
        {
            // (4m - 1) * mul
            ulong lo3 = lo + lo;
            ulong mid3 = mid + mid + (lo3 < lo ? 1UL : 0UL);
            ulong hi3 = hi + hi + (mid3 < mid ? 1UL : 0UL);
            ulong lo4 = lo3 - low;
            ulong mid4 = mid3 - high - (lo4 > lo3 ? 1UL : 0UL);
            ulong hi4 = hi3 - (mid4 > mid3 ? 1UL : 0UL);
            vm = ShiftRight128(mid4, hi4, shift - 64);
        }
        return ShiftRight128(mid, hi, shift - 64 - 1);
    }

    /// <summary>The 64 bits at <paramref name="distance"/> (in (0, 64)) of the 128-bit (high, low).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ShiftRight128(ulong low, ulong high, int distance) => (high << (64 - distance)) | (low >> distance);

    /// <summary>ceil(log2(5^e)), 1 for e = 0 (0 &lt;= e &lt;= 3528).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pow5Bits(int e) => (int)((((uint)e * 1217359) >> 19) + 1);

    /// <summary>floor(log10(2^e)) (0 &lt;= e &lt;= 1650).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Log10Pow2(int e) => (int)(((uint)e * 78913) >> 18);

    /// <summary>floor(log10(5^e)) (0 &lt;= e &lt;= 2620).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Log10Pow5(int e) => (int)(((uint)e * 732923) >> 20);

    private static bool MultipleOfPowerOf5(ulong value, int p)
    {
        int count = 0;
        while (value != 0 && value % 5 == 0)
        {
            value /= 5;
            count++;
        }
        return count >= p;
    }
}
