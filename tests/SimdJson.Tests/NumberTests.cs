using System.Globalization;
using System.Text;

namespace SimdJson.Tests;

public class NumberTests
{
    private static double ParseDouble(SimdJsonParser parser, string number)
    {
        SimdJsonError error = parser.TryParse(Encoding.ASCII.GetBytes("[" + number + "]"), out SimdJsonDocument doc);
        Assert.True(error == SimdJsonError.None, $"{number}: {error}");
        return doc.Root[0].GetDouble();
    }

    private static void AssertSameAsBcl(SimdJsonParser parser, string number)
    {
        double expected = double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(expected))
        {
            // Out of the double range: rejected, like simdjson (the BCL returns infinity).
            Assert.Equal(SimdJsonError.NumberError, parser.TryParse(Encoding.ASCII.GetBytes("[" + number + "]"), out _));
            return;
        }
        double actual = ParseDouble(parser, number);
        Assert.True(
            BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
            $"{number}: got {actual:R} (0x{BitConverter.DoubleToInt64Bits(actual):X16}), expected {expected:R} (0x{BitConverter.DoubleToInt64Bits(expected):X16})");
    }

    [Theory]
    [InlineData("0.0")]
    [InlineData("-0.0")]
    [InlineData("1e0")]
    [InlineData("1E+2")]
    [InlineData("1e-2")]
    [InlineData("0.1")]
    [InlineData("0.3")]
    [InlineData("3.141592653589793")]
    [InlineData("2.2250738585072011e-308")]   // largest subnormal
    [InlineData("2.2250738585072014e-308")]   // smallest normal
    [InlineData("2.2250738585072013e-308")]   // rounds up to the smallest normal
    [InlineData("4.9406564584124654e-324")]   // smallest subnormal
    [InlineData("2.4703282292062327e-324")]   // rounds to zero
    [InlineData("2.4703282292062328e-324")]   // rounds to the smallest subnormal
    [InlineData("1.7976931348623157e308")]    // max
    [InlineData("1.7976931348623158e308")]
    [InlineData("7.2057594037927933e+16")]
    [InlineData("9007199254740993")]          // 2^53 + 1: an Int64 on the tape, read as a double
    [InlineData("9007199254740993.0")]
    [InlineData("9007199254740995.0")]
    [InlineData("1e-342")]
    [InlineData("1e-343")]
    [InlineData("123456789012345678901234567890")]
    [InlineData("3.1415926535897932384626433832795028841971693993751")]
    [InlineData("0.000000000000000000000000000000000000000000001")]
    [InlineData("1e000000000000000000000000000000001")]
    [InlineData("0e999999999999999999999")]
    [InlineData("1.00000000000000011102230246251565404236316680908203125")] // exactly halfway
    [InlineData("1.00000000000000011102230246251565404236316680908203124")]
    [InlineData("1.00000000000000011102230246251565404236316680908203126")]
    [InlineData("-12345.6789e-10")]
    [InlineData("1.5e-320")]
    public void Edge_cases_match_the_BCL(string number)
    {
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            AssertSameAsBcl(new SimdJsonParser(kernel), number);
        }
    }

    [Fact]
    public void Random_doubles_round_trip_exactly()
    {
        var parser = new SimdJsonParser();
        var rng = new Random(1);
        for (int i = 0; i < 300000; i++)
        {
            double d = BitConverter.Int64BitsToDouble(rng.NextInt64());
            if (!double.IsFinite(d))
            {
                continue;
            }
            string text = (i % 3) switch
            {
                0 => d.ToString("R", CultureInfo.InvariantCulture),
                1 => d.ToString("E16", CultureInfo.InvariantCulture),
                _ => d.ToString("G17", CultureInfo.InvariantCulture),
            };
            AssertSameAsBcl(parser, text);
        }
    }

    [Fact]
    public void Random_decimal_strings_match_the_BCL()
    {
        var parser = new SimdJsonParser();
        var rng = new Random(2);
        var sb = new StringBuilder();
        for (int i = 0; i < 300000; i++)
        {
            sb.Clear();
            if (rng.Next(2) == 0)
            {
                sb.Append('-');
            }
            int intDigits = rng.Next(1, 22);
            sb.Append(rng.Next(1, 10));
            for (int k = 1; k < intDigits; k++)
            {
                sb.Append(rng.Next(10));
            }
            if (rng.Next(3) != 0)
            {
                sb.Append('.');
                int frac = rng.Next(1, 22);
                for (int k = 0; k < frac; k++)
                {
                    sb.Append(rng.Next(10));
                }
            }
            if (rng.Next(2) == 0)
            {
                sb.Append('e').Append(rng.Next(-340, 300));
            }
            else if (sb.ToString().Contains('.', StringComparison.Ordinal) is false)
            {
                sb.Append(".0");
            }
            AssertSameAsBcl(parser, sb.ToString());
        }
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("-0", 0L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    [InlineData("-9223372036854775808", long.MinValue)]
    [InlineData("-9223372036854775807", -9223372036854775807L)]
    [InlineData("1234567890123456789", 1234567890123456789L)]
    public void Integers(string text, long expected)
    {
        var parser = new SimdJsonParser();
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]")).Root[0];
        Assert.Equal(SimdJsonNumberType.Int64, value.NumberType);
        Assert.Equal(expected, value.GetInt64());
    }

    [Theory]
    [InlineData("9223372036854775808", 9223372036854775808UL)]
    [InlineData("18446744073709551615", ulong.MaxValue)]
    [InlineData("10000000000000000000", 10000000000000000000UL)]
    public void Unsigned_integers(string text, ulong expected)
    {
        var parser = new SimdJsonParser();
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]")).Root[0];
        Assert.Equal(SimdJsonNumberType.UInt64, value.NumberType);
        Assert.Equal(expected, value.GetUInt64());
    }

    [Theory]
    [InlineData("18446744073709551616")]
    [InlineData("19999999999999999999")]
    [InlineData("-9223372036854775809")]
    [InlineData("99999999999999999999999")]
    public void Integers_beyond_64_bits_become_doubles(string text)
    {
        var parser = new SimdJsonParser();
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]")).Root[0];
        Assert.Equal(SimdJsonNumberType.Double, value.NumberType);
        Assert.Equal(double.Parse(text, CultureInfo.InvariantCulture), value.GetDouble());
    }

    [Fact]
    public void Random_integers()
    {
        var parser = new SimdJsonParser();
        var rng = new Random(3);
        for (int i = 0; i < 200000; i++)
        {
            long l = rng.NextInt64(long.MinValue, long.MaxValue) >> rng.Next(64);
            SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + l.ToString(CultureInfo.InvariantCulture) + "]")).Root[0];
            Assert.Equal(l, value.GetInt64());
        }
    }
}
