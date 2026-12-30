using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Writes the numbers of an array eight at a time, each after a comma, with AVX-512, four at a time with AVX2, or one at a time with NEON.</summary>
/// <remarks>
/// <para>
/// The text is the one of <see cref="DoubleFormatter"/> and <see cref="ValueFormatter"/>. The digits of the eight numbers come
/// out of vectors. Then a table gives, from the sign and the place of the digits, the shuffle that lays each number out in one
/// step: <c>,-0.00123</c>. The register stored holds more than the number, and the next one is written over the rest.
/// </para>
/// <para>
/// For doubles and floats the algorithm is <see cref="DoubleFormatter"/>'s, where the power of five fits in one word: from
/// 0.0001 to 2^53, or to 2^24 for a float. The product is exact there, and so is every comparison. The few numbers on the edge of
/// one, and those out of these limits, are written alone.
/// </para>
/// </remarks>
internal static partial class NumberArrayFormatter
{
    /// <summary>The room for eight numbers: 26 bytes for each at most, and a register past the last one.</summary>
    public const int Room = (8 * MaximumLength) + 32;

    private const int MaximumLength = 26;

    /// <summary>The characters after the digits, as text <c>00.,-</c>: the first digit of a double is added to the first one.</summary>
    private const ulong Others = 0x2D_2C_2E_30_30;

    private const ulong FirstOfPair = (ulong)(',' ^ '[') << 24;
    private const ulong ZeroDouble = 21 * 2 * 2;
    private const ulong ZeroFloat = 13 * 3 * 2;

    /// <summary>Whether <see cref="Format{T}"/> can run for doubles and floats.</summary>
    public static bool IsSupported => Avx2.IsSupported || AdvSimd.Arm64.IsSupported;

    /// <summary>Whether the 512-bit code runs.</summary>
    private static bool Uses512 => Avx512Vbmi.VL.IsSupported && Avx512DQ.IsSupported && Avx512CD.IsSupported;

    /// <summary>The fewest numbers to give to <see cref="Format{T}"/>: with less, one at a time is faster.</summary>
    /// <typeparam name="T">The type of the numbers.</typeparam>
    /// <returns><see cref="int.MaxValue"/> for a type that it does not write.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Smallest<T>()
    {
        if (!IsSupported)
        {
            return int.MaxValue;
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            return typeof(T) == typeof(double) || typeof(T) == typeof(float) ? 2 : int.MaxValue;
        }
        if (typeof(T) == typeof(double))
        {
            return 4;
        }
        if (typeof(T) == typeof(float))
        {
            return Uses512 ? 3 : 4;
        }
        return Uses512 && (typeof(T) == typeof(long) || typeof(T) == typeof(ulong)) ? 8 : int.MaxValue;
    }

    /// <summary>The characters of eight numbers, 32 bytes each, and for each one the place of its layout and its length, a byte each.</summary>
    private readonly record struct Eight(Vector512<byte> N02, Vector512<byte> N13, Vector512<byte> N46, Vector512<byte> N57, ulong Layouts, ulong Lengths);

    /// <summary>How many of <paramref name="count"/> numbers to write at once in <paramref name="room"/> bytes, at least <see cref="Room"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountInRoom(int count, int room) => Math.Min(count, (int)((uint)(room - 32) / (8 * MaximumLength)) * 8);

    /// <summary>Writes a comma, then a number, for each of the <paramref name="values"/>.</summary>
    /// <typeparam name="T">A type that <see cref="Smallest{T}"/> accepts.</typeparam>
    /// <param name="values">The numbers.</param>
    /// <param name="destination">At least the room for which <see cref="CountInRoom"/> gives their count.</param>
    /// <returns>The bytes written, or -1 if a number is not finite.</returns>
    public static int Format<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        if (typeof(T) == typeof(double))
        {
            return Uses512 ? FormatDoubles(values, destination) : AdvSimd.Arm64.IsSupported ? FormatDoublesNeon(values, destination) : FormatDoubles256(values, destination);
        }
        if (typeof(T) == typeof(float))
        {
            return Uses512 ? FormatFloats(values, destination) : AdvSimd.Arm64.IsSupported ? FormatFloatsNeon(values, destination) : FormatFloats256(values, destination);
        }
        return FormatLongs(values, destination);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatDoubles<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        int written = 0;
        while (!values.IsEmpty)
        {
            int count = Math.Min(values.Length, 8);
            uint good = Convert(Load64(values, count), Vector512.Create(Others), out Vector512<byte> n02, out Vector512<byte> n13, out Vector512<byte> n46, out Vector512<byte> n57, out ulong layouts, out ulong lengths);
            if (good == 0xFF)
            {
                written += Put(n02, n13, n46, n57, DoubleLayouts, layouts, lengths, count, isPairs: false, destination.Slice(written, Room));
            }
            else
            {
                // Copies, whose address is taken: the others stay in registers.
                var numbers = new Eight(n02, n13, n46, n57, layouts, lengths);
                for (int i = 0; i < count; i++)
                {
                    if (!TryPut(in numbers, good, i, double.CreateTruncating(values[i]), (byte)',', destination.Slice(written), out int length))
                    {
                        return -1;
                    }
                    written += length;
                }
            }
            values = values.Slice(count);
        }
        return written;
    }

    /// <summary>Writes arrays of two numbers, four at a time, each before a comma: <c>[1,2],[3,4],</c>.</summary>
    /// <typeparam name="TArrays">The collection of the arrays.</typeparam>
    /// <param name="arrays">The arrays, of any length.</param>
    /// <param name="start">The first one to write.</param>
    /// <param name="destination">The room for the text: at least <see cref="Room"/> bytes.</param>
    /// <param name="read">The arrays written: up to the first ones that are not of two numbers, or to the end of the room.</param>
    /// <returns>The bytes written, or -1 if a number is not finite.</returns>
    public static int FormatPairs<TArrays>(TArrays arrays, int start, Span<byte> destination, out int read)
        where TArrays : struct, INumberArrays
        => Uses512 ? FormatPairs512(arrays, start, destination, out read)
            : AdvSimd.Arm64.IsSupported ? FormatPairsNeon(arrays, start, destination, out read)
            : FormatPairs256(arrays, start, destination, out read);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatPairs512<TArrays>(TArrays arrays, int start, Span<byte> destination, out int read)
        where TArrays : struct, INumberArrays
    {
        // The first number of a pair comes after a bracket.
        Vector512<ulong> others = Vector512.Create(Others) ^ Vector512.Create(FirstOfPair, 0, FirstOfPair, 0, FirstOfPair, 0, FirstOfPair, 0);
        int written = 0;
        read = 0;
        while (destination.Length - written >= Room && arrays.TryGetPairs(start + read, out Vector256<double> two, out Vector256<double> next))
        {
            Vector512<double> pairs = Vector512.Create(two, next);
            uint good = Convert(pairs.AsUInt64(), others, out Vector512<byte> n02, out Vector512<byte> n13, out Vector512<byte> n46, out Vector512<byte> n57, out ulong layouts, out ulong lengths);
            if (good == 0xFF)
            {
                written += Put(n02, n13, n46, n57, DoubleLayouts, layouts, lengths, 8, isPairs: true, destination.Slice(written, Room));
            }
            else
            {
                var numbers = new Eight(n02, n13, n46, n57, layouts, lengths);
                for (int i = 0; i < 8; i++)
                {
                    if (!TryPut(in numbers, good, i, pairs[i], (i & 1) == 0 ? (byte)'[' : (byte)',', destination.Slice(written), out int length))
                    {
                        return -1;
                    }
                    written += length;
                    if ((i & 1) != 0)
                    {
                        destination[written++] = (byte)']';
                        destination[written++] = (byte)',';
                    }
                }
            }
            read += 4;
        }
        return written;
    }

    /// <summary>The digits of eight doubles, and where they go.</summary>
    /// <returns>A bit for each number that is there.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Convert(Vector512<ulong> bits, Vector512<ulong> others,
        out Vector512<byte> n02, out Vector512<byte> n13, out Vector512<byte> n46, out Vector512<byte> n57, out ulong layouts, out ulong lengths)
    {
        Vector512<ulong> sign = bits >>> 63;
        Vector512<ulong> magnitude = bits & Vector512.Create(long.MaxValue).AsUInt64();
        Vector512<ulong> mantissa = magnitude & Vector512.Create((1UL << 52) - 1);
        Vector512<ulong> c = mantissa | Vector512.Create(1UL << 52);
        Vector512<ulong> minusQ = Vector512.Create(1023UL + 52) - (magnitude >>> 52);

        // e = -k, and 2^q x 10^e = power x 2^(shift - 64), with shift in [3, 7].
        Vector512<ulong> e = (Multiply(minusQ, 78913) + Vector512.Create((1UL << 18) - 1)) >>> 18;
        Vector512<ulong> shift = Vector512.Create(4UL) + e + (Multiply(e, 1217359) >>> 19) - minusQ;
        Vector512<ulong> power = Vector512.ConditionalSelect(Vector512.LessThan(e, Vector512.Create(16UL)),
            Avx512F.PermuteVar8x64x2(PowersOfFive0, e, PowersOfFive8), Avx512F.PermuteVar8x64(PowersOfFive16, e));

        // The product of 60 and 61 bits, from those of their halves.
        Vector512<ulong> scaled = Avx512F.ShiftLeftLogicalVariable(c, shift);
        Vector512<ulong> scaledHigh = scaled >>> 32, powerHigh = power >>> 32;
        Vector512<ulong> low = Multiply(scaled, power), middle = Multiply(scaled, powerHigh), other = Multiply(scaledHigh, power);
        Vector512<ulong> half32 = Vector512.Create((ulong)uint.MaxValue);
        Vector512<ulong> sum = (low >>> 32) + (middle & half32) + other;
        Vector512<ulong> integer = Multiply(scaledHigh, powerHigh) + (middle >>> 32) + (sum >>> 32);
        Vector512<ulong> fraction = (sum << 32) | (low & half32);

        Divide(integer, out Vector512<ulong> first, out Vector512<ulong> rest);
        Vector512<ulong> tens = Multiply(Multiply(rest, 0xCCCCCCCD) >>> 35, 10);
        Vector512<ulong> digit = rest - tens;

        // As DoubleFormatter.TryShortest, in units of 2^-60.
        Vector512<ulong> isPowerOfTwo = Vector512.Equals(mantissa, Vector512<ulong>.Zero);
        Vector512<ulong> above = (digit << 60) | (fraction >>> 4);
        Vector512<ulong> half = Avx512F.ShiftLeftLogicalVariable(power >>> 2, shift - Vector512.Create(3UL));
        Vector512<ulong> halfBelow = Vector512.ConditionalSelect(isPowerOfTwo, half >>> 1, half);
        Vector512<ulong> ten = Vector512.Create(10UL << 60);
        Vector512<ulong> down = Vector512.LessThan(above, halfBelow), up = Vector512.GreaterThan(above + half, ten);
        Vector512<ulong> toInteger = ~(down | up);
        Vector512<ulong> undecided = Vector512.Equals(above, halfBelow) | Vector512.Equals(above + half, ten)
            | (toInteger & (isPowerOfTwo | Vector512.Equals(fraction, Vector512.Create(1UL << 63))));
        rest = tens + (toInteger & (digit + (fraction >>> 63))) + (up & Vector512.Create(10UL));
        Vector512<ulong> more = Vector512.Equals(rest, Vector512.Create(100_000_000UL));
        rest = Vector512.AndNot(rest, more);
        first -= more;

        // 17 digits: one, eight and eight. The first one may be 0, and the second one is not then.
        Vector512<ulong> top = Multiply(first, 0xABCC7712) >>> 58;
        first -= Multiply(top, 100_000_000);
        Vector512<ulong> isShort = Vector512.Equals(top, Vector512<ulong>.Zero) & Vector512<ulong>.One;
        Vector512<ulong> firstDigits = EightDigits(first), restDigits = EightDigits(rest);
        Vector512<ulong> zeros = (Avx512CD.LeadingZeroCount(restDigits) >>> 3)
            + (Vector512.Equals(restDigits, Vector512<ulong>.Zero) & (Avx512CD.LeadingZeroCount(firstDigits) >>> 3));
        Vector512<long> length = (Vector512.Create(17UL) - isShort - zeros).AsInt64();
        Vector512<long> scale = (Vector512.Create(17UL) - isShort - e).AsInt64();

        Vector512<ulong> layout = (((e << 1) + isShort) << 1) + sign;
        Vector512<ulong> bytes = Length(length, scale) + sign;
        // From 2^53 on, minusQ is negative and e, computed on its low half, far beyond the table.
        Vector512<ulong> usual = Vector512.AndNot(Vector512.LessThan(layout, Vector512.Create(ZeroDouble - 2)), undecided);
        Vector512<ulong> isZero = Vector512.Equals(magnitude, Vector512<ulong>.Zero);
        layout = Vector512.ConditionalSelect(isZero, Vector512.Create(ZeroDouble) + sign, layout);
        bytes = Vector512.ConditionalSelect(isZero, Vector512.Create(2UL) + sign, bytes);

        Arrange(firstDigits, restDigits, top | others, out n02, out n13, out n46, out n57);
        layouts = Bytes(layout);
        lengths = Bytes(bytes);
        return (uint)(usual | isZero).ExtractMostSignificantBits();
    }

    /// <summary>One of the numbers if its bit is set, another one if not. False if it is not finite.</summary>
    private static bool TryPut(in Eight numbers, uint good, int i, double value, byte before, Span<byte> destination, out int length)
    {
        if ((good >> i & 1) != 0)
        {
            Vector512<byte> two = (i & 5) switch { 0 => numbers.N02, 1 => numbers.N13, 4 => numbers.N46, _ => numbers.N57 };
            Put((i & 2) == 0 ? two.GetLower() : two.GetUpper(), DoubleLayouts, numbers.Layouts >> (8 * i), destination);
            length = (byte)(numbers.Lengths >> (8 * i));
            return true;
        }
        if (!double.IsFinite(value))
        {
            length = 0;
            return false;
        }
        destination[0] = before;
        length = 1 + DoubleFormatter.Format(value, destination.Slice(1));
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatFloats<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        ReadOnlySpan<ulong> layouts = FloatLayouts;
        int written = 0;
        while (!values.IsEmpty)
        {
            int count = Math.Min(values.Length, 8);
            Vector512<ulong> bits = Avx512F.ConvertToVector512UInt64(Load32(values, count));
            Vector512<ulong> sign = bits >>> 31;
            Vector512<ulong> magnitude = bits & Vector512.Create(0x7FFF_FFFFUL);
            Vector512<ulong> mantissa = magnitude & Vector512.Create((1UL << 23) - 1);
            Vector512<ulong> c = mantissa | Vector512.Create(1UL << 23);
            Vector512<ulong> minusQ = Vector512.Create(127UL + 23) - (magnitude >>> 23);

            // As for doubles, with a power of 29 bits: one product.
            Vector512<ulong> e = (Multiply(minusQ, 78913) + Vector512.Create((1UL << 18) - 1)) >>> 18;
            Vector512<ulong> shift = Vector512.Create(4UL) + e + (Multiply(e, 1217359) >>> 19) - minusQ;
            Vector512<ulong> power = Avx512F.PermuteVar8x64x2(PowersOfFive0, e, PowersOfFive8) >>> 32;
            Vector512<ulong> product = Avx512F.Multiply(Avx512F.ShiftLeftLogicalVariable(c, shift).AsUInt32(), power.AsUInt32());
            Vector512<ulong> integer = product >>> 32;
            Vector512<ulong> tens = Multiply(Multiply(integer, 0xCCCCCCCD) >>> 35, 10);

            // In units of 2^-32.
            Vector512<ulong> isPowerOfTwo = Vector512.Equals(mantissa, Vector512<ulong>.Zero);
            Vector512<ulong> above = product - (tens << 32);
            Vector512<ulong> half = Avx512F.ShiftLeftLogicalVariable(power, shift - Vector512<ulong>.One);
            Vector512<ulong> halfBelow = Vector512.ConditionalSelect(isPowerOfTwo, half >>> 1, half);
            Vector512<ulong> ten = Vector512.Create(10UL << 32);
            Vector512<ulong> down = Vector512.LessThan(above, halfBelow), up = Vector512.GreaterThan(above + half, ten);
            Vector512<ulong> toInteger = ~(down | up);
            Vector512<ulong> rounded = (above + Vector512.Create(1UL << 31)) >>> 32;
            Vector512<ulong> undecided = Vector512.Equals(above, halfBelow) | Vector512.Equals(above + half, ten)
                | (toInteger & (isPowerOfTwo | Vector512.Equals(above & Vector512.Create((ulong)uint.MaxValue), Vector512.Create(1UL << 31))));
            Vector512<ulong> digits = tens + (toInteger & rounded) + (up & Vector512.Create(10UL));

            // 9 digits: one and eight. The first one, or two, may be 0.
            Vector512<ulong> hundredMillion = Vector512.Create(100_000_000UL);
            Vector512<ulong> top = Vector512.GreaterThanOrEqual(digits, hundredMillion);
            Vector512<ulong> missing = Vector512.Create(2UL) + top + Vector512.GreaterThanOrEqual(digits, Vector512.Create(10_000_000UL));
            Vector512<ulong> restDigits = EightDigits(digits - (top & hundredMillion));
            Vector512<long> length = (Vector512.Create(9UL) - missing - (Avx512CD.LeadingZeroCount(restDigits) >>> 3)).AsInt64();
            Vector512<long> scale = (Vector512.Create(9UL) - missing - e).AsInt64();

            Vector512<ulong> layout = (((e << 1) + e + missing) << 1) + sign;
            Vector512<ulong> bytes = Length(length, scale) + sign;
            Vector512<ulong> usual = Vector512.AndNot(Vector512.GreaterThan(scale, Vector512.Create(-4L)).AsUInt64(), undecided);
            Vector512<ulong> isZero = Vector512.Equals(magnitude, Vector512<ulong>.Zero);
            layout = Vector512.ConditionalSelect(isZero, Vector512.Create(ZeroFloat) + sign, layout);
            bytes = Vector512.ConditionalSelect(isZero, Vector512.Create(2UL) + sign, bytes);

            Vector512<ulong> characters = (top & Vector512<ulong>.One) | Vector512.Create(Others);
            restDigits |= Vector512.Create((byte)'0').AsUInt64();
            Vector512<byte> even = Avx512F.UnpackLow(restDigits, characters).AsByte(), odd = Avx512F.UnpackHigh(restDigits, characters).AsByte();
            ulong allLayouts = Bytes(layout), allLengths = Bytes(bytes);
            uint good = (uint)(usual | isZero).ExtractMostSignificantBits();
            if (good == 0xFF)
            {
                written += Put(even, odd, layouts, allLayouts, allLengths, count, destination.Slice(written, Room));
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    Span<byte> place = destination.Slice(written);
                    if ((good >> i & 1) != 0)
                    {
                        Vector512<byte> four = (i & 1) == 0 ? even : odd;
                        Vector256<byte> two = i < 4 ? four.GetLower() : four.GetUpper();
                        Put((i & 2) == 0 ? two.GetLower() : two.GetUpper(), layouts, allLayouts >> (8 * i), place);
                        written += (byte)(allLengths >> (8 * i));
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
    }

    /// <summary>For <see cref="long"/> and <see cref="ulong"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatLongs<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        int written = 0;
        while (!values.IsEmpty)
        {
            int count = Math.Min(values.Length, 8);
            Vector512<ulong> bits = Load64(values, count);
            Vector512<ulong> sign = typeof(T) == typeof(long) ? bits >>> 63 : Vector512<ulong>.Zero;
            Vector512<ulong> magnitude = typeof(T) == typeof(long) ? Vector512.Abs(bits.AsInt64()).AsUInt64() : bits;

            // 16 digits, from two halves of eight. The others are written alone.
            if (Vector512.LessThanAll(magnitude, Vector512.Create(10_000_000_000_000_000UL)))
            {
                Divide(magnitude, out Vector512<ulong> first, out Vector512<ulong> rest);
                Vector512<ulong> firstDigits = EightDigits(first), restDigits = EightDigits(rest);
                Vector512<ulong> zeros = Vector512.ConditionalSelect(Vector512.Equals(firstDigits, Vector512<ulong>.Zero),
                    Vector512.Create(8UL) + ZerosBefore(restDigits), ZerosBefore(firstDigits));
                Arrange(firstDigits, restDigits, Vector512.Create(Others), out Vector512<byte> n02, out Vector512<byte> n13, out Vector512<byte> n46, out Vector512<byte> n57);
                written += Put(n02, n13, n46, n57, LongLayouts, Bytes((zeros << 1) + sign), Bytes(Vector512.Create(17UL) - zeros + sign), count, isPairs: false, destination.Slice(written, Room));
            }
            else
            {
                foreach (T value in values.Slice(0, count))
                {
                    Span<byte> place = destination.Slice(written);
                    place[0] = (byte)',';
                    place[1] = (byte)'-'; // written over when there is no sign
                    int start = T.IsNegative(value) ? 2 : 1;
                    ulong number = ulong.CreateTruncating(value);
                    written += start + ValueFormatter.WriteInteger(start == 2 ? 0 - number : number, place.Slice(start));
                }
            }
            values = values.Slice(count);
        }
        return written;
    }

    /// <summary>Lays out eight numbers and returns the length of the first <paramref name="count"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Put(Vector512<byte> n02, Vector512<byte> n13, Vector512<byte> n46, Vector512<byte> n57, ReadOnlySpan<ulong> table, ulong layouts, ulong lengths, int count, bool isPairs, Span<byte> destination)
    {
        // Those past the count have no length.
        lengths &= ulong.MaxValue >> (64 - (8 * count));
        int at = 0;
        Put(n02.GetLower(), table, layouts, destination);
        at += (byte)lengths;
        Put(n13.GetLower(), table, layouts >> 8, destination.Slice(at));
        at += (byte)(lengths >> 8);
        at += isPairs ? Close(destination.Slice(at)) : 0;
        Put(n02.GetUpper(), table, layouts >> 16, destination.Slice(at));
        at += (byte)(lengths >> 16);
        Put(n13.GetUpper(), table, layouts >> 24, destination.Slice(at));
        at += (byte)(lengths >> 24);
        at += isPairs ? Close(destination.Slice(at)) : 0;
        Put(n46.GetLower(), table, layouts >> 32, destination.Slice(at));
        at += (byte)(lengths >> 32);
        Put(n57.GetLower(), table, layouts >> 40, destination.Slice(at));
        at += (byte)(lengths >> 40);
        at += isPairs ? Close(destination.Slice(at)) : 0;
        Put(n46.GetUpper(), table, layouts >> 48, destination.Slice(at));
        at += (byte)(lengths >> 48);
        Put(n57.GetUpper(), table, layouts >> 56, destination.Slice(at));
        at += (int)(lengths >> 56);
        return at + (isPairs ? Close(destination.Slice(at)) : 0);
    }

    /// <summary>Writes the end of a pair.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Close(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, ']' | (',' << 8));
        return 2;
    }

    /// <summary>The same with characters of 16 bytes each.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Put(Vector512<byte> even, Vector512<byte> odd, ReadOnlySpan<ulong> layouts, ulong allLayouts, ulong allLengths, int count, Span<byte> destination)
    {
        allLengths &= ulong.MaxValue >> (64 - (8 * count));
        int at = 0;
        Put(even.GetLower().GetLower(), layouts, allLayouts, destination);
        at += (byte)allLengths;
        Put(odd.GetLower().GetLower(), layouts, allLayouts >> 8, destination.Slice(at));
        at += (byte)(allLengths >> 8);
        Put(even.GetLower().GetUpper(), layouts, allLayouts >> 16, destination.Slice(at));
        at += (byte)(allLengths >> 16);
        Put(odd.GetLower().GetUpper(), layouts, allLayouts >> 24, destination.Slice(at));
        at += (byte)(allLengths >> 24);
        Put(even.GetUpper().GetLower(), layouts, allLayouts >> 32, destination.Slice(at));
        at += (byte)(allLengths >> 32);
        Put(odd.GetUpper().GetLower(), layouts, allLayouts >> 40, destination.Slice(at));
        at += (byte)(allLengths >> 40);
        Put(even.GetUpper().GetUpper(), layouts, allLayouts >> 48, destination.Slice(at));
        at += (byte)(allLengths >> 48);
        Put(odd.GetUpper().GetUpper(), layouts, allLayouts >> 56, destination.Slice(at));
        return at + (int)(allLengths >> 56);
    }

    /// <summary>Lays out one number: <paramref name="layout"/> is in its low byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Vector256<byte> characters, ReadOnlySpan<ulong> layouts, ulong layout, Span<byte> destination)
        => Avx512Vbmi.VL.PermuteVar32x8(characters, Vector256.Create(layouts.Slice((byte)layout * 4, 4)).AsByte()).CopyTo(destination);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(Vector128<byte> characters, ReadOnlySpan<ulong> layouts, ulong layout, Span<byte> destination)
        => Ssse3.Shuffle(characters, Vector128.Create(layouts.Slice((byte)layout * 2, 2)).AsByte()).CopyTo(destination);

    /// <summary>The bytes of a comma and of a number of <paramref name="digits"/> digits, the point after <paramref name="scale"/> of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Length(Vector512<long> digits, Vector512<long> scale)
    {
        // ddd or ddd000, d.ddd, and 0.000ddd.
        Vector512<long> zeros = Vector512.Max(Vector512<long>.One - scale, Vector512<long>.Zero);
        return Vector512.ConditionalSelect(Vector512.GreaterThan(digits, scale), digits + zeros + Vector512.Create(2L), scale + Vector512<long>.One).AsUInt64();
    }

    /// <summary>The low half of each lane by <paramref name="factor"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Multiply(Vector512<ulong> lanes, uint factor) => Avx512F.Multiply(lanes.AsUInt32(), Vector512.Create((ulong)factor).AsUInt32());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Multiply(Vector512<ulong> left, Vector512<ulong> right) => Avx512F.Multiply(left.AsUInt32(), right.AsUInt32());

    /// <summary>The eight digits of each lane, the first one in its lowest byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> EightDigits(Vector512<ulong> values)
    {
        Vector512<ulong> tenThousands = Multiply(values, 0xD1B71759) >>> 45;
        Vector512<ushort> halves = (tenThousands | ((values - Multiply(tenThousands, 10_000)) << 32)).AsUInt16();
        Vector512<ushort> hundreds = Avx512BW.MultiplyHigh(halves, Vector512.Create((ushort)5243)) >>> 3;
        Vector512<ushort> pairs = (hundreds.AsUInt32() | ((halves - (hundreds * 100)).AsUInt32() << 16)).AsUInt16();
        Vector512<ushort> tens = Avx512BW.MultiplyHigh(pairs, Vector512.Create((ushort)6554));
        return (tens | ((pairs - (tens * 10)) << 8)).AsUInt64();
    }

    /// <summary>The digits of each lane that are zeros before another one, at most 7.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> ZerosBefore(Vector512<ulong> digits)
    {
        Vector512<ulong> lowest = digits & (Vector512<ulong>.Zero - digits);
        return Vector512.Min((Vector512.Create(63UL) - Avx512CD.LeadingZeroCount(lowest)) >>> 3, Vector512.Create(7UL));
    }

    /// <summary>Divides each lane, below 2^54, by 10^8.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Divide(Vector512<ulong> value, out Vector512<ulong> quotient, out Vector512<ulong> remainder)
    {
        // The quotient of the doubles, rounded down a little too much, is that one or one less.
        Vector512<ulong> unit = Vector512.Create(100_000_000UL);
        Vector512<ulong> guess = Vector512.ConvertToUInt64Native(Vector512.ConvertToDouble(value) * Vector512.Create(0.99999999999999e-8));
        Vector512<ulong> rest = value - Multiply(guess, 100_000_000);
        Vector512<ulong> more = Vector512.GreaterThanOrEqual(rest, unit);
        remainder = rest - (more & unit);
        quotient = guess - more;
    }

    /// <summary>
    /// The characters of each number: the 16 digits, then the <paramref name="others"/>.
    /// Numbers 0 and 2 are in the first register, 1 and 3 in the second, and so on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Arrange(Vector512<ulong> first, Vector512<ulong> rest, Vector512<ulong> others, out Vector512<byte> n02, out Vector512<byte> n13, out Vector512<byte> n46, out Vector512<byte> n57)
    {
        Vector512<ulong> ascii = Vector512.Create((byte)'0').AsUInt64();
        Vector512<ulong> even = Avx512F.UnpackLow(first, rest) | ascii, odd = Avx512F.UnpackHigh(first, rest) | ascii;
        n02 = Avx512F.PermuteVar8x64x2(even, Vector512.Create(0UL, 1, 8, 8, 2, 3, 10, 10), others).AsByte();
        n13 = Avx512F.PermuteVar8x64x2(odd, Vector512.Create(0UL, 1, 9, 9, 2, 3, 11, 11), others).AsByte();
        n46 = Avx512F.PermuteVar8x64x2(even, Vector512.Create(4UL, 5, 12, 12, 6, 7, 14, 14), others).AsByte();
        n57 = Avx512F.PermuteVar8x64x2(odd, Vector512.Create(4UL, 5, 13, 13, 6, 7, 15, 15), others).AsByte();
    }

    /// <summary>The low byte of each lane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Bytes(Vector512<ulong> lanes) => Avx512F.ConvertToVector128Byte(lanes).AsUInt64().ToScalar();

    /// <summary>The first <paramref name="count"/> numbers of 64 bits, at most eight, then zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<ulong> Load64<T>(ReadOnlySpan<T> values, int count)
    {
        if (count == 8)
        {
            return Vector512.Create(values).AsUInt64();
        }
        return count >= 4
            ? Vector512.Create(Vector256.Create(values), LoadFew(values.Slice(4))).AsUInt64()
            : Vector512.Create(LoadFew(values), Vector256<T>.Zero).AsUInt64();

        static Vector256<T> LoadFew(ReadOnlySpan<T> values) => values.Length switch
        {
            0 => Vector256<T>.Zero,
            1 => Vector256.CreateScalar(values[0]),
            2 => Vector256.Create(Vector128.Create(values), Vector128<T>.Zero),
            _ => Vector256.Create(Vector128.Create(values), Vector128.CreateScalar(values[2])),
        };
    }

    /// <summary>The first <paramref name="count"/> numbers of 32 bits, at most eight, then zeros.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Load32<T>(ReadOnlySpan<T> values, int count)
    {
        if (count == 8)
        {
            return Vector256.Create(values).AsUInt32();
        }
        return count >= 4
            ? Vector256.Create(Vector128.Create(values), LoadFew(values.Slice(4))).AsUInt32()
            : Vector256.Create(LoadFew(values), Vector128<T>.Zero).AsUInt32();

        static Vector128<T> LoadFew(ReadOnlySpan<T> values) => values.Length switch
        {
            0 => Vector128<T>.Zero,
            1 => Vector128.CreateScalar(values[0]),
            2 => Vector128.CreateScalar(values[0]).WithElement(1, values[1]),
            _ => Vector128.CreateScalar(values[0]).WithElement(1, values[1]).WithElement(2, values[2]),
        };
    }

    /// <summary>5^e for e in [0, 7], then [8, 15] and [16, 20], moved up to 61 bits.</summary>
    private static Vector512<ulong> PowersOfFive0
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(
            0x1000000000000000UL, 0x1400000000000000, 0x1900000000000000, 0x1F40000000000000, 0x1388000000000000, 0x186A000000000000, 0x1E84800000000000, 0x1312D00000000000);
    }

    private static Vector512<ulong> PowersOfFive8
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(
            0x17D7840000000000UL, 0x1DCD650000000000, 0x12A05F2000000000, 0x174876E800000000, 0x1D1A94A200000000, 0x12309CE540000000, 0x16BCC41E90000000, 0x1C6BF52634000000);
    }

    private static Vector512<ulong> PowersOfFive16
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Vector512.Create(
            0x11C37937E0800000UL, 0x16345785D8A00000, 0x1BC16D674EC80000, 0x1158E460913D0000, 0x15AF1D78B58C4000, 0, 0, 0);
    }
}
