using System.Globalization;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Text;
using System.Text.RegularExpressions;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// The vector paths one by one, called directly: a whole document takes them only when it is large enough and shaped for
/// them, and their results are compared here with the definition of what they compute, not with another path.
/// </summary>
public class VectorPathTests
{
    private delegate bool TryParseNumber(ReadOnlySpan<byte> buf, int src, int end, out ulong typeWord, out ulong value);

    // ------------------------------------------------------------------ numbers

    /// <summary>Every length, sign and place of the period, with digits that carry the most, the least, and random ones.</summary>
    [Fact]
    public void Numbers_of_a_known_length_match_the_BCL()
    {
        var random = new Random(20261223);
        int taken = 0, longTaken = 0, plain = 0;
        for (int length = 1; length <= 24; length++)
        {
            for (int sign = 0; sign <= 1; sign++)
            {
                for (int period = -1; period < length; period++)
                {
                    for (int variant = 0; variant < 24; variant++)
                    {
                        char[] text = new char[length];
                        for (int i = 0; i < length; i++)
                        {
                            text[i] = variant switch { 0 => '9', 1 => '0', 2 => '1', _ => (char)('0' + random.Next(10)) };
                        }
                        if (sign == 1)
                        {
                            text[0] = '-';
                        }
                        if (period >= 0)
                        {
                            text[period] = '.';
                        }
                        // Half of the variants start with a digit that is not zero: most of the others are not valid.
                        if (variant % 2 == 0 && sign < length && text[sign] == '0')
                        {
                            text[sign] = '7';
                        }
                        string number = new(text);
                        bool isShort = Check(NumberParser.TryParseShort, number, random);
                        bool isLong = Check(NumberParser.TryParseLong, number, random);
                        taken += isShort ? 1 : 0;
                        longTaken += isLong ? 1 : 0;
                        if (AdvSimd.Arm64.IsSupported && IsNumber(number) && Digits(number) <= 18)
                        {
                            plain++;
                            Assert.True(isShort || isLong || length > 21 || (length > 16 && period >= 16), $"{number}: no vector path took it");
                        }
                    }
                }
            }
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            Assert.True(taken > 2000 && longTaken > 1000 && plain > 3000, $"{taken} short, {longTaken} long, {plain} plain");
        }
    }

    /// <summary>One byte of a number replaced by any other: refused, or read as what it then is.</summary>
    [Fact]
    public void Numbers_with_any_byte_changed_are_refused_or_read_right()
    {
        var random = new Random(7);
        foreach (string number in new[] { "7", "-1", "12.5", "-0.25", "1234567890123456", "-12345678.123456", "12345678901234567", "-65.613616999999977", "43.420273000000009", "-123456789012345678", "0.1234567890123456789", "-1234567890.123456789" })
        {
            for (int at = 0; at < number.Length; at++)
            {
                for (int b = 0; b < 256; b++)
                {
                    char[] text = number.ToCharArray();
                    text[at] = (char)b;
                    Check(NumberParser.TryParseShort, new string(text), random);
                    Check(NumberParser.TryParseLong, new string(text), random);
                }
            }
        }
    }

    /// <summary>
    /// Decimals of 17 to 19 digits where the rounding is at its edges: zeros, values exactly halfway between two doubles and their
    /// neighbours, those next to a power of two, and enough others for the ones that need more bits of the power of five (1 in 512).
    /// </summary>
    [Fact]
    public void Long_decimals_at_the_edges_of_the_rounding_match_the_BCL()
    {
        var random = new Random(13);
        int taken = 0;
        for (int decimals = 1; decimals <= 18; decimals++)
        {
            CheckDecimal(BigInteger.Zero, decimals);

            // An odd integer of 54 bits, divided by 2, 4, 8 or 16: it has as many decimals as it was halved.
            for (int i = 0; decimals <= 4 && i < 2000; i++)
            {
                BigInteger halfway = random.NextInt64(1L << 53, 1L << 54) | 1;
                CheckAround(halfway * BigInteger.Pow(5, decimals), decimals);
            }

            BigInteger scale = BigInteger.Pow(10, decimals);
            for (int power = -60; power < 63; power++)
            {
                CheckAround(power < 0 ? scale >> -power : scale << power, decimals);
            }

            for (int i = 0; i < 10_000; i++)
            {
                CheckDecimal(random.NextInt64(1_000_000_000_000_000, long.MaxValue) / (i % 3 == 0 ? 100 : 1), decimals);
            }
        }
        if (AdvSimd.Arm64.IsSupported)
        {
            Assert.True(taken > 100_000, $"{taken} taken");
        }

        void CheckAround(BigInteger digits, int decimals)
        {
            for (int change = -2; change <= 2; change++)
            {
                CheckDecimal(digits + change, decimals);
            }
        }

        void CheckDecimal(BigInteger digits, int decimals)
        {
            if (digits.Sign < 0)
            {
                return;
            }
            string text = digits.ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
            text = text[..^decimals] + "." + text[^decimals..];
            taken += Check(NumberParser.TryParseLong, text, random) ? 1 : 0;
            taken += Check(NumberParser.TryParseLong, "-" + text, random) ? 1 : 0;
        }
    }

    /// <summary>Numbers of both kernels in arrays and members, where the tape builders find them, up to the end of the text.</summary>
    [Fact]
    public void Numbers_of_mixed_lengths_match_the_BCL_in_documents()
    {
        var random = new Random(11);
        var parser = new SimdJsonParser();
        for (int document = 0; document < 300; document++)
        {
            string[] numbers = new string[1 + random.Next(12)];
            for (int i = 0; i < numbers.Length; i++)
            {
                double value = (random.NextDouble() - 0.5) * Math.Pow(10, random.Next(1, 12));
                numbers[i] = random.Next(4) switch
                {
                    0 => value.ToString("F" + random.Next(1, 8), CultureInfo.InvariantCulture),
                    1 => ((long)value).ToString(CultureInfo.InvariantCulture),
                    2 => value.ToString("F" + random.Next(8, 17), CultureInfo.InvariantCulture),
                    _ => random.NextInt64(long.MinValue, long.MaxValue).ToString(CultureInfo.InvariantCulture),
                };
            }
            string space = document % 3 == 0 ? " " : "";
            string json = "[" + string.Join("," + space, numbers) + space + "]";
            SimdJsonElement root = parser.Parse(Encoding.ASCII.GetBytes(json));
            for (int i = 0; i < numbers.Length; i++)
            {
                AssertSameBits(double.Parse(numbers[i], CultureInfo.InvariantCulture), root[i].GetDouble(), numbers[i], json);
            }
            json = "{" + string.Join("," + space, numbers.Select((n, i) => $"\"m{i}\":{space}{n}")) + "}";
            root = parser.Parse(Encoding.ASCII.GetBytes(json));
            for (int i = 0; i < numbers.Length; i++)
            {
                AssertSameBits(double.Parse(numbers[i], CultureInfo.InvariantCulture), root["m" + i].GetDouble(), numbers[i], json);
            }
        }
    }

    /// <summary>An object is not an array: a run of numbers must not go on in it.</summary>
    [Theory]
    [InlineData("""{"a":1,2,"b":"a text long enough for the vectors"}""")]
    [InlineData("""{"a":-65.613616999999977,43.420273000000009}   """)]
    [InlineData("""[1,2,{"a":1,2}]                                 """)]
    [InlineData("""[1,2,,3]                                        """)]
    [InlineData("""[1,2,-]                                         """)]
    [InlineData("""[1.5,2.5 3.5]                                   """)]
    public void Misplaced_numbers_are_refused(string json)
        => Assert.NotEqual(SimdJsonError.None, new SimdJsonParser().TryParse(Encoding.ASCII.GetBytes(json), out _));

    private static bool IsNumber(string text) => Regex.IsMatch(text, @"^-?(0|[1-9][0-9]*)(\.[0-9]+)?\z");

    private static int Digits(string number) => number.Count(char.IsAsciiDigit);

    /// <summary>What a kernel says of <paramref name="number"/>, among other bytes: nothing, or its exact value.</summary>
    private static bool Check(TryParseNumber parse, string number, Random random)
    {
        byte[] buf = new byte[3 + number.Length + 40];
        random.NextBytes(buf);
        Encoding.Latin1.GetBytes(number).CopyTo(buf, 3);
        buf[3 + number.Length] = (byte)',';
        if (!parse(buf, 3, 3 + number.Length, out ulong typeWord, out ulong value))
        {
            return false;
        }
        Assert.True(IsNumber(number), $"'{number}' is not a number, but read as one");
        if (number.Contains('.'))
        {
            Assert.Equal(TapeType.Make(TapeType.Double, 0), typeWord);
            AssertSameBits(double.Parse(number, CultureInfo.InvariantCulture), BitConverter.UInt64BitsToDouble(value), number, number);
        }
        else
        {
            Assert.Equal(TapeType.Make(TapeType.Int64, 0), typeWord);
            Assert.True(long.Parse(number, CultureInfo.InvariantCulture) == (long)value, $"{number}: got {(long)value}");
        }
        // The same number at the very end of the input: too close for the vectors, or right.
        if (parse(buf.AsSpan(0, 3 + number.Length), 3, 3 + number.Length, out _, out ulong atEnd))
        {
            Assert.Equal(value, atEnd);
        }
        return true;
    }

    private static void AssertSameBits(double expected, double actual, string number, string json)
        => Assert.True((expected == 0 && actual == 0) || BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual),
            $"{number}: got {actual:R}, expected {expected:R}, in {json}");

    // ------------------------------------------------------------------ stage 1

    /// <summary>Every byte value at every place of a block, among bytes of other classes.</summary>
    [Fact]
    public void The_128_bit_kernel_classifies_every_byte_at_every_position()
    {
        if (!Vector128Classifier.IsSupported)
        {
            return;
        }
        var random = new Random(3);
        byte[] block = new byte[64];
        const string Frequent = "{}[]:, \t\n\r\"\\a0\u001f\u0001";
        for (int round = 0; round < 64 * 256; round++)
        {
            for (int i = 0; i < block.Length; i++)
            {
                block[i] = random.Next(3) == 0 ? (byte)random.Next(256) : (byte)Frequent[random.Next(Frequent.Length)];
            }
            block[round & 63] = (byte)(round >> 6);

            Vector128Classifier classifier = Vector128Classifier.Create(block);
            classifier.Classify(block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control);
            string text = Convert.ToHexString(block);
            Assert.True(backslash == Mask(block, b => b == '\\'), "backslash: " + text);
            Assert.True(quote == Mask(block, b => b == '"'), "quote: " + text);
            Assert.True(whitespace == Mask(block, b => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r'), "whitespace: " + text);
            Assert.True(op == Mask(block, b => b is (byte)'{' or (byte)'}' or (byte)'[' or (byte)']' or (byte)':' or (byte)','), "op: " + text);
            Assert.True(control == Mask(block, b => b < 0x20), "control: " + text);
        }
    }

    private static ulong Mask(byte[] block, Func<byte, bool> belongs)
    {
        ulong mask = 0;
        for (int i = 0; i < block.Length; i++)
        {
            mask |= belongs(block[i]) ? 1UL << i : 0;
        }
        return mask;
    }

    // ------------------------------------------------------------------ strings

    /// <summary>
    /// Every character that must not be copied as it is, at every place of strings of every length, those included whose low
    /// byte is one of ASCII: narrowing must not hide them.
    /// </summary>
    [Fact]
    public void Ascii_strings_are_written_only_when_every_character_is_plain()
    {
        char[] special = ['"', '\\', '\0', '\n', '\u001f', '\u0080', '\u00ff', '\u0100', '\u0122', '\u015c', '\u0141', '\u2041', '\ud800', '\uffff'];
        byte[] destination = new byte[128];
        int longest = Vector128.IsHardwareAccelerated ? 70 : 3; // without vectors, longer ones are written another way
        for (int length = 0; length <= longest; length++)
        {
            char[] text = new char[length];
            for (int i = 0; i < length; i++)
            {
                text[i] = (char)(' ' + (i * 7 % 95));
                text[i] = text[i] is '"' or '\\' ? '\u007f' : text[i];
            }
            Assert.Equal(length + 2, JsonStringWriter.TryWriteAscii<MinimalEscapes>(text, destination));
            Assert.Equal("\"" + new string(text) + "\"", Encoding.ASCII.GetString(destination, 0, length + 2));
            for (int at = 0; at < length; at++)
            {
                foreach (char c in special)
                {
                    char[] changed = [.. text];
                    changed[at] = c;
                    Assert.True(JsonStringWriter.TryWriteAscii<MinimalEscapes>(changed, destination) == 0, $"U+{(int)c:X4} at {at} of {length}");
                }
            }
        }
    }

    /// <summary>An escape or a character beyond ASCII at every place of strings of every length, far from the end of the text and next to it.</summary>
    [Fact]
    public void Typed_reads_find_escapes_and_other_characters_at_every_position()
    {
        var parser = new SimdJsonParser();
        for (int length = 0; length <= 40; length++)
        {
            string plain = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + (i % 26))));
            for (int at = 0; at <= length; at++)
            {
                foreach (string inserted in new[] { "", "\\n", "\\\\", "\\\"", "\\u00e9", "\\u4e2d\\u6587\\u4e2d\\u6587", "\u00e9", "\u4e2d", "\ud83d\ude00" })
                {
                    string raw = plain.Insert(at, inserted);
                    string expected = System.Text.Json.JsonSerializer.Deserialize<string>("\"" + raw + "\"")!;
                    // A backslash after the string, too: the read must look at the string only.
                    foreach (string json in new[]
                    {
                        $$"""{"Name":"{{raw}}","Age":1,"Email":"\\ and some more text, past the vectors"}""",
                        $$"""{"Email":"\\","Age":1,"Name":"{{raw}}"}""",
                    })
                    {
                        Assert.Equal(expected, parser.Deserialize<Serialization.Person>(Encoding.UTF8.GetBytes(json))!.Name);
                    }
                }
            }
        }
    }
}
