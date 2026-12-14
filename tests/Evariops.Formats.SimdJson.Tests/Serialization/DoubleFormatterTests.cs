using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>The double formatter (Ryu) against <c>double.TryFormat</c>: the same bytes for every double tried.</summary>
public class DoubleFormatterTests
{
    private static void AssertSame(double value)
    {
        Span<byte> expected = stackalloc byte[64];
        Span<byte> actual = stackalloc byte[DoubleFormatter.BufferLength];
        value.TryFormat(expected, out int expectedLength, default, CultureInfo.InvariantCulture);
        int actualLength = DoubleFormatter.Format(value, actual);
        if (!actual.Slice(0, actualLength).SequenceEqual(expected.Slice(0, expectedLength)))
        {
            Assert.Fail($"{BitConverter.DoubleToInt64Bits(value):X16}: expected {Encoding.UTF8.GetString(expected.Slice(0, expectedLength))}, got {Encoding.UTF8.GetString(actual.Slice(0, actualLength))}");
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
