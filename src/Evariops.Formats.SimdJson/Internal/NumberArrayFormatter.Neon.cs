using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;

namespace Evariops.Formats.SimdJson.Internal;

// NEON has two lanes of 64 bits and no product of them, where an ARM64 core makes several such products at once out of vectors:
// the numbers go one at a time. What is left of the vectors is the digits and the layout, which TBL reads from both registers.
//
// Numbers of a few decimals are written faster by DoubleFormatter, which tries that first: they go there once a few of them have
// come in a row. A mix of both kinds does not, since the CPU could not predict which one comes next.
internal static partial class NumberArrayFormatter
{
    /// <summary>The short numbers in a row after which the next one is taken for one.</summary>
    private const int EnoughShort = 4;

    // From these lengths on, comma included, a number has more digits than DoubleFormatter's shorter way takes, or nearly.
    private const int LongDouble = 14;
    private const int LongFloat = 10;

    /// <summary>One more short number in a row, or none. Without a branch.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountShort(int before, int length, int longLength) => (before + 1) & ((length - longLength) >> 31);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatDoublesNeon<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        int written = 0, few = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double value = (double)(object)values[i];
            int length = few >= EnoughShort ? 0 : PutDouble(value, Others, destination.Slice(written, 32));
            if (length == 0 && (length = PutAnother(value, (byte)',', destination.Slice(written))) < 0)
            {
                return -1;
            }
            few = CountShort(few, length, LongDouble);
            written += length;
        }
        return written;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatFloatsNeon<T>(ReadOnlySpan<T> values, Span<byte> destination)
        where T : struct, INumber<T>
    {
        int written = 0, few = 0;
        for (int i = 0; i < values.Length; i++)
        {
            float value = (float)(object)values[i];
            int length = few >= EnoughShort ? 0 : PutFloat(value, destination.Slice(written, 16));
            if (length == 0 && (length = PutAnother(value, destination.Slice(written))) < 0)
            {
                return -1;
            }
            few = CountShort(few, length, LongFloat);
            written += length;
        }
        return written;
    }

    /// <summary><see cref="FormatPairs"/>, one at a time, as many as there is room for.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int FormatPairsNeon<TArrays>(TArrays arrays, int start, Span<byte> destination, out int read)
        where TArrays : struct, INumberArrays
    {
        int written = 0, few = 0;
        read = 0;
        while (destination.Length - written >= RoomOfFour && arrays.TryGetPair(start + read, out double first, out double second))
        {
            int length = few >= EnoughShort ? 0 : PutDouble(first, Others ^ FirstOfPair, destination.Slice(written, 32));
            if (length == 0 && (length = PutAnother(first, (byte)'[', destination.Slice(written))) < 0)
            {
                return -1;
            }
            few = CountShort(few, length, LongDouble);
            written += length;
            length = few >= EnoughShort ? 0 : PutDouble(second, Others, destination.Slice(written, 32));
            if (length == 0 && (length = PutAnother(second, (byte)',', destination.Slice(written))) < 0)
            {
                return -1;
            }
            few = CountShort(few, length, LongDouble);
            written += length;
            written += Close(destination.Slice(written));
            read++;
        }
        return written;
    }

    /// <summary>A number that <see cref="PutDouble"/> leaves, after <paramref name="before"/>. Returns its length, or -1 if it is not finite.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PutAnother(double value, byte before, Span<byte> destination)
    {
        if (!double.IsFinite(value))
        {
            return -1;
        }
        destination[0] = before;
        return 1 + DoubleFormatter.Format(value, destination.Slice(1));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PutAnother(float value, Span<byte> destination)
    {
        if (!float.IsFinite(value))
        {
            return -1;
        }
        destination[0] = (byte)',';
        return 1 + DoubleFormatter.Format(value, destination.Slice(1));
    }

    /// <summary>
    /// Writes a double from 0.0001 to 2^53, as <see cref="DoubleFormatter"/> does, where the comparisons are exact.
    /// </summary>
    /// <param name="value">The number.</param>
    /// <param name="others">The characters that are not digits, <see cref="Others"/>: the comma comes first.</param>
    /// <param name="destination">Where to write: 32 bytes.</param>
    /// <returns>The bytes written, 0 for a number to be written another way.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PutDouble(double value, ulong others, Span<byte> destination)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        uint minusQ = 1023 + 52 - ((uint)(bits >> 52) & 0x7FF);   // |value| = c x 2^-minusQ
        ReadOnlySpan<ulong> scales = DoubleScales;
        if (minusQ >= (uint)scales.Length)
        {
            return 0;
        }

        // value x 10^e, of 16 or 17 digits, in one product: neither the scale nor c x 2^11 is rounded.
        ulong unit = scales[(int)minusQ];
        uint e = ((minusQ * 78913) + (1 << 18) - 1) >> 18;
        ulong integer = Math.BigMul((bits << 11) | (1UL << 63), unit, out ulong fraction);

        // As DoubleFormatter.TryShortest, but in units of 2^-59, so that the sums stay below 2^63 and the sign of a difference tells
        // which is larger: up or down looks random, and must not be a branch. A power of two, whose neighbours are not at the same
        // distance, is an integer here, a multiple of ten but for 2^52: both ways give its digits.
        const long Ten = 10L << 59;
        ulong digit = integer - (integer / 10 * 10);
        long above = (long)((digit << 59) | (fraction >> 5)), half = (long)(unit << 5);
        if (above == half || above + half == Ten || fraction == 1UL << 63)
        {
            return 0;
        }
        ulong down = (ulong)((above - half) >> 63), up = (ulong)((Ten - above - half) >> 63);
        ulong digits = integer - digit + ((digit + (fraction >> 63)) & ~(down | up)) + (up & 10);

        // 17 digits: one, eight and eight. The first one may be 0, and the second one is not then.
        uint high = (uint)(digits / 100_000_000), low = (uint)(digits - (high * 100_000_000UL));
        uint top = high / 100_000_000;
        Vector128<byte> text = DoubleFormatter.SixteenDigits(high - (top * 100_000_000), low);
        int zeros = BitOperations.LeadingZeroCount(ByteMask.Of(Vector128.GreaterThan(text, Vector128.Create((byte)'0')))) >> 2;
        int isShort = top == 0 ? 1 : 0;
        int scale = 17 - isShort - (int)e;   // the digits before the point
        if (scale < -3)
        {
            return 0;
        }
        int sign = (int)(bits >> 63);
        ReadOnlySpan<ulong> layout = DoubleLayouts.Slice(4 * ((4 * (int)e) + (2 * isShort) + sign), 4);
        Vector128<byte> more = Vector128.CreateScalar(others + top).AsByte();
        AdvSimd.Arm64.VectorTableLookup((text, more), Vector128.Create(layout).AsByte()).CopyTo(destination);
        AdvSimd.Arm64.VectorTableLookup((text, more), Vector128.Create(layout.Slice(2)).AsByte()).CopyTo(destination.Slice(16));
        return sign + LengthOf(17 - isShort - zeros, scale);
    }

    /// <summary><see cref="PutDouble"/> for a float from 0.0001 to 2^24, after a comma, in 16 bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PutFloat(float value, Span<byte> destination)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value);
        uint minusQ = 127 + 23 - ((bits >> 23) & 0xFF);
        ReadOnlySpan<ulong> scales = FloatScales;
        if (minusQ >= (uint)scales.Length)
        {
            return 0;
        }

        // value x 10^e, of 7 to 9 digits, above a fraction of 32 bits.
        ulong unit = scales[(int)minusQ];
        uint e = ((minusQ * 78913) + (1 << 18) - 1) >> 18;
        uint mantissa = bits & ((1u << 23) - 1);
        ulong product = (mantissa | (1u << 23)) * unit;
        uint fraction = (uint)product;
        uint tens = (uint)(product >> 32) / 10 * 10;
        const long Ten = 10L << 32;
        long above = (long)(product - ((ulong)tens << 32)), half = (long)(unit >> 1);
        // The value below a power of two is closer: only those that are integers here are decided.
        if (above == half || above + half == Ten || fraction == 1u << 31 || (mantissa == 0 && fraction != 0))
        {
            return 0;
        }
        uint down = (uint)((above - half) >> 63), up = (uint)((Ten - above - half) >> 63);
        uint digits = tens + ((uint)((above + (1L << 31)) >> 32) & ~(down | up)) + (up & 10);

        // 9 digits: one and eight. The first one, or two, may be 0.
        uint top = digits >= 100_000_000 ? 1u : 0;
        int missing = 2 - (int)top - (digits >= 10_000_000 ? 1 : 0);
        int scale = 9 - missing - (int)e;
        if (scale < -3)
        {
            return 0;
        }
        ulong text = DoubleFormatter.EightDigits(digits - (top * 100_000_000));
        int zeros = BitOperations.LeadingZeroCount(text ^ AsciiZeros) >> 3;
        int sign = (int)(bits >> 31);
        ReadOnlySpan<ulong> layout = FloatLayouts.Slice(2 * ((6 * (int)e) + (2 * missing) + sign), 2);
        AdvSimd.Arm64.VectorTableLookup(FreshVector.Create(text, Others + top).AsByte(), Vector128.Create(layout).AsByte()).CopyTo(destination);
        return sign + LengthOf(9 - missing - zeros, scale);
    }

    /// <summary>The characters of a number with its comma: its digits, or zeros up to the point; the point and what comes before it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int LengthOf(int digits, int scale)
    {
        // Without a branch, which the JIT makes of conditional expressions.
        int zeros = 1 - scale;
        int withPoint = digits + 2 + (zeros & ~(zeros >> 31));
        int hasFraction = (scale - digits) >> 31;
        return (withPoint & hasFraction) | ((scale + 1) & ~hasFraction);
    }
}
