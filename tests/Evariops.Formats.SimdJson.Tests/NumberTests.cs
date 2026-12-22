using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests;

public class NumberTests
{
    private static double ParseDouble(SimdJsonParser parser, string number)
    {
        SimdJsonError error = parser.TryParse(Encoding.ASCII.GetBytes("[" + number + "]"), out SimdJsonElement root);
        Assert.True(error == SimdJsonError.None, $"{number}: {error}");
        return root[0].GetDouble();
    }

    private static void AssertSameAsBcl(SimdJsonParser parser, string number)
    {
        double expected = double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(expected))
        {
            // Out of the double range: rejected, like simdjson (the BCL returns infinity).
            Assert.Equal(SimdJsonError.InvalidNumber, parser.TryParse(Encoding.ASCII.GetBytes("[" + number + "]"), out _));
            return;
        }
        double actual = ParseDouble(parser, number);
        Assert.True(
            BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
            $"{number}: got {actual:R} (0x{BitConverter.DoubleToInt64Bits(actual):X16}), expected {expected:R} (0x{BitConverter.DoubleToInt64Bits(expected):X16})");
    }

    [Fact]
    public void Ties_followed_by_zeros_round_to_even()
    {
        // The README gives this number among the differences from System.Text.Json, whose JsonElement rounds it up.
        var parser = new SimdJsonParser();
        Assert.Equal(1e16, ParseDouble(parser, "10000000000000001.00000"));
        Assert.Equal(10000000000000004.0, ParseDouble(parser, "10000000000000003.00000"));
        AssertSameAsBcl(parser, "10000000000000001.00000");
        AssertSameAsBcl(parser, "13555243883405077.000");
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
            else if (!sb.ToString().Contains('.', StringComparison.Ordinal))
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
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]"))[0];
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
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]"))[0];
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
        SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + text + "]"))[0];
        Assert.Equal(SimdJsonNumberType.Double, value.NumberType);
        Assert.Equal(double.Parse(text, CultureInfo.InvariantCulture), value.GetDouble());
    }

    /// <summary>A number of a random shape (the shapes the eight-at-a-time path handles, and those it hands back).</summary>
    private static string RandomNumber(Random rng)
    {
        var sb = new StringBuilder();
        if (rng.Next(3) == 0)
        {
            sb.Append('-');
        }
        int intDigits = rng.Next(4) == 0 ? rng.Next(1, 22) : rng.Next(1, 4);
        sb.Append(intDigits == 1 ? rng.Next(10) : rng.Next(1, 10));
        for (int k = 1; k < intDigits; k++)
        {
            sb.Append(rng.Next(10));
        }
        if (rng.Next(2) == 0)
        {
            sb.Append('.');
            int frac = rng.Next(4) == 0 ? rng.Next(1, 30) : rng.Next(1, 17);
            for (int k = 0; k < frac; k++)
            {
                sb.Append(rng.Next(10));
            }
        }
        if (rng.Next(10) == 0)
        {
            // Positive exponents stay below 280 so that no number overflows to infinity (an error in simdjson).
            int sign = rng.Next(3);
            sb.Append(rng.Next(2) == 0 ? 'e' : 'E').Append(sign switch { 0 => "", 1 => "+", _ => "-" }).Append(rng.Next(sign == 2 ? 345 : 280));
        }
        return sb.ToString();
    }

    /// <summary>A long array of numbers, nested arrays and objects, with whitespace of every kind around the numbers.</summary>
    private static string RandomDocument(Random rng, int count, Func<Random, string> number)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                sb.Append(rng.Next(6) switch { 0 => ", ", 1 => ",\n", 2 => " ,", 3 => "\t,\r\n", _ => "," });
            }
            switch (rng.Next(12))
            {
                case 0:
                    sb.Append('[').Append(number(rng)).Append(',').Append(number(rng)).Append(']');
                    break;
                case 1:
                    sb.Append("{\"k\":").Append(number(rng)).Append(",\"v\": ").Append(number(rng)).Append('}');
                    break;
                default:
                    sb.Append(number(rng));
                    break;
            }
        }
        return sb.Append(']').ToString();
    }

    private static List<(SimdJsonNumberType Type, ulong Bits)> Numbers(SimdJsonElement element, List<(SimdJsonNumberType, ulong)> into)
    {
        switch (element.ValueKind)
        {
            case SimdJsonValueKind.Array:
                foreach (SimdJsonElement item in element.EnumerateArray())
                {
                    Numbers(item, into);
                }
                break;
            case SimdJsonValueKind.Object:
                foreach (SimdJsonProperty property in element.EnumerateObject())
                {
                    Numbers(property.Value, into);
                }
                break;
            case SimdJsonValueKind.Number:
                into.Add(element.NumberType switch
                {
                    SimdJsonNumberType.Int64 => (SimdJsonNumberType.Int64, (ulong)element.GetInt64()),
                    SimdJsonNumberType.UInt64 => (SimdJsonNumberType.UInt64, element.GetUInt64()),
                    _ => (SimdJsonNumberType.Double, (ulong)BitConverter.DoubleToInt64Bits(element.GetDouble())),
                });
                break;
        }
        return into;
    }

    /// <summary>
    /// Every kernel gives the same numbers for a document, and its doubles are the BCL's (correctly rounded).
    /// Long documents: every number but the last ones has 32 readable bytes after it, which the AVX-512 and AVX2
    /// kernels need to parse numbers eight at a time; short documents ("[1.5]") only exercise the scalar parser.
    /// </summary>
    private static void AssertSameNumbersEverywhere(byte[] json)
    {
        List<(SimdJsonNumberType Type, ulong Bits)>? expected = null;
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            List<(SimdJsonNumberType Type, ulong Bits)> actual = Numbers(parser.Parse(json), []);
            if (expected is null)
            {
                expected = actual;
                continue;
            }
            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.True(expected[i] == actual[i], $"{kernel}, number {i}: {actual[i]} instead of {expected[i]}");
            }
        }

        using var system = JsonDocument.Parse(json);
        var bcl = new List<double>();
        void Collect(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Array:
                    foreach (JsonElement item in e.EnumerateArray())
                    {
                        Collect(item);
                    }
                    break;
                case JsonValueKind.Object:
                    foreach (JsonProperty p in e.EnumerateObject())
                    {
                        Collect(p.Value);
                    }
                    break;
                case JsonValueKind.Number:
                    // double.Parse of the text, not GetDouble: on .NET 10, GetDouble rounds "13555243883405077.000" (a
                    // midpoint followed by zeros) up instead of to even.
                    bcl.Add(double.Parse(e.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture));
                    break;
            }
        }
        Collect(system.RootElement);
        for (int i = 0; i < expected!.Count; i++)
        {
            if (expected[i].Type == SimdJsonNumberType.Double)
            {
                Assert.True(BitConverter.DoubleToInt64Bits(bcl[i]) == (long)expected[i].Bits,
                    $"number {i}: {BitConverter.Int64BitsToDouble((long)expected[i].Bits):R} instead of {bcl[i]:R}");
            }
        }
    }

    [Fact]
    public void Long_documents_give_the_same_numbers_with_every_kernel()
    {
        var rng = new Random(4);
        for (int round = 0; round < 40; round++)
        {
            AssertSameNumbersEverywhere(Encoding.ASCII.GetBytes(RandomDocument(rng, rng.Next(1, 3000), RandomNumber)));
        }
    }

    /// <summary>
    /// A decimal of 15 to 18 significant digits next to the midpoint between two consecutive doubles, the hard case
    /// of correct rounding: the midpoint's exact expansion, truncated, then moved by -1, 0 or +1 in the last digit.
    /// </summary>
    private static string NearMidpoint(Random rng)
    {
        double d = Math.Exp(rng.NextDouble() * 30 - 12); // about 6e-6 .. 1.6e8
        long bits = BitConverter.DoubleToInt64Bits(d);
        long mantissa = (bits & 0xFFFFFFFFFFFFFL) | (1L << 52);
        int e2 = (int)((bits >> 52) & 0x7FF) - 1075; // d = mantissa * 2^e2, midpoint = (2 * mantissa + 1) * 2^(e2 - 1)
        int intDigits = Math.Max(1, (int)Math.Floor(Math.Log10(d)) + 1);
        int fraction = Math.Clamp(rng.Next(15, 19) - intDigits, 1, 22);
        BigInteger scaled = new BigInteger(2 * mantissa + 1) * BigInteger.Pow(10, fraction);
        scaled = e2 - 1 >= 0 ? scaled << (e2 - 1) : scaled >> (1 - e2);
        string digits = (scaled + rng.Next(-1, 2)).ToString(CultureInfo.InvariantCulture).PadLeft(fraction + 1, '0');
        string text = digits[..^fraction] + "." + digits[^fraction..];
        return rng.Next(2) == 0 ? text : "-" + text;
    }

    [Fact]
    public void Long_documents_of_floats_near_rounding_boundaries_round_correctly()
    {
        var rng = new Random(5);
        for (int round = 0; round < 20; round++)
        {
            AssertSameNumbersEverywhere(Encoding.ASCII.GetBytes(RandomDocument(rng, rng.Next(100, 3000), NearMidpoint)));
        }
    }

    [Fact]
    public void Runs_of_short_and_long_numbers_give_the_same_numbers_with_every_kernel()
    {
        // Runs of numbers of at most 15 characters and of longer ones: the AVX-512 and AVX2 kernels switch between
        // 16-byte and 32-byte windows at the run boundaries.
        var rng = new Random(6);
        for (int round = 0; round < 20; round++)
        {
            int run = 0;
            bool isShort = rng.Next(2) == 0;
            AssertSameNumbersEverywhere(Encoding.ASCII.GetBytes(RandomDocument(rng, rng.Next(100, 3000), r =>
            {
                if (--run < 0)
                {
                    run = r.Next(1, 40);
                    isShort = !isShort;
                }
                return isShort ? (r.Next(2) == 0 ? r.Next(100000).ToString(CultureInfo.InvariantCulture) : "-0." + r.Next(1000000)) : NearMidpoint(r);
            })));
        }
    }

    [Theory]
    [InlineData("01")]
    [InlineData("-01")]
    [InlineData("00")]
    [InlineData("1.")]
    [InlineData("-")]
    [InlineData("-.5")]
    [InlineData("1e")]
    [InlineData("1e+")]
    [InlineData("1x")]
    [InlineData("1.2.3")]
    [InlineData("--1")]
    [InlineData("1-2")]
    [InlineData("1e400")]
    [InlineData("1.5e999")]
    public void Invalid_numbers_inside_long_documents(string invalid)
    {
        var rng = new Random(5);
        for (int round = 0; round < 30; round++)
        {
            int count = rng.Next(1, 200);
            int bad = rng.Next(count);
            int i = 0;
            string json = RandomDocument(rng, count, r => i++ == bad ? invalid : r.Next(3) switch { 0 => "1.25", 1 => "-17", _ => "3.14159" });
            foreach (SimdJsonImplementation kernel in Kernels.Supported)
            {
                Assert.Equal(SimdJsonError.InvalidNumber, new SimdJsonParser(kernel).TryParse(Encoding.ASCII.GetBytes(json), out _));
            }
        }
    }

    [Fact]
    public void Random_integers()
    {
        var parser = new SimdJsonParser();
        var rng = new Random(3);
        for (int i = 0; i < 200000; i++)
        {
            long l = rng.NextInt64(long.MinValue, long.MaxValue) >> rng.Next(64);
            SimdJsonElement value = parser.Parse(Encoding.ASCII.GetBytes("[" + l.ToString(CultureInfo.InvariantCulture) + "]"))[0];
            Assert.Equal(l, value.GetInt64());
        }
    }
}
