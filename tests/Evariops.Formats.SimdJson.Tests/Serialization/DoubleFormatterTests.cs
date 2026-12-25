using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// The double and float formatter against <c>TryFormat</c>: the same bytes for every number tried, alone and among eight
/// where the CPU writes them together.
/// </summary>
public sealed class DoubleFormatterTests : IDisposable
{
    private readonly double[] _doubles = new double[8];
    private readonly float[] _floats = new float[8];
    private int _doubleCount;
    private int _floatCount;

    /// <summary>The last numbers: fewer than eight.</summary>
    public void Dispose()
    {
        AssertSameTogether(_doubles.AsSpan(0, _doubleCount));
        AssertSameTogether(_floats.AsSpan(0, _floatCount));
    }

    private static void AssertSameTogether(ReadOnlySpan<double> values)
    {
        if (!NumberArrayFormatter.IsSupported || values.IsEmpty)
        {
            return;
        }
        Span<byte> expected = stackalloc byte[256];
        Span<byte> actual = stackalloc byte[NumberArrayFormatter.Room];
        int length = 0;
        foreach (double value in values)
        {
            expected[length++] = (byte)',';
            value.TryFormat(expected.Slice(length), out int written, default, CultureInfo.InvariantCulture);
            length += written;
        }
        int actualLength = NumberArrayFormatter.Format(values, actual);
        if (!expected.Slice(0, length).SequenceEqual(actual.Slice(0, Math.Max(actualLength, 0))))
        {
            Assert.Fail($"expected {Encoding.UTF8.GetString(expected.Slice(0, length))}, got {Encoding.UTF8.GetString(actual.Slice(0, Math.Max(actualLength, 0)))}");
        }
    }

    private static void AssertSameTogether(ReadOnlySpan<float> values)
    {
        if (!NumberArrayFormatter.IsSupported || values.IsEmpty)
        {
            return;
        }
        Span<byte> expected = stackalloc byte[256];
        Span<byte> actual = stackalloc byte[NumberArrayFormatter.Room];
        int length = 0;
        foreach (float value in values)
        {
            expected[length++] = (byte)',';
            value.TryFormat(expected.Slice(length), out int written, default, CultureInfo.InvariantCulture);
            length += written;
        }
        int actualLength = NumberArrayFormatter.Format(values, actual);
        if (!expected.Slice(0, length).SequenceEqual(actual.Slice(0, Math.Max(actualLength, 0))))
        {
            Assert.Fail($"expected {Encoding.UTF8.GetString(expected.Slice(0, length))}, got {Encoding.UTF8.GetString(actual.Slice(0, Math.Max(actualLength, 0)))}");
        }
    }

    private void AssertSame(double value)
    {
        Span<byte> expected = stackalloc byte[64];
        Span<byte> actual = stackalloc byte[DoubleFormatter.BufferLength];
        value.TryFormat(expected, out int expectedLength, default, CultureInfo.InvariantCulture);
        int actualLength = DoubleFormatter.Format(value, actual);
        if (!actual.Slice(0, actualLength).SequenceEqual(expected.Slice(0, expectedLength)))
        {
            Assert.Fail($"{BitConverter.DoubleToInt64Bits(value):X16}: expected {Encoding.UTF8.GetString(expected.Slice(0, expectedLength))}, got {Encoding.UTF8.GetString(actual.Slice(0, actualLength))}");
        }
        _doubles[_doubleCount++] = value;
        if (_doubleCount == _doubles.Length)
        {
            AssertSameTogether(_doubles);
            _doubleCount = 0;
        }
    }

    private void AssertSame(float value)
    {
        Span<byte> expected = stackalloc byte[64];
        Span<byte> actual = stackalloc byte[DoubleFormatter.BufferLength];
        value.TryFormat(expected, out int expectedLength, default, CultureInfo.InvariantCulture);
        int actualLength = DoubleFormatter.Format(value, actual);
        if (!actual.Slice(0, actualLength).SequenceEqual(expected.Slice(0, expectedLength)))
        {
            Assert.Fail($"{BitConverter.SingleToInt32Bits(value):X8}: expected {Encoding.UTF8.GetString(expected.Slice(0, expectedLength))}, got {Encoding.UTF8.GetString(actual.Slice(0, actualLength))}");
        }
        _floats[_floatCount++] = value;
        if (_floatCount == _floats.Length)
        {
            AssertSameTogether(_floats);
            _floatCount = 0;
        }
    }

    [Fact]
    public void Special_values()
    {
        double[] values =
        [
            0, -0.0, 1, -1, 0.1, 0.2, 0.3, 1.0 / 3, 2.0 / 3, 10, 100, 1e14, 1e15, 1e16, 1e17, 1e21, 1e22, 1e23, 123456789012345,
            1234567890123456, 12345678901234567, 0.001, 0.0001, 0.00001, 0.000123, 1.5e-5, 5e-324, -5e-324, 1e-323,
            2.2250738585072009e-308, 2.2250738585072014e-308, 1.7976931348623157e308, -1.7976931348623157e308,
            9007199254740991, 9007199254740992, 9007199254740993, 4.35, 0.035, 2.5, 1.1, 299792458, 6.02214076e23,
            1.602176634e-19, Math.PI, Math.E, 1e-7, 1e-6, 1e-5, 0.5, 0.25, 0.125, 1e300, 1e-300, 4294967296, 18446744073709551616.0,
            9.999999999999999e22, 1e15 + 0.3, 123.456, 1e100, 1e-100, double.Epsilon, double.MaxValue, double.MinValue,
        ];
        foreach (double value in values)
        {
            AssertSame(value);
            AssertSame((float)value is float f && float.IsFinite(f) ? f : 0);
        }
    }

    [Fact]
    public void Floats_of_every_exponent()
    {
        // All the floats take minutes: the first and last ones of each exponent, and one in 1,009 of the others.
        for (uint exponent = 0; exponent < 255; exponent++)
        {
            for (uint mantissa = 0; mantissa < 1 << 23; mantissa += mantissa is < 300 or >= (1 << 23) - 300 ? 1u : 1009u)
            {
                AssertSame(BitConverter.UInt32BitsToSingle((exponent << 23) | mantissa));
            }
            AssertSame(BitConverter.UInt32BitsToSingle((1u << 31) | (exponent << 23) | exponent));
        }
    }

    [Fact]
    public void Every_length_at_every_scale()
    {
        // 1 to 17 digits with the point anywhere: each layout, and each edge between two of them.
        var random = new Random(2028);
        for (int digits = 1; digits <= 17; digits++)
        {
            for (int scale = -8; scale <= 24; scale++)
            {
                for (int i = 0; i < 100; i++)
                {
                    long mantissa = random.NextInt64((long)Math.Pow(10, digits - 1), (long)Math.Pow(10, digits));
                    string text = $"{(i % 2 == 0 ? "-" : "")}{mantissa}e{scale - digits}";
                    AssertSame(double.Parse(text, CultureInfo.InvariantCulture));
                    AssertSame(float.Parse(text, CultureInfo.InvariantCulture));
                }
            }
        }
    }

    [Fact]
    public void Values_halfway_between_two_decimals()
    {
        // Few bits after the point: the fraction is exactly a half, or the edge of the interval a multiple of ten.
        var random = new Random(2029);
        for (int bits = 1; bits <= 12; bits++)
        {
            for (int i = 0; i < 20_000; i++)
            {
                AssertSame(Math.ScaleB(random.NextInt64(1L << 52, 1L << 53), -bits));
                AssertSame(Math.ScaleB(random.NextInt64(1L << 52, 1L << 53), bits));
                AssertSame(MathF.ScaleB(random.Next(1 << 23, 1 << 24), -bits));
                AssertSame(MathF.ScaleB(random.Next(1 << 23, 1 << 24), bits));
            }
        }
    }

    [Fact]
    public void Powers_of_two_and_ten_and_their_neighbours()
    {
        for (int e = -1074; e <= 1023; e++)
        {
            double power = Math.ScaleB(1, e);
            AssertSame(power);
            AssertSame(Math.BitIncrement(power));
            AssertSame(Math.BitDecrement(power));
        }
        for (int e = -323; e <= 308; e++)
        {
            double power = double.Parse("1e" + e.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            AssertSame(power);
            AssertSame(Math.BitIncrement(power));
            AssertSame(Math.BitDecrement(power));
            AssertSame(-power);
        }
    }

    [Fact]
    public void Numbers_of_few_decimals_and_their_neighbours()
    {
        // Up to 10 decimals, of every size up to the limits of the short way: each number, then those that only look like it.
        var random = new Random(2034);
        for (int i = 0; i < 300_000; i++)
        {
            int decimals = i % 11;
            long digits = random.NextInt64((long)Math.Pow(10, random.Next(1, 18)));
            double value = digits / Math.Pow(10, decimals);
            AssertSame(value);
            AssertSame(-Math.BitIncrement(value));
            AssertSame(Math.BitDecrement(value));
            float single = (float)(digits % 10_000_000 / Math.Pow(10, decimals));
            AssertSame(-single);
            AssertSame(MathF.BitIncrement(single));
            AssertSame(MathF.BitDecrement(single));
        }
        for (int tenThousandths = -200; tenThousandths <= 200; tenThousandths++)
        {
            foreach (double edge in (ReadOnlySpan<double>)[1e7, 1 << 20, 1e-4, 0])
            {
                AssertSame(edge + (tenThousandths / 1e4));
                AssertSame(edge + (tenThousandths / 1e8));
                AssertSame((float)(edge + (tenThousandths / 1e4)));
                AssertSame((float)(edge + (tenThousandths / 1e8)));
            }
        }
    }

    [Fact]
    public void Random_bit_patterns()
    {
        var random = new Random(2026);
        for (int i = 0; i < 2_000_000; i++)
        {
            double value = BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue));
            if (double.IsFinite(value))
            {
                AssertSame(value);
            }
        }
    }

    [Fact]
    public void Random_short_decimals_and_integers()
    {
        var random = new Random(2027);
        for (int i = 0; i < 500_000; i++)
        {
            int digits = random.Next(1, 18);
            long mantissa = random.NextInt64(1, (long)Math.Pow(10, Math.Min(digits, 17)));
            int exponent = random.Next(-30, 30);
            AssertSame(double.Parse($"{mantissa}e{exponent}", CultureInfo.InvariantCulture));
            AssertSame(random.NextInt64());
            AssertSame(random.Next());
            AssertSame(BitConverter.Int64BitsToDouble(random.NextInt64(1, 1L << 52))); // subnormals
        }
    }
}
