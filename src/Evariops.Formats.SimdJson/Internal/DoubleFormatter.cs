using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Writes a finite double or float in the shortest form that parses back to it, byte for byte as <c>TryFormat</c> (and so
/// System.Text.Json) writes it.
/// </summary>
/// <remarks>
/// <para>
/// The digits are the shortest decimal in the interval of values that round to the number, the closest to it, ties to an
/// even digit. <see cref="TryShortest"/> finds them with one product, as the recent algorithms do (Schubfach by R. Giulietti,
/// and those of Y. Guo and V. Zverovich after it). Unlike them it proves nothing for the rare values that fall on the edge
/// of a comparison: it leaves them, with subnormal numbers, to Ryu (U. Adams, <i>Ryu: fast float-to-string conversion</i>,
/// PLDI 2018) for doubles, and to .NET for floats.
/// </para>
/// <para>
/// Most numbers have few decimals, and need none of this. Below 10^7 two doubles are less than 10^-8 apart: one multiple of
/// 10^-8 at most reads as the number, and when there is one, it is the shortest form. A division, which is exact to the
/// nearest double, tells. For floats, the number of decimals follows the size of the number.
/// </para>
/// <para>
/// The layout is .NET's "R" / default "G" format: with n digits and the decimal point after the s-th one
/// (value = 0.d1...dn x 10^s), plain notation when -3 &lt;= s &lt;= 17, or 9 for a float (on .NET 10 and 11: 1E+16 is
/// written in full, 1E+17 is not), otherwise <c>d1.d2...dnE+XX</c> (an exponent of at least two digits, with its sign).
/// Negative zero is <c>-0</c>.
/// </para>
/// </remarks>
internal static partial class DoubleFormatter
{
    /// <summary>
    /// The room the formatter needs at the destination: the longest output (<c>-2.2250738585072014E-308</c>, 24 bytes), and
    /// more for what it writes past the output (the caller keeps only what is returned).
    /// </summary>
    public const int BufferLength = 32;

    private const int MantissaBits = 52;
    private const int Bias = 1023;
    private const int FloatMantissaBits = 23;
    private const int FloatBias = 127;
    private const int LargestScale = 17;
    private const int LargestFloatScale = 9;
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
        int sign = (int)(bits >> 63);
        destination[0] = (byte)'-'; // written over when there is no sign
        destination = destination.Slice(sign);
        value = Math.Abs(value);
        if (ByteMask.HasShuffle && value < 1e7)
        {
            int whole = double.ConvertToIntegerNative<int>(value);
            if (whole == value)
            {
                return sign + ValueFormatter.WriteInteger((uint)whole, destination);
            }
            // Eight decimals or fewer, as most numbers have? Rounded to that many, it must be the same number.
            long scaled = double.ConvertToIntegerNative<long>((value * 1e8) + 0.5);
            if (scaled / 1e8 == value && scaled >= 10_000)
            {
                return sign + LayoutDecimals((ulong)scaled, destination);
            }
        }
        return sign + FormatAnyDouble(bits, destination);
    }

    /// <summary>Writes the absolute value of any finite double, from its <paramref name="bits"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatAnyDouble(ulong bits, Span<byte> destination)
    {
        ulong mantissa = bits & ((1UL << MantissaBits) - 1);
        int exponent = (int)(bits >> MantissaBits) & 0x7FF;
        ulong significand = (1UL << MantissaBits) | mantissa;
        int q = exponent - Bias - MantissaBits; // value = significand x 2^q
        if ((uint)-q <= MantissaBits && (significand & ((1UL << -q) - 1)) == 0)
        {
            // An integer in [1, 2^53): its own digits are the shortest (the spacing of doubles is at most 1 there).
            return ValueFormatter.WriteInteger(significand >> -q, destination);
        }
        if (exponent == 0 || !TryShortest(significand, q, mantissa == 0, out ulong tens, out ulong last, out int k))
        {
            return FormatWithRyu(mantissa, (uint)exponent, destination);
        }

        // 16 or 17 digits, zeros at the end included: 16 in a register, and the last one. Without a branch: which of the
        // two it is looks random.
        ulong isShort = tens < 1_000_000_000_000_000 ? 1UL : 0UL;
        tens += ((tens * 9) + last) & (0 - isShort);
        last &= isShort - 1;
        int scale = k + 17 - (int)isShort; // value = 0.d1d2... x 10^scale
        ulong high = tens / 100_000_000;
        return Layout(SixteenDigits((uint)high, (uint)(tens - (high * 100_000_000))), (uint)last, scale, LargestScale, destination);
    }

    /// <summary>Formats <paramref name="value"/> (finite) into <paramref name="destination"/> (at least <see cref="BufferLength"/> bytes).</summary>
    /// <returns>The bytes written.</returns>
    public static int Format(float value, Span<byte> destination)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        int sign = (int)(bits >> 31);
        destination[0] = (byte)'-'; // written over when there is no sign
        destination = destination.Slice(sign);
        value = Math.Abs(value);
        if (ByteMask.HasShuffle && value < 1 << 20)
        {
            int whole = float.ConvertToIntegerNative<int>(value);
            if (whole == value)
            {
                return sign + ValueFormatter.WriteInteger((uint)whole, destination);
            }
            // Smaller numbers go with those of 2^-14.
            uint size = Math.Max((bits >> FloatMantissaBits) & 0xFF, FloatBias - 14) - (FloatBias - 14);
            // As for a double, but with fewer decimals when the number is larger, so that no two of them give the same float.
            float unit = Units[(int)size];
            int scaled = float.ConvertToIntegerNative<int>((value * unit) + 0.5f);
            if (scaled / unit == value)
            {
                ulong decimals = (ulong)scaled * ToEightDecimals[(int)size];
                if (decimals >= 10_000)
                {
                    return sign + LayoutDecimals(decimals, destination);
                }
            }
        }
        return sign + FormatAnyFloat(bits, destination);
    }

    /// <summary>Writes the absolute value of any finite float, from its <paramref name="bits"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatAnyFloat(uint bits, Span<byte> destination)
    {
        uint mantissa = bits & ((1u << FloatMantissaBits) - 1);
        int exponent = (int)(bits >> FloatMantissaBits) & 0xFF;
        uint significand = (1u << FloatMantissaBits) | mantissa;
        int q = exponent - FloatBias - FloatMantissaBits; // value = significand x 2^q
        if ((uint)-q <= FloatMantissaBits && (significand & ((1u << -q) - 1)) == 0)
        {
            // An integer in [1, 2^24), as for a double.
            return ValueFormatter.WriteInteger(significand >> -q, destination);
        }
        if (exponent == 0 || !TryShortest(significand, q, mantissa == 0, out ulong tens, out ulong last, out int k))
        {
            return FormatWithNet(BitConverter.UInt32BitsToSingle(bits), destination);
        }

        // 7 to 9 digits, moved to the front: the first eight, and the last one.
        uint digits = ((uint)tens * 10) + (uint)last;
        uint isShort = digits < 100_000_000 ? 1u : 0u;
        digits += digits * 9 & (0 - isShort);
        uint isShorter = digits < 100_000_000 ? 1u : 0u;
        digits += digits * 9 & (0 - isShorter);
        int scale = k + 9 - (int)(isShort + isShorter);
        uint high = digits / 10;
        return Layout(SixteenDigits(high, (digits - (high * 10)) * 10_000_000), 0, scale, LargestFloatScale, destination);
    }

    /// <summary>
    /// The shortest decimal that rounds to <paramref name="c"/> x 2^<paramref name="q"/>, a normal double or float:
    /// (10 x <paramref name="tens"/> + <paramref name="last"/>) x 10^<paramref name="k"/>, where <paramref name="last"/> is
    /// a digit, 0 when it is not needed (<paramref name="tens"/> may then end with zeros).
    /// </summary>
    /// <remarks>
    /// <para>
    /// k is floor(log10(2^q)), so that the distance between two doubles, in units of 10^k, is in [1, 10). The values that
    /// round to this one lie at half that distance at most: among them there is at least an integer, the nearest, and at
    /// most a multiple of ten, which is shorter. Both come from one number, value / 10^k: its last digit and its fraction
    /// tell how far it is from the multiples of ten around it.
    /// </para>
    /// <para>
    /// 5^-k has 125 bits here, so that value / 10^k, which is less than 2^57, has an error below 2^-62, and the distance to
    /// the edges one below 2^-54. A comparison closer than twice that is not decided: the method returns false. This happens
    /// to the values exactly on an edge, and to about one in 2^50 of the others.
    /// </para>
    /// </remarks>
    /// <param name="c">The significand, implicit bit included.</param>
    /// <param name="q">The binary exponent.</param>
    /// <param name="isPowerOfTwo">Whether the number is a power of two: the values below it are twice as close.</param>
    /// <param name="tens">The digits but for the last one.</param>
    /// <param name="last">The last digit.</param>
    /// <param name="k">The decimal exponent.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryShortest(ulong c, int q, bool isPowerOfTwo, out ulong tens, out ulong last, out int k)
    {
        const int Fraction = 60;                // the distances are in units of 2^-60: four bits before the point
        const ulong Ten = 10UL << Fraction;
        const ulong Near = 128;

        // 2^q / 10^k = (5^-k as 125 bits) x 2^(shift - 128), with shift in [3, 7].
        k = (q * 78913) >> 18;
        ReadOnlySpan<ulong> power;
        int shift;
        if (k <= 0)
        {
            power = Pow5.Slice(-2 * k, 2);
            shift = q - k + Pow5Bits(-k) + 128 - Pow5BitCount;
        }
        else
        {
            power = Pow5Inv.Slice(2 * k, 2);
            shift = q - k - Pow5Bits(k) + 129 - Pow5InvBitCount;
        }
        ulong high = power[1];
        ulong scaled = c << shift;
        ulong integer = Math.BigMul(scaled, high, out ulong fraction);
        ulong low = power[0];
        if (low != 0)
        {
            // Powers of five up to 5^26, those of the numbers from 0.0001 to 2^53, have no more than 61 bits.
            ulong carry = Math.BigMul(scaled, low, out _);
            fraction += carry;
            integer += fraction < carry ? 1UL : 0UL;
        }

        tens = integer / 10;
        ulong digit = integer - (tens * 10);
        ulong above = (digit << Fraction) | (fraction >> (64 - Fraction)); // from the multiple of ten below
        ulong half = (high >> 2) << (shift - 3);                           // half the distance between two doubles
        ulong halfBelow = isPowerOfTwo ? half >> 1 : half;
        bool down = above < halfBelow;
        bool up = above + half > Ten;
        bool toInteger = !(down | up);
        last = toInteger ? digit + (fraction >> 63) : 0;
        tens += up ? 1UL : 0UL;

        // The nearest integer of a power of two may be too far below it: not decided either.
        return !((above - halfBelow + Near <= 2 * Near)
            | (above + half - Ten + Near <= 2 * Near)
            | (toInteger & (isPowerOfTwo | (fraction - (1UL << 63) + (Near << 4) <= 2 * Near << 4))));
    }

    /// <summary>10^p for the floats from 2^-14 to 2^20, by exponent: p is the most decimals, 8 at most, for which two floats are closer than 10^-p.</summary>
    private static ReadOnlySpan<float> Units =>
    [
        1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e8f, 1e7f, 1e7f, 1e7f, 1e6f, 1e6f, 1e6f, 1e6f,
        1e5f, 1e5f, 1e5f, 1e4f, 1e4f, 1e4f, 1e3f, 1e3f, 1e3f, 1e3f, 1e2f, 1e2f, 1e2f, 1e1f, 1e1f, 1e1f,
    ];

    /// <summary>10^(8 - p), for the same p.</summary>
    private static ReadOnlySpan<uint> ToEightDecimals =>
    [
        1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 10, 10, 10, 100, 100, 100, 100, 1_000, 1_000, 1_000, 10_000, 10_000, 10_000,
        100_000, 100_000, 100_000, 100_000, 1_000_000, 1_000_000, 1_000_000, 10_000_000, 10_000_000, 10_000_000,
    ];

    /// <summary>Writes <paramref name="scaled"/> / 10^8, less than 10^7 and not an integer, without the zeros at both ends.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LayoutDecimals(ulong scaled, Span<byte> destination)
    {
        // Eight digits before the point, the first of them always 0, and eight after it.
        ulong whole = scaled / 100_000_000;
        Vector128<byte> digits = SixteenDigits((uint)whole, (uint)(scaled - (whole * 100_000_000)));
        // The digit before the point is written whatever it is, the others from the first to the last that is not 0.
        uint kept = ~Vector128.Equals(digits, Vector128.Create((byte)'0')).ExtractMostSignificantBits() & 0xFFFF | 0x80;
        int first = BitOperations.TrailingZeroCount(kept);
        int end = 32 - BitOperations.LeadingZeroCount(kept);
        // The point takes the place of the first digit, and goes after the last one before it.
        digits ^= Vector128.CreateScalar((byte)('0' ^ '.'));
        ReadOnlySpan<byte> order = [0, 1, 2, 3, 4, 5, 6, 7, 0, 8, 9, 10, 11, 12, 13, 14, 15, 0, 0, 0, 0, 0, 0, 0];
        Vector128.ShuffleNative(digits, Vector128.Create(order.Slice(first, 16))).CopyTo(destination);
        return end - first + 1;
    }

    /// <summary>
    /// Writes 16 <paramref name="digits"/> (as text, the first one not zero) and the <paramref name="last"/> one, without the
    /// zeros at their end, in .NET's layout: value = 0.d1d2... x 10^<paramref name="scale"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Layout(Vector128<byte> digits, uint last, int scale, int largestScale, Span<byte> destination)
    {
        uint notZero = Vector128.GreaterThan(digits, Vector128.Create((byte)'0')).ExtractMostSignificantBits() | ((last + 15) >> 4 << 16);
        int count = 32 - BitOperations.LeadingZeroCount(notZero);
        if ((uint)(scale - 1) < (uint)Math.Min(largestScale, 15))
        {
            // ddd.ddd, or ddd000: the zeros are there already.
            InsertPoint(digits, last, scale, destination);
            return count > scale ? count + 1 : scale;
        }
        if ((uint)-scale <= 3)
        {
            // 0.000ddd
            BinaryPrimitives.WriteUInt64LittleEndian(destination, 0x3030303030302E30UL);
            digits.CopyTo(destination.Slice(2 - scale));
            destination[18 - scale] = (byte)('0' + last);
            return 2 - scale + count;
        }
        if ((uint)(scale - 16) <= 1 && scale <= largestScale)
        {
            // 16 or 17 digits before the point.
            digits.CopyTo(destination);
            destination[16] = (byte)('0' + last);
            if (count > scale)
            {
                destination[17] = destination[16];
                destination[16] = (byte)'.';
                return 18;
            }
            return scale;
        }

        // d1.d2...dnE+XX
        InsertPoint(digits, last, 1, destination);
        return AddExponent(count > 1 ? count + 1 : 1, scale - 1, destination);
    }

    /// <summary>Writes 17 digits with a point after the first <paramref name="scale"/> ones, from 1 to 15.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InsertPoint(Vector128<byte> digits, uint last, int scale, Span<byte> destination)
    {
        // Byte i comes from byte i before the point, and from byte i - 1 after it.
        Vector128<byte> place = Vector128.Create((byte)scale);
        Vector128<byte> index = Vector128.Create((byte)0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15);
        Vector128<byte> moved = Vector128.ShuffleNative(digits, index + Vector128.GreaterThan(index, place));
        Vector128.ConditionalSelect(Vector128.Equals(index, place), Vector128.Create((byte)'.'), moved).CopyTo(destination);
        destination[16] = digits.GetElement(15);
        destination[17] = (byte)('0' + last);
    }

    private static int AddExponent(int position, int exponent, Span<byte> destination)
    {
        destination[position++] = (byte)'E';
        destination[position++] = exponent < 0 ? (byte)'-' : (byte)'+';
        exponent = Math.Abs(exponent);
        if (exponent >= 100)
        {
            destination[position++] = (byte)('0' + (exponent / 100));
            exponent %= 100;
        }
        destination[position++] = DigitPairs[2 * exponent];
        destination[position++] = DigitPairs[(2 * exponent) + 1];
        return position;
    }

    /// <summary>Zero, subnormal doubles, and those that <see cref="TryShortest"/> does not decide.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatWithRyu(ulong mantissa, uint exponent, Span<byte> destination)
    {
        if (exponent == 0 && mantissa == 0)
        {
            destination[0] = (byte)'0';
            return 1;
        }
        ShortestDecimal(mantissa, exponent, out ulong digits, out int decimalExponent);
        // At most 17 digits, moved to the front.
        int count = DigitCount(digits);
        uint last = 0;
        if (count == 17)
        {
            last = (uint)(digits % 10);
            digits /= 10;
        }
        else
        {
            digits *= PowersOfTen[16 - count];
        }
        ulong high = digits / 100_000_000;
        return Layout(SixteenDigits((uint)high, (uint)(digits - (high * 100_000_000))), last, count + decimalExponent, LargestScale, destination);
    }

    /// <summary>Zero, subnormal floats, and those that <see cref="TryShortest"/> does not decide.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatWithNet(float value, Span<byte> destination)
    {
        Math.Abs(value).TryFormat(destination, out int written, default, CultureInfo.InvariantCulture);
        return written;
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

    /// <summary>
    /// The ASCII digits of <paramref name="high"/>, then those of <paramref name="low"/> (both below 10^8, zero-padded): the
    /// steps of <see cref="EightDigits"/> for both at once, where the CPU multiplies 16-bit lanes and keeps the high halves.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector128<byte> SixteenDigits(uint high, uint low)
    {
        if (AdvSimd.IsSupported)
        {
            // Each step leaves a quotient and, above it, its remainder: (x << half) - q * ((d << half) - 1), one MLS. SQDMULH
            // keeps the high half of the doubled product, so one more bit to shift, or half the constant (all below 2^15).
            Vector64<uint> both = Vector64.Create(high, low);
            Vector128<ulong> tenThousands4 = AdvSimd.MultiplyWideningLower(both, Vector64.Create(0xD1B71759u)) >>> 45; // x / 10^4
            Vector128<uint> fours = tenThousands4.AsUInt32() | AdvSimd.MultiplySubtract(
                (AdvSimd.ZeroExtendWideningLower(both) << 32).AsUInt32(), (tenThousands4 << 32).AsUInt32(), Vector128.Create(10_000u));
            Vector128<uint> hundreds2 = (AdvSimd.MultiplyDoublingSaturateHigh(fours.AsInt16(), Vector128.Create((short)5243)) >>> 4).AsUInt32();
            Vector128<uint> twos = AdvSimd.MultiplySubtract(fours << 16, hundreds2, Vector128.Create((100u << 16) - 1));
            Vector128<ushort> tens1 = AdvSimd.MultiplyDoublingSaturateHigh(twos.AsInt16(), Vector128.Create((short)3277)).AsUInt16();
            Vector128<ushort> ones = AdvSimd.MultiplySubtract(twos.AsUInt16() << 8, tens1, Vector128.Create((ushort)((10 << 8) - 1)));
            return ones.AsByte() + Vector128.Create((byte)'0');
        }
        if (!Sse2.IsSupported)
        {
            return Vector128.Create(EightDigits(high), EightDigits(low)).AsByte();
        }
        Vector128<uint> values = Vector128.Create(high | ((ulong)low << 32), 0).AsUInt32();
        values = Sse2.UnpackLow(values, Vector128<uint>.Zero);
        Vector128<ulong> tenThousands = Sse2.Multiply(values, Vector128.Create(0xD1B71759u)) >> 45; // x / 10^4
        Vector128<ulong> rest = values.AsUInt64() - Sse2.Multiply(tenThousands.AsUInt32(), Vector128.Create(10_000u));
        Vector128<uint> halves = (tenThousands | (rest << 32)).AsUInt32();
        Vector128<ushort> hundreds = Sse2.MultiplyHigh(halves.AsUInt16(), Vector128.Create((ushort)5243)) >>> 3; // x / 100, exact below 10^4
        Vector128<uint> pairs = hundreds.AsUInt32() | ((halves.AsUInt16() - (hundreds * 100)).AsUInt32() << 16);
        Vector128<ushort> tens = Sse2.MultiplyHigh(pairs.AsUInt16(), Vector128.Create((ushort)6554));            // x / 10, exact below 100
        Vector128<ushort> digits = tens | ((pairs.AsUInt16() - (tens * 10)) << 8);
        return digits.AsByte() + Vector128.Create((byte)'0');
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
