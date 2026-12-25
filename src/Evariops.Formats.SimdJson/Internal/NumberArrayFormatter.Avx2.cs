using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

// Without AVX-512: the same steps, four numbers at a time.
internal static partial class NumberArrayFormatter
{
    private const ulong AsciiZeros = 0x3030_3030_3030_3030;

    /// <summary>The room for four numbers: that of eight is given for eight of them.</summary>
    private const int RoomOfFour = (4 * MaximumLength) + 32;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatFloats256<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        ReadOnlySpan<ulong> layouts = FloatLayouts;
        int written = 0;
        while (!values.IsEmpty)
        {
            int count = Math.Min(values.Length, 4);
            Vector128<uint> four = count == 4 ? Vector128.Create(values).AsUInt32() : LoadUpTo3(values);
            Vector256<ulong> bits = Avx2.ConvertToVector256Int64(four).AsUInt64();
            Vector256<ulong> sign = bits >>> 31;
            Vector256<ulong> magnitude = bits & Vector256.Create(0x7FFF_FFFFUL);
            Vector256<ulong> mantissa = magnitude & Vector256.Create((1UL << 23) - 1);
            Vector256<ulong> c = mantissa | Vector256.Create(1UL << 23);
            Vector256<ulong> minusQ = Vector256.Create(127UL + 23) - (magnitude >>> 23);

            Vector256<ulong> e = (Multiply(minusQ, 78913) + Vector256.Create((1UL << 18) - 1)) >>> 18;
            Vector256<ulong> shift = Vector256.Create(4UL) + e + (Multiply(e, 1217359) >>> 19) - minusQ;
            Vector256<ulong> power = ShortPowerOfFive(e);
            Vector256<ulong> product = Avx2.Multiply(Avx2.ShiftLeftLogicalVariable(c, shift).AsUInt32(), power.AsUInt32());
            Vector256<ulong> integer = product >>> 32;
            Vector256<ulong> tens = Multiply(Multiply(integer, 0xCCCCCCCD) >>> 35, 10);

            // In units of 2^-32, all far below 2^63.
            Vector256<ulong> isPowerOfTwo = Vector256.Equals(mantissa, Vector256<ulong>.Zero);
            Vector256<ulong> above = product - (tens << 32);
            Vector256<ulong> half = Avx2.ShiftLeftLogicalVariable(power, shift - Vector256<ulong>.One);
            Vector256<ulong> halfBelow = Vector256.ConditionalSelect(isPowerOfTwo, half >>> 1, half);
            Vector256<ulong> ten = Vector256.Create(10UL << 32);
            Vector256<ulong> down = IsLess(above, halfBelow), up = IsLess(ten, above + half);
            Vector256<ulong> toInteger = ~(down | up);
            Vector256<ulong> rounded = (above + Vector256.Create(1UL << 31)) >>> 32;
            Vector256<ulong> undecided = Vector256.Equals(above, halfBelow) | Vector256.Equals(above + half, ten)
                | (toInteger & (isPowerOfTwo | Vector256.Equals(above & Vector256.Create((ulong)uint.MaxValue), Vector256.Create(1UL << 31))));
            Vector256<ulong> digits = tens + (toInteger & rounded) + (up & Vector256.Create(10UL));

            // 9 digits: one and eight. The first one, or two, may be 0.
            Vector256<ulong> top = IsLess(Vector256.Create(99_999_999UL), digits);
            Vector256<ulong> missing = Vector256.Create(2UL) + top + IsLess(Vector256.Create(9_999_999UL), digits);
            Vector256<ulong> restDigits = EightDigits(digits - (top & Vector256.Create(100_000_000UL)));
            Vector256<long> length = (Vector256<ulong>.One - missing + SignificantBytes(restDigits)).AsInt64();
            Vector256<long> scale = (Vector256.Create(9UL) - missing - e).AsInt64();

            Vector256<ulong> layout = (((e << 1) + e + missing) << 1) + sign;
            Vector256<ulong> bytes = Length(length, scale) + sign;
            Vector256<ulong> usual = Vector256.AndNot(Vector256.GreaterThan(scale, Vector256.Create(-4L)).AsUInt64(), undecided);
            Vector256<ulong> isZero = Vector256.Equals(magnitude, Vector256<ulong>.Zero);
            layout = Vector256.ConditionalSelect(isZero, Vector256.Create(ZeroFloat) + sign, layout);
            bytes = Vector256.ConditionalSelect(isZero, Vector256.Create(2UL) + sign, bytes);

            Vector256<ulong> characters = (top & Vector256<ulong>.One) | Vector256.Create(Others);
            restDigits |= Vector256.Create(AsciiZeros);
            Vector256<byte> even = Avx2.UnpackLow(restDigits, characters).AsByte(), odd = Avx2.UnpackHigh(restDigits, characters).AsByte();
            Vector256<ulong> places = (layout & Vector256.Create(0xFFUL)) | (bytes << 32);
            uint good = (usual | isZero).ExtractMostSignificantBits();
            if (good == 0xF && count == 4)
            {
                Span<byte> place = destination.Slice(written, RoomOfFour);
                ulong first = places.GetLower().ToScalar(), second = places.GetLower().GetElement(1);
                Put(even.GetLower(), layouts, first, place);
                int at = (int)(first >> 32);
                Put(odd.GetLower(), layouts, second, place.Slice(at));
                at += (int)(second >> 32);
                ulong third = places.GetUpper().ToScalar(), fourth = places.GetUpper().GetElement(1);
                Put(even.GetUpper(), layouts, third, place.Slice(at));
                at += (int)(third >> 32);
                Put(odd.GetUpper(), layouts, fourth, place.Slice(at));
                written += at + (int)(fourth >> 32);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    Span<byte> place = destination.Slice(written);
                    if ((good >> i & 1) != 0)
                    {
                        Vector256<byte> two = (i & 1) == 0 ? even : odd;
                        Put(i < 2 ? two.GetLower() : two.GetUpper(), layouts, places[i], place);
                        written += (int)(places[i] >> 32);
                        continue;
                    }
                    float value = float.CreateTruncating(values[i]);
                    if (!float.IsFinite(value))
                    {
                        return -1;
                    }
                    place[0] = (byte)',';
                    written += 1 + DoubleFormatter.Format(value, place.Slice(1));
                }
            }
            values = values.Slice(count);
        }
        return written;

        static Vector128<uint> LoadUpTo3(ReadOnlySpan<T> values) => values.Length switch
        {
            1 => Vector128.CreateScalar(values[0]).AsUInt32(),
            2 => Vector128.CreateScalar(values[0]).WithElement(1, values[1]).AsUInt32(),
            _ => Vector128.CreateScalar(values[0]).WithElement(1, values[1]).WithElement(2, values[2]).AsUInt32(),
        };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatDoubles256<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        int written = 0;
        while (!values.IsEmpty)
        {
            int count = Math.Min(values.Length, 4);
            Vector256<double> numbers = (count == 4 ? Vector256.Create(values) : LoadUpTo3(values)).AsDouble();
            uint good = Convert(numbers.AsUInt64(), Vector256.Create(Others), out Vector256<byte> even, out Vector256<byte> odd, out Vector256<ulong> others, out Vector256<ulong> places);
            if (good == 0xF && count == 4)
            {
                written += Put(even, odd, others, places, isPairs: false, destination.Slice(written, RoomOfFour));
            }
            else
            {
                int length = PutEach(even, odd, others, places, good, count, numbers, isPairs: false, destination.Slice(written));
                if (length < 0)
                {
                    return -1;
                }
                written += length;
            }
            values = values.Slice(count);
        }
        return written;

        static Vector256<T> LoadUpTo3(ReadOnlySpan<T> values) => values.Length switch
        {
            1 => Vector256.CreateScalar(values[0]),
            2 => Vector256.Create(Vector128.Create(values), Vector128<T>.Zero),
            _ => Vector256.Create(Vector128.Create(values), Vector128.CreateScalar(values[2])),
        };
    }

    /// <summary><see cref="FormatPairs"/>, two pairs in each vector.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatPairs256<TArrays>(TArrays arrays, int start, Span<byte> destination, out int read)
        where TArrays : struct, INumberArrays
    {
        Vector256<ulong> before = Vector256.Create(Others) ^ Vector256.Create(FirstOfPair, 0, FirstOfPair, 0);
        int written = 0;
        read = 0;
        while (destination.Length - written >= Room && arrays.TryGetPairs(start + read, out Vector256<double> two, out Vector256<double> next))
        {
            for (int i = 0; i < 2; i++)
            {
                uint good = Convert(two.AsUInt64(), before, out Vector256<byte> even, out Vector256<byte> odd, out Vector256<ulong> others, out Vector256<ulong> places);
                Span<byte> place = destination.Slice(written, RoomOfFour);
                int length = good == 0xF ? Put(even, odd, others, places, isPairs: true, place) : PutEach(even, odd, others, places, good, 4, two, isPairs: true, place);
                if (length < 0)
                {
                    return -1;
                }
                written += length;
                two = next;
            }
            read += 4;
        }
        return written;
    }

    /// <summary>The digits of four doubles, and where they go.</summary>
    /// <returns>A bit for each number that is there.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Convert(Vector256<ulong> bits, Vector256<ulong> characters,
        out Vector256<byte> even, out Vector256<byte> odd, out Vector256<ulong> others, out Vector256<ulong> places)
    {
        Vector256<ulong> sign = bits >>> 63;
        Vector256<ulong> magnitude = bits & Vector256.Create(long.MaxValue).AsUInt64();
        Vector256<ulong> mantissa = magnitude & Vector256.Create((1UL << 52) - 1);
        Vector256<ulong> c = mantissa | Vector256.Create(1UL << 52);
        Vector256<ulong> minusQ = Vector256.Create(1023UL + 52) - (magnitude >>> 52);

        Vector256<ulong> e = (Multiply(minusQ, 78913) + Vector256.Create((1UL << 18) - 1)) >>> 18;
        Vector256<ulong> shift = Vector256.Create(4UL) + e + (Multiply(e, 1217359) >>> 19) - minusQ;
        ReadOnlySpan<ulong> powers = PowersOfFive;
        Vector256<ulong> power = Vector256.Create(powers[(int)e[0] & 31], powers[(int)e[1] & 31], powers[(int)e[2] & 31], powers[(int)e[3] & 31]);

        Vector256<ulong> scaled = Avx2.ShiftLeftLogicalVariable(c, shift);
        Vector256<ulong> scaledHigh = scaled >>> 32, powerHigh = power >>> 32;
        Vector256<ulong> low = Multiply(scaled, power), middle = Multiply(scaled, powerHigh), other = Multiply(scaledHigh, power);
        Vector256<ulong> half32 = Vector256.Create((ulong)uint.MaxValue);
        Vector256<ulong> sum = (low >>> 32) + (middle & half32) + other;
        Vector256<ulong> integer = Multiply(scaledHigh, powerHigh) + (middle >>> 32) + (sum >>> 32);
        Vector256<ulong> fraction = (sum << 32) | (low & half32);

        Divide(integer, out Vector256<ulong> first, out Vector256<ulong> rest);
        Vector256<ulong> tens = Multiply(Multiply(rest, 0xCCCCCCCD) >>> 35, 10);
        Vector256<ulong> digit = rest - tens;

        // In units of 2^-59, where the 512-bit code has 2^-60: the sums stay below 2^63, for signed comparisons. They are exact all
        // the same: the powers of five end with 14 zeros at least.
        Vector256<ulong> isPowerOfTwo = Vector256.Equals(mantissa, Vector256<ulong>.Zero);
        Vector256<ulong> above = (digit << 59) | (fraction >>> 5);
        Vector256<ulong> half = Avx2.ShiftLeftLogicalVariable(power >>> 3, shift - Vector256.Create(3UL));
        Vector256<ulong> halfBelow = Vector256.ConditionalSelect(isPowerOfTwo, half >>> 1, half);
        Vector256<ulong> ten = Vector256.Create(10UL << 59);
        Vector256<ulong> down = IsLess(above, halfBelow), up = IsLess(ten, above + half);
        Vector256<ulong> toInteger = ~(down | up);
        Vector256<ulong> undecided = Vector256.Equals(above, halfBelow) | Vector256.Equals(above + half, ten)
            | (toInteger & (isPowerOfTwo | Vector256.Equals(fraction, Vector256.Create(1UL << 63))));
        rest = tens + (toInteger & (digit + (fraction >>> 63))) + (up & Vector256.Create(10UL));
        Vector256<ulong> more = Vector256.Equals(rest, Vector256.Create(100_000_000UL));
        rest = Vector256.AndNot(rest, more);
        first -= more;

        // 17 digits: one, eight and eight. The first one may be 0, and the second one is not then.
        Vector256<ulong> top = Multiply(first, 0xABCC7712) >>> 58;
        first -= Multiply(top, 100_000_000);
        Vector256<ulong> isShort = Vector256.Equals(top, Vector256<ulong>.Zero) & Vector256<ulong>.One;
        Vector256<ulong> firstDigits = EightDigits(first), restDigits = EightDigits(rest);
        Vector256<ulong> restIsZero = Vector256.Equals(restDigits, Vector256<ulong>.Zero);
        Vector256<long> length = (Vector256.Create(9UL) - isShort
            + Vector256.ConditionalSelect(restIsZero, SignificantBytes(firstDigits) - Vector256.Create(8UL), SignificantBytes(restDigits))).AsInt64();
        Vector256<long> scale = (Vector256.Create(17UL) - isShort - e).AsInt64();

        Vector256<ulong> layout = (((e << 1) + isShort) << 1) + sign;
        Vector256<ulong> bytes = Length(length, scale) + sign;
        Vector256<ulong> usual = Vector256.AndNot(IsLess(layout, Vector256.Create(ZeroDouble - 2)), undecided);
        Vector256<ulong> isZero = Vector256.Equals(magnitude, Vector256<ulong>.Zero);
        layout = Vector256.ConditionalSelect(isZero, Vector256.Create(ZeroDouble) + sign, layout);
        bytes = Vector256.ConditionalSelect(isZero, Vector256.Create(2UL) + sign, bytes);

        Vector256<ulong> ascii = Vector256.Create(AsciiZeros);
        even = (Avx2.UnpackLow(firstDigits, restDigits) | ascii).AsByte();
        odd = (Avx2.UnpackHigh(firstDigits, restDigits) | ascii).AsByte();
        others = top | characters;
        places = (layout & Vector256.Create(0xFFUL)) | (bytes << 32);
        return (usual | isZero).ExtractMostSignificantBits();
    }

    /// <summary>Lays out four numbers and returns their length.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Put(Vector256<byte> even, Vector256<byte> odd, Vector256<ulong> others, Vector256<ulong> places, bool isPairs, Span<byte> destination)
    {
        ulong first = places.GetLower().ToScalar(), second = places.GetLower().GetElement(1);
        Put(Avx2.Permute2x128(even, even, 0x00), Avx2.Permute4x64(others, 0x00), first, destination);
        int at = (int)(first >> 32);
        Put(Avx2.Permute2x128(odd, odd, 0x00), Avx2.Permute4x64(others, 0x55), second, destination.Slice(at));
        at += (int)(second >> 32);
        at += isPairs ? Close(destination.Slice(at)) : 0;
        ulong third = places.GetUpper().ToScalar(), fourth = places.GetUpper().GetElement(1);
        Put(Avx2.Permute2x128(even, even, 0x11), Avx2.Permute4x64(others, 0xAA), third, destination.Slice(at));
        at += (int)(third >> 32);
        Put(Avx2.Permute2x128(odd, odd, 0x11), Avx2.Permute4x64(others, 0xFF), fourth, destination.Slice(at));
        at += (int)(fourth >> 32);
        return at + (isPairs ? Close(destination.Slice(at)) : 0);
    }

    /// <summary>Lays out one number from its digits and its other characters, which are in both halves.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Vector256<byte> digits, Vector256<ulong> others, ulong layout, Span<byte> destination)
    {
        Vector256<byte> places = Vector256.Create(DoubleLayouts.Slice((byte)layout * 4, 4)).AsByte();
        // The shuffle gives 0 where the high bit is set: from place 16 on for the digits, before it for the others.
        (Avx2.Shuffle(digits, places + Vector256.Create((byte)0x70)) | Avx2.Shuffle(others.AsByte(), places - Vector256.Create((byte)16))).CopyTo(destination);
    }

    /// <summary>Lays out numbers one by one, some of them another way.</summary>
    /// <returns>Their length, or -1 if one is not finite.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int PutEach(Vector256<byte> even, Vector256<byte> odd, Vector256<ulong> others, Vector256<ulong> places, uint good, int count,
        Vector256<double> values, bool isPairs, Span<byte> destination)
    {
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            Span<byte> place = destination.Slice(written);
            if ((good >> i & 1) != 0)
            {
                Vector256<byte> two = (i & 1) == 0 ? even : odd;
                Vector128<byte> digits = i < 2 ? two.GetLower() : two.GetUpper();
                Put(Vector256.Create(digits, digits), Vector256.Create(others[i]), places[i], place);
                written += (int)(places[i] >> 32);
            }
            else if (!double.IsFinite(values[i]))
            {
                return -1;
            }
            else
            {
                place[0] = isPairs && (i & 1) == 0 ? (byte)'[' : (byte)',';
                written += 1 + DoubleFormatter.Format(values[i], place.Slice(1));
            }
            written += isPairs && (i & 1) != 0 ? Close(destination.Slice(written)) : 0;
        }
        return written;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary><see cref="PowersOfFive0"/> and those after, then zeros.</summary>
    private static ReadOnlySpan<ulong> PowersOfFive =>
    [
        0x1000000000000000, 0x1400000000000000, 0x1900000000000000, 0x1F40000000000000, 0x1388000000000000, 0x186A000000000000, 0x1E84800000000000, 0x1312D00000000000,
        0x17D7840000000000, 0x1DCD650000000000, 0x12A05F2000000000, 0x174876E800000000, 0x1D1A94A200000000, 0x12309CE540000000, 0x16BCC41E90000000, 0x1C6BF52634000000,
        0x11C37937E0800000, 0x16345785D8A00000, 0x1BC16D674EC80000, 0x1158E460913D0000, 0x15AF1D78B58C4000, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
    ];

    /// <summary><see cref="Divide(Vector512{ulong}, out Vector512{ulong}, out Vector512{ulong})"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Divide(Vector256<ulong> value, out Vector256<ulong> quotient, out Vector256<ulong> remainder)
    {
        // To a double from its two halves, as the low bits of 2^84 and of 2^52; the quotient, below 2^31, to 32-bit integers.
        Vector256<double> high = ((value >>> 32) | Vector256.Create(0x4530_0000_0000_0000UL)).AsDouble() - Vector256.Create(19342813118337666422669312.0);
        Vector256<double> low = ((value & Vector256.Create((ulong)uint.MaxValue)) | Vector256.Create(0x4330_0000_0000_0000UL)).AsDouble();
        Vector256<ulong> guess = Avx2.ConvertToVector256Int64(Avx.ConvertToVector128Int32WithTruncation((high + low) * Vector256.Create(0.99999999999999e-8))).AsUInt64();
        Vector256<ulong> rest = value - Multiply(guess, 100_000_000);
        Vector256<ulong> more = IsLess(Vector256.Create(99_999_999UL), rest);
        remainder = rest - (more & Vector256.Create(100_000_000UL));
        quotient = guess - more;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Multiply(Vector256<ulong> left, Vector256<ulong> right) => Avx2.Multiply(left.AsUInt32(), right.AsUInt32());

    /// <summary>For lanes below 2^63.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> IsLess(Vector256<ulong> left, Vector256<ulong> right) => Avx2.CompareGreaterThan(right.AsInt64(), left.AsInt64()).AsUInt64();

    /// <summary>The high halves of <see cref="PowersOfFive0"/> and <see cref="PowersOfFive8"/>, for e in [0, 15].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ShortPowerOfFive(Vector256<ulong> e)
    {
        Vector256<uint> index = e.AsUInt32();
        Vector256<uint> low = Avx2.PermuteVar8x32(Vector256.Create(0x10000000u, 0x14000000, 0x19000000, 0x1F400000, 0x13880000, 0x186A0000, 0x1E848000, 0x1312D000), index);
        Vector256<uint> high = Avx2.PermuteVar8x32(Vector256.Create(0x17D78400u, 0x1DCD6500, 0x12A05F20, 0x174876E8, 0x1D1A94A2, 0x12309CE5, 0x16BCC41E, 0x1C6BF526), index);
        return Vector256.ConditionalSelect(IsLess(e, Vector256.Create(8UL)), low.AsUInt64(), high.AsUInt64()) & Vector256.Create((ulong)uint.MaxValue);
    }

    /// <summary>In each lane, the bytes up to the last one that is not zero.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> SignificantBytes(Vector256<ulong> digits)
    {
        digits |= digits >>> 8;
        digits |= digits >>> 16;
        digits |= digits >>> 32;
        Vector256<byte> ones = Vector256.Min(digits.AsByte(), Vector256<byte>.One);
        return Avx2.SumAbsoluteDifferences(ones, Vector256<byte>.Zero).AsUInt64();
    }

    /// <summary><see cref="Length(Vector512{long}, Vector512{long})"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Length(Vector256<long> digits, Vector256<long> scale)
    {
        Vector256<long> zeros = Vector256<long>.One - scale;
        zeros &= Vector256.GreaterThan(zeros, Vector256<long>.Zero);
        return Vector256.ConditionalSelect(Vector256.GreaterThan(digits, scale), digits + zeros + Vector256.Create(2L), scale + Vector256<long>.One).AsUInt64();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> Multiply(Vector256<ulong> lanes, uint factor) => Avx2.Multiply(lanes.AsUInt32(), Vector256.Create((ulong)factor).AsUInt32());

    /// <summary><see cref="EightDigits(Vector512{ulong})"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> EightDigits(Vector256<ulong> values)
    {
        Vector256<ulong> tenThousands = Multiply(values, 0xD1B71759) >>> 45;
        Vector256<ushort> halves = (tenThousands | ((values - Multiply(tenThousands, 10_000)) << 32)).AsUInt16();
        Vector256<ushort> hundreds = Avx2.MultiplyHigh(halves, Vector256.Create((ushort)5243)) >>> 3;
        Vector256<ushort> pairs = (hundreds.AsUInt32() | ((halves - (hundreds * 100)).AsUInt32() << 16)).AsUInt16();
        Vector256<ushort> tens = Avx2.MultiplyHigh(pairs, Vector256.Create((ushort)6554));
        return (tens | ((pairs - (tens * 10)) << 8)).AsUInt64();
    }
}
