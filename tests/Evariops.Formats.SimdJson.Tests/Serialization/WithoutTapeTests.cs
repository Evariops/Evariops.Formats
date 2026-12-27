using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

[SimdJsonSerializable]
public sealed partial class NumberArrays
{
    public byte[][]? Blobs { get; set; } // Base64, unlike the others
    public List<byte>? Bytes { get; set; }
    public sbyte[]? SBytes { get; set; }
    public short[]? Shorts { get; set; }
    public ushort[]? UShorts { get; set; }
    public int[]? Ints { get; set; }
    public uint[]? UInts { get; set; }
    public long[]? Longs { get; set; }
    public ulong[]? ULongs { get; set; }
    public float[]? Floats { get; set; }
    public double[]? Doubles { get; set; }
    public decimal[]? Decimals { get; set; }
    public List<int>? IntList { get; set; }
    public List<float>? FloatList { get; set; }
    public IReadOnlyList<double>? DoubleList { get; set; }
    public double[][]? Pairs { get; set; }
}

[SimdJsonSerializable]
public sealed partial class ThrowingSetter
{
    private int _value;

    public int Value
    {
        get => _value;
        set => _value = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "negative");
    }

    public string? Name { get; set; }
}

/// <summary>A type that reads itself with the code of the current test, with or without a tape.</summary>
public sealed class Probe : ISimdJsonSerializable<Probe>
{
    public delegate bool Read(ref SimdJsonReader reader);

    /// <summary>Set by the tests of one class, which run one after the other.</summary>
    public static Read? Code { get; set; }

    public static bool ReadsWithoutTape => true;

    public static bool TryReadJson(ref SimdJsonReader reader, out Probe? value)
    {
        value = new Probe();
        return Code!(ref reader);
    }

    public static void WriteJson(ref SimdJsonWriter writer, Probe? value) => writer.WriteNull();
}

/// <summary>
/// Typed reads straight from the text: the same values, errors and messages as from a tape, on every kernel, for single
/// documents, root arrays and streams.
/// </summary>
public class WithoutTapeTests
{
    private static readonly byte[] Alphabet = "\"\\{}[]:,0123456789-.eEtruefalsnu \n\t\u00e9\u0001"u8.ToArray();

    /// <summary>The kernels, each with a parser of each mode.</summary>
    private static (SimdJsonParser Tape, SimdJsonParser Text)[] Parsers(int maxDepth = SimdJsonSerializer.DefaultMaxDepth)
        => [.. Kernels.Supported.Select(k => (new SimdJsonParser(k, deserializeMaxDepth: maxDepth) { WithoutTape = false }, new SimdJsonParser(k, deserializeMaxDepth: maxDepth)))];

    private static string Describe(SimdJsonError error, SimdJsonException? exception) => $"{error}: {exception?.Message}";

    private static string Short(byte[] json) => Encoding.UTF8.GetString(json.AsSpan(0, Math.Min(json.Length, 2000)));

    private static string Write<T>(T? value)
        where T : ISimdJsonSerializable<T>
        => value is null ? "null" : Encoding.UTF8.GetString(new SimdJsonSerializer().Serialize(value));

    /// <summary>Reads a document in both modes. Returns whether it was read.</summary>
    private static bool Same<T>((SimdJsonParser Tape, SimdJsonParser Text)[] parsers, byte[] json)
        where T : ISimdJsonSerializable<T>
    {
        bool read = false;
        foreach ((SimdJsonParser tape, SimdJsonParser text) in parsers)
        {
            SimdJsonError expected = tape.TryDeserialize(json, out T? value, out SimdJsonException? exception);
            SimdJsonError actual = text.TryDeserialize(json, out T? other, out SimdJsonException? otherException);
            Assert.True(Describe(expected, exception) == Describe(actual, otherException),
                $"{Describe(expected, exception)} from a tape, {Describe(actual, otherException)} from the text ({text.Implementation}): {Short(json)}");
            Assert.True(Write(value) == Write(other), $"Other values ({text.Implementation}): {Short(json)}");
            Assert.Equal(0, tape.ReadsWithoutTape);
            read = expected == SimdJsonError.None;
        }
        return read;
    }

    private static byte[] Mutate(Random random, byte[] json)
    {
        json = (byte[])json.Clone();
        for (int k = random.Next(1, 4); k > 0; k--)
        {
            int at = random.Next(json.Length);
            byte other = Alphabet[random.Next(Alphabet.Length)];
            switch (random.Next(4))
            {
                case 0: json[at] = other; break;
                case 1: json = [.. json[..at], .. json[(at + 1)..]]; break;
                case 2: json = json[..Math.Max(at, 1)]; break;
                default: json = [.. json[..at], other, .. json[at..]]; break;
            }
            if (json.Length == 0)
            {
                return "["u8.ToArray();
            }
        }
        return json;
    }

    // ------------------------------------------------------------------ whole documents

    [Fact]
    public void Generated_types_are_read_without_a_tape()
    {
        foreach ((_, SimdJsonParser parser) in Parsers())
        {
            Assert.Equal(5, parser.Deserialize<Person>("{\"Name\":\"a\",\"Age\":5}"u8)!.Age);
            Assert.Equal(1, parser.ReadsWithoutTape);
            Assert.Equal(2, parser.DeserializeArray<Point>(" [ {\"X\":1} , {\"Y\":2} ] "u8)!.Length);
            Assert.Equal(2, parser.DeserializeList<Point>("[{\"X\":1},{\"Y\":2}]"u8)!.Count);
            Assert.Equal(3, parser.ReadsWithoutTape);
            int documents = 0;
            foreach (Point point in parser.DeserializeMany<Point>("{\"X\":1} {\"X\":1}\n[] {\"X\":1}"u8.Slice(0, 15)))
            {
                Assert.Equal(1.0, point.X);
                documents++;
            }
            Assert.Equal(2, documents);
            Assert.Equal(5, parser.ReadsWithoutTape);

            // From a tape: what is not a whole container, and what fails.
            Assert.Null(parser.Deserialize<Person>("null"u8));
            Assert.Equal(SimdJsonError.UnexpectedType, parser.TryDeserialize("{\"Name\":5}"u8, out Person? _));
            Assert.Equal(5, parser.ReadsWithoutTape);
        }
    }

    [Fact]
    public void Files_are_read_without_a_tape_unless_their_numbers_are_long_and_parsed_in_batches()
    {
        TestData.Require();
        foreach ((_, SimdJsonParser parser) in Parsers())
        {
            Assert.NotNull(parser.Deserialize<TwitterRoot>(File.ReadAllBytes(Path.Combine(TestData.JsonExamples, "twitter.json"))));
            Assert.NotNull(parser.Deserialize<CitmCatalog>(File.ReadAllBytes(Path.Combine(TestData.JsonExamples, "citm_catalog.json"))));
            Assert.Equal(2, parser.ReadsWithoutTape);
            Assert.NotNull(parser.Deserialize<FeatureCollection>(File.ReadAllBytes(Path.Combine(TestData.JsonExamples, "canada.json"))));
            Assert.Equal(parser.Implementation is SimdJsonImplementation.Avx512 or SimdJsonImplementation.Avx2 ? 2 : 3, parser.ReadsWithoutTape);
        }
    }

    [Fact]
    public void Mutated_documents_give_the_same_values_or_the_same_errors()
    {
        var parsers = Parsers();
        var random = new Random(11);
        byte[][] people = [.. new[]
        {
            "{\"Name\":\"a\",\"Age\":5,\"Email\":\"a@b.c\",\"Tags\":[\"x\",\"y\\n\",null]}",
            "{ \"Tags\" : [ ] , \"Unknown\" : { \"a\" : [ 1 , { } , \"\\u00e9\" , true , null , -1.5e3 ] } , \"Age\" : 12 , \"Name\" : \"b\\\\\" }",
            "{\"N\\u0061me\":\"escaped\",\"Age\":-1,\"Email\":null}",
        }.Select(Encoding.UTF8.GetBytes)];
        byte[] nodes = "{\"Id\":1,\"Next\":{\"Id\":2,\"Next\":null,\"Children\":[]},\"Children\":[{\"Id\":3},{\"Id\":4,\"Children\":[{\"Id\":5}]},{}]}"u8.ToArray();
        byte[] collections = """
            {"Array":[1,2,3],"List":["a",null,"\"b\""],"Points":[{"X":1.5,"Y":-2},{}],"ReadOnly":[1,null,3],"Colors":[0,2],"Shades":["Light","very-dark"],
             "Dictionary":{"a":1,"b\t":2},"Strings":{"x":null,"y":"z"},"PointsByName":{"o":{"X":0,"Y":0,"Z":0}},"Jagged":[[1],[],[2,3],null],
             "Nested":[[1,2],[3]],"Blobs":["AQID",""],"Mixed":{"p":[{"X":1},null],"q":[]},"Other":[[[{"a":[{}]}]]]}
            """u8.ToArray();
        byte[] required = "{\"Id\":\"a\",\"Count\":1,\"Label\":\"l\"}"u8.ToArray();
        int read = 0;
        for (int round = 0; round < 12_000; round++)
        {
            read += (round % 4) switch
            {
                0 => Same<Person>(parsers, Mutate(random, people[round / 4 % people.Length])),
                1 => Same<Node>(parsers, Mutate(random, nodes)),
                2 => Same<Collections>(parsers, Mutate(random, collections)),
                _ => Same<WithRequired>(parsers, Mutate(random, required)),
            } ? 1 : 0;
        }
        Assert.True(read > 1000, $"only {read} mutated documents were valid");
        Assert.All(parsers, p => Assert.InRange(p.Text.ReadsWithoutTape, read * 9 / 10, read));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("{")]
    [InlineData("[")]
    [InlineData("]")]
    [InlineData("}")]
    [InlineData("{}")]
    [InlineData("{ }")]
    [InlineData("{,}")]
    [InlineData("{}}")]
    [InlineData("{}{}")]
    [InlineData("{} x")]
    [InlineData("[{}")]
    [InlineData("{]")]
    [InlineData("[}")]
    [InlineData("{\"Id\"}")]
    [InlineData("{\"Id\":}")]
    [InlineData("{\"Id\":1,}")]
    [InlineData("{\"Id\" 1}")]
    [InlineData("{\"Id\":1 \"Next\":null}")]
    [InlineData("{\"Id\":1}]")]
    [InlineData("{\"Id\":1]")]
    [InlineData("{\"Id\":[}")]
    [InlineData("{\"Children\":[{\"Id\":1}}")]
    [InlineData("{\"Children\":[{\"Id\":1}]")]
    [InlineData("{\"Children\":[{\"Id\":1},]}")]
    [InlineData("{\"Children\":[,{\"Id\":1}]}")]
    [InlineData("{\"Children\":[{\"Id\":1}{\"Id\":1}]}")]
    [InlineData("{\"Children\":[{\"Id\":1},{\"Id\":1}")]
    [InlineData("{\"Next\":{\"Next\":{\"Next\":{\"Next\":{}")]
    [InlineData("{\"a\":[[[[[1}")]
    [InlineData("[[[[[1]")]
    [InlineData("[[[[[[[[[[]")]
    [InlineData("{\"a\":[[[[[[[[1]}")]
    [InlineData("{\"Next\":{},\"\\x\":1}")]
    [InlineData("{\"Next\":{},\"\\u12\":1}")]
    [InlineData("{\"Children\":[],\"\\x\":1}")]
    [InlineData("{\"a\":\"\\x\"}")]
    [InlineData("{\"a\":[\"\\ud800\"]}")]
    [InlineData("{\"a\":nul}")]
    [InlineData("{\"a\":nulll}")]
    [InlineData("{\"Next\":nulll}")]
    [InlineData("{\"Next\":true}")]
    [InlineData("{\"a\":truefalse}")]
    [InlineData("{\"a\":false}")]
    [InlineData("{\"a\":01}")]
    [InlineData("{\"a\":1.}")]
    [InlineData("{\"a\":-}")]
    [InlineData("{\"Id\":1e5}")]
    [InlineData("{\"Id\":1.0}")]
    [InlineData("{\"Id\":\"1\"}")]
    [InlineData("{\"Id\":1x}")]
    [InlineData("{\"Id\":1\"\"}")]
    [InlineData("{\"Id\":1,\"Id\":2}")]
    public void Edge_cases_give_the_same_results(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        Same<Node>(Parsers(), utf8);
        Same<Node>(Parsers(), [0xEF, 0xBB, 0xBF, .. utf8]);
        SameStream<Node>(Parsers(), utf8);
        SameStream<Node>(Parsers(), [.. "{\"Id\":7}\n"u8, .. utf8, .. "\n{\"Id\":8} {\"Children\":[]}"u8]);
    }

    [Fact]
    public void Depth_is_limited_as_from_a_tape()
    {
        var parsers = Parsers(maxDepth: 10);
        for (int depth = 1; depth < 80; depth++)
        {
            string nodes = string.Concat(Enumerable.Repeat("{\"Next\":", depth - 1)) + "{}" + new string('}', depth - 1);
            Assert.Equal(depth <= 10, Same<Node>(parsers, Encoding.UTF8.GetBytes(nodes)));
            string skipped = "{\"a\":" + new string('[', depth - 1) + new string(']', depth - 1) + (depth == 1 ? "1}" : "}");
            Assert.Equal(depth <= 10, Same<Node>(parsers, Encoding.UTF8.GetBytes(skipped)));
        }

        // Arrays of numbers, which have loops of their own: one by one, and in batches.
        for (int maxDepth = 1; maxDepth < 5; maxDepth++)
        {
            var limited = Parsers(maxDepth);
            foreach (string numbers in new[] { "1", "1,2.5", string.Join(',', Enumerable.Repeat("0.12345678901234567", 60)) })
            {
                Assert.Equal(maxDepth >= 2, Same<NumberArrays>(limited, Encoding.UTF8.GetBytes($"{{\"Doubles\":[{numbers}]}}")));
                Assert.Equal(maxDepth >= 3, Same<NumberArrays>(limited, Encoding.UTF8.GetBytes($"{{\"Pairs\":[[{numbers}],[{numbers}]]}}")));
            }
        }

        // Deeper than what a skipped value counts in one word, and than the default limit.
        var deep = Parsers(maxDepth: 300);
        for (int depth = 60; depth < 70; depth++)
        {
            string mixed = string.Concat(Enumerable.Range(0, depth).Select(i => i % 3 == 0 ? "{\"b\":" : "[")) + "1"
                + string.Concat(Enumerable.Range(0, depth).Reverse().Select(i => i % 3 == 0 ? "}" : "]"));
            Assert.True(Same<Node>(deep, Encoding.UTF8.GetBytes("{\"a\":" + mixed + ",\"Id\":3}")));
            Assert.False(Same<Node>(deep, Encoding.UTF8.GetBytes("{\"a\":" + mixed + "],\"Id\":3}")));
        }
    }

    // ------------------------------------------------------------------ streams

    /// <summary>Reads a stream in both modes: the same values, up to the same error, at the same offsets.</summary>
    private static int SameStream<T>((SimdJsonParser Tape, SimdJsonParser Text)[] parsers, byte[] json)
        where T : ISimdJsonSerializable<T>
    {
        int documents = 0;
        foreach ((SimdJsonParser tape, SimdJsonParser text) in parsers)
        {
            List<string> expected = Outcomes(tape), actual = Outcomes(text);
            Assert.True(expected.SequenceEqual(actual),
                $"{string.Join('\n', expected)}\n\nfrom the text ({text.Implementation}):\n{string.Join('\n', actual)}\n\n{Short(json)}");
            documents = expected.Count;
        }
        return documents;

        List<string> Outcomes(SimdJsonParser parser)
        {
            var outcomes = new List<string>();
            SimdJsonDocumentStream<T> stream = parser.DeserializeMany<T>(json);
            // Past an error too: the documents that do not fit do not end a stream.
            for (int errors = 0; errors < 3 && outcomes.Count < 1000;)
            {
                if (stream.TryMoveNext(out SimdJsonError error))
                {
                    outcomes.Add(stream.CurrentOffset + " " + Write(stream.Current));
                }
                else
                {
                    outcomes.Add(stream.CurrentOffset + " " + error);
                    errors++;
                }
            }
            string thrown = "";
            try
            {
                foreach (T? value in parser.DeserializeMany<T>(json))
                {
                    thrown += Write(value);
                }
            }
            catch (SimdJsonException e)
            {
                thrown += e.Message;
            }
            outcomes.Add(thrown);
            return outcomes;
        }
    }

    [Fact]
    public void Mutated_streams_give_the_same_documents_and_the_same_errors()
    {
        var parsers = Parsers();
        var random = new Random(12);
        string[] documents =
        [
            "{\"Id\":1,\"Next\":{\"Id\":2}}", "{\"Id\":3,\"Children\":[{\"Id\":4},{\"a\\\"\":[1,2,{}]}]}", "null", "{}", "{\"Id\":5,\"x\":\"\\u00e9\\\\\"}",
            "{\"Id\":\"no\"}", "12", "[]", "{\"Id\":6}", "{\"Id\":7}", "{\"Next\":null,\"y\":-1.5}",
        ];
        for (int round = 0; round < 6000; round++)
        {
            var text = new StringBuilder();
            for (int k = random.Next(1, 8); k > 0; k--)
            {
                text.Append(documents[random.Next(documents.Length)]).Append(random.Next(3) == 0 ? " " : "\n");
            }
            byte[] json = Encoding.UTF8.GetBytes(text.ToString());
            SameStream<Node>(parsers, round % 4 == 0 ? json : Mutate(random, json));
        }
        Assert.All(parsers, p => Assert.True(p.Text.ReadsWithoutTape > 5000, $"{p.Text.ReadsWithoutTape} documents without a tape"));
    }

    // ------------------------------------------------------------------ arrays of numbers

    [Fact]
    public void Arrays_of_numbers_of_every_length_give_the_same_values()
    {
        var parsers = Parsers();
        var random = new Random(13);
        int[] lengths = [0, 1, 2, 3, 7, 8, 15, 31, 47, 48, 49, 55, 64, 127, 128, 129, 175, 176, 177, 255, 256, 257, 300, 1000];
        string[] names = ["Bytes", "SBytes", "Shorts", "UShorts", "Ints", "UInts", "Longs", "ULongs", "Floats", "Doubles", "Decimals", "IntList", "FloatList", "DoubleList"];
        int read = 0, rounds = 0;
        foreach (int length in lengths)
        {
            foreach (string name in names)
            {
                for (int kind = 0; kind < 8; kind++)
                {
                    string[] numbers = [.. Enumerable.Range(0, length).Select(_ => Number(name, kind))];
                    if (kind == 6 && length > 0)
                    {
                        // One of them is wrong, or has another form.
                        string[] others = ["1e1", "-0", "0.0", "1.5", "\"1\"", "null", "[1]", "{}", "01", "-", "1.", "99999999999999999999", "300", "-1", "1e400", "", "true", "1 2"];
                        numbers[random.Next(length)] = others[random.Next(others.Length)];
                    }
                    string separator = kind == 7 ? " , " : ",";
                    read += Same<NumberArrays>(parsers, Encoding.UTF8.GetBytes($"{{\"{name}\":[{string.Join(separator, numbers)}],\"Ints\":[1]}}")) ? 1 : 0;
                    rounds++;
                }
            }
        }
        Assert.True(read > rounds * 3 / 4, $"{read} of {rounds}");

        string Number(string name, int kind) => name switch
        {
            "Bytes" => random.Next(256).ToString(CultureInfo.InvariantCulture),
            "SBytes" => random.Next(-128, 128).ToString(CultureInfo.InvariantCulture),
            "Shorts" => random.Next(-32768, 32768).ToString(CultureInfo.InvariantCulture),
            "UShorts" => random.Next(65536).ToString(CultureInfo.InvariantCulture),
            "Ints" or "IntList" => (random.Next(int.MinValue, int.MaxValue) >> random.Next(32)).ToString(CultureInfo.InvariantCulture),
            "UInts" => ((uint)random.NextInt64(1L << 32) >> random.Next(32)).ToString(CultureInfo.InvariantCulture),
            "Longs" => (random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64)).ToString(CultureInfo.InvariantCulture),
            "ULongs" => ((ulong)random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64)).ToString(CultureInfo.InvariantCulture),
            "Decimals" => ((decimal)random.NextDouble() * random.Next(100000)).ToString(CultureInfo.InvariantCulture),
            _ => kind switch
            {
                0 => random.Next(1000).ToString(CultureInfo.InvariantCulture),
                1 => (random.NextDouble() - 0.5).ToString("R", CultureInfo.InvariantCulture),
                2 => ((float)(random.NextDouble() - 0.5)).ToString("R", CultureInfo.InvariantCulture),
                3 => Math.Round(random.NextDouble() * 100 - 50, 2).ToString("R", CultureInfo.InvariantCulture),
                4 => (random.NextDouble() * Math.Pow(10, random.Next(-50, 38))).ToString("R", CultureInfo.InvariantCulture),
                _ => random.Next(4) switch { 0 => "0", 1 => "-0.0", 2 => "0.5", _ => "1E-3" },
            },
        };
    }

    [Fact]
    public void Arrays_of_numbers_give_the_same_result_whatever_one_of_them_is()
    {
        // Every type, with one element of every form, after numbers that the usual loop reads or that it leaves to batches.
        var parsers = Parsers();
        string[] names = ["Bytes", "SBytes", "Shorts", "UShorts", "Ints", "UInts", "Longs", "ULongs", "Floats", "Doubles", "Decimals", "IntList", "FloatList", "DoubleList"];
        string[] others =
        [
            "0", "-0", "0.0", "-0.0", "-0.00", "0e0", "1", "-1", "1.5", "-1.50", "1e1", "1E+2", "-1e-2", "127", "128", "-128", "-129", "255", "256",
            "32767", "32768", "-32769", "65535", "65536", "2147483647", "2147483648", "-2147483648", "-2147483649", "4294967295", "4294967296",
            "999999999999999", "9999999999999999", "9007199254740993", "-999999999999999", "99999999999999999", "9223372036854775807",
            "9223372036854775808", "-9223372036854775808", "-9223372036854775809", "18446744073709551615", "18446744073709551616",
            "0.000000000000001", "-0.00000000000001", "12345678.1234567", "123456789.123456", "1234567890.123456", "0.1234567890123456789",
            "79228162514264337593543950335", "79228162514264337593543950336", "3.4e38", "1e400", "16777217", "16777217.0", "1.00000005960464",
            "01", "-01", "00", "00.5", "-", "+1", ".5", "-.5", "1.", "-1.", "1..5", "1.5.5", "1-5", "1e", "1e+", "1a", "1 2", "0x1", "NaN",
            "\"1\"", "\"\"", "null", "true", "false", "nul", "[]", "[1]", "{}", "{\"a\":1}", "", " ", " 7", "7 ", "\t7\r\n",
        ];
        string[][] fillers = [["1"], ["7", "0", "12"], ["0.12345678901234567", "1"]];
        int read = 0, rounds = 0;
        foreach (string name in names)
        {
            foreach (string other in others)
            {
                foreach ((int length, int place) in new[] { (1, 0), (2, 1), (3, 1), (50, 0), (50, 49), (130, 128) })
                {
                    string[] filler = fillers[length < NumberScratch.Worthwhile ? rounds % 2 : (name is "Floats" or "Doubles" or "FloatList" or "DoubleList" ? 2 : rounds % 2)];
                    string[] numbers = [.. Enumerable.Range(0, length).Select(i => i == place ? other : filler[i % filler.Length])];
                    read += Same<NumberArrays>(parsers, Encoding.UTF8.GetBytes($"{{\"{name}\":[{string.Join(',', numbers)}]}}")) ? 1 : 0;
                    rounds++;
                }
            }
        }
        Assert.InRange(read, rounds / 5, rounds * 4 / 5);
    }

    [Fact]
    public void Floats_are_rounded_once()
    {
        // Numbers around the middle of two floats, where a double rounded again would give the other one.
        var random = new Random(14);
        var texts = new List<string>();
        for (int i = 0; i < 4000; i++)
        {
            float f = BitConverter.Int32BitsToSingle(random.Next(0x7F80_0000));
            if (i % 4 == 0)
            {
                f = BitConverter.Int32BitsToSingle(random.Next(0x80_0000)); // the subnormal ones
            }
            double middle = ((double)f + MathF.BitIncrement(f)) / 2;
            string exact = middle.ToString("F160", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
            texts.Add(exact);
            texts.Add(exact + (exact.Contains('.', StringComparison.Ordinal) ? "0000001" : ".0000001"));
            texts.Add("-" + middle.ToString("R", CultureInfo.InvariantCulture));
            texts.Add(Math.BitDecrement(middle).ToString("R", CultureInfo.InvariantCulture));
        }
        int twice = 0;
        for (int i = 0; i < 4000; i++)
        {
            // In 16 characters: close enough to the middle for the double to be the middle itself, on the wrong side half the time.
            float f = 1 + random.NextSingle() * 8;
            double middle = ((double)f + MathF.BitIncrement(f)) / 2;
            string text = middle.ToString("F14", CultureInfo.InvariantCulture);
            texts.Add(text);
            twice += (float)double.Parse(text, CultureInfo.InvariantCulture) != float.Parse(text, CultureInfo.InvariantCulture) ? 1 : 0;
        }
        Assert.True(twice > 10, $"{twice} texts would be rounded twice");
        texts.RemoveAll(t => t.Contains('∞', StringComparison.Ordinal));
        texts.AddRange(["3.4028235e38", "3.4028236e38", "3.5e38", "-1e39", "1e300", "0", "-0", "0.0", "-0.0", "1", "0.5", "16777217", "18446744073709551615", "1e-46", "1e-320"]);
        float[] expected = [.. texts.Select(t => float.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture))];
        byte[] array = Encoding.UTF8.GetBytes($"{{\"Floats\":[{string.Join(',', texts)}],\"FloatList\":[{string.Join(',', texts.Take(20))}]}}");
        foreach ((SimdJsonParser tape, SimdJsonParser text) in Parsers())
        {
            foreach (SimdJsonParser parser in new[] { tape, text })
            {
                NumberArrays read = parser.Deserialize<NumberArrays>(array)!;
                Assert.Equal(expected.Select(BitConverter.SingleToInt32Bits), read.Floats!.Select(BitConverter.SingleToInt32Bits));
                Assert.Equal(expected.Take(20).Select(BitConverter.SingleToInt32Bits), read.FloatList!.Select(BitConverter.SingleToInt32Bits));
            }
        }
    }

    [Fact]
    public void Coordinates_give_the_same_values()
    {
        var random = new Random(15);
        var parsers = Parsers();
        for (int pairs = 1; pairs < 200; pairs += 7)
        {
            string text = string.Join(',', Enumerable.Range(0, pairs).Select(_ =>
                string.Create(CultureInfo.InvariantCulture, $"[{random.NextDouble() * 100:F17},{random.NextDouble() * -100:F17}]")));
            Assert.True(Same<NumberArrays>(parsers, Encoding.UTF8.GetBytes($"{{\"Pairs\":[{text}]}}")));
        }
    }

    // ------------------------------------------------------------------ sizes

    [Fact]
    public void Collections_hold_what_they_read()
    {
        foreach ((SimdJsonParser tape, SimdJsonParser text) in Parsers())
        {
            foreach (int length in new[] { 0, 1, 3, 4, 5, 15, 16, 17, 31, 32, 33, 64, 65, 100, 1000 })
            {
                string points = $"[{string.Join(',', Enumerable.Range(0, length).Select(i => $"{{\"X\":{i}}}"))}]";
                byte[] json = Encoding.UTF8.GetBytes($"{{\"Points\":{points},\"Blobs\":[{string.Join(',', Enumerable.Repeat("\"AQ==\"", length))}]}}");
                foreach (SimdJsonParser parser in new[] { tape, text })
                {
                    Collections read = parser.Deserialize<Collections>(json)!;
                    Assert.Equal(Enumerable.Range(0, length).Select(i => (double)i), read.Points!.Select(p => p.X));
                    Assert.Equal(length, read.Blobs!.Length);
                    Assert.All(read.Blobs, b => Assert.Equal([1], b));
                    Assert.InRange(((List<Point>)read.Points!).Capacity, length, Math.Max(64, length * 10 / 9 + 1));
                    Assert.Equal(length, parser.DeserializeList<Point>(Encoding.UTF8.GetBytes(points))!.Capacity);
                    Assert.Equal(length, parser.DeserializeArray<Point>(Encoding.UTF8.GetBytes(points))!.Length);
                }
            }
        }
    }

    /// <summary>The elements of an array, whatever its length, what they are and what is around it, and the room made for them.</summary>
    [Fact]
    public void GrowList_and_GrowArray_keep_the_elements_and_make_no_more_room_than_they_say()
    {
        Func<int, string>[] elements =
        [
            i => $"{{\"a\":{i},\"b\":[1,2]}}",                                                            // all alike
            i => $"[{i}]",
            i => $"\"{i}\"",
            i => i % 3 == 0 ? $"{{\"a\":{i}}}" : $"{{\"a\":{i},\"b\":[{{}},{{}}]}}",                         // of various sizes
            i => i == 0 ? "{\"a\":[" + string.Join(",", Enumerable.Repeat("{}", 50)) + "]}" : "{}",       // the first unlike the others
            i => i % 2 == 0 ? $"{i}" : "[[],[]]",
            i => i < 5 ? "{}" : "[1,2,3,4,5,6,7,8,9]",
        ];
        foreach (Func<int, string> element in elements)
        {
            foreach (int count in (ReadOnlySpan<int>)[1, 2, 3, 4, 5, 8, 9, 16, 17, 20, 31, 33, 63, 64, 65, 100, 1000])
            {
                foreach (string after in (ReadOnlySpan<string>)["", ",{},[],{}", "," + string.Join(",", Enumerable.Repeat("{\"c\":[[1]]}", 3000))])
                {
                    string[] expected = [.. Enumerable.Range(0, count).Select(element)];
                    string json = "[[" + string.Join(",", expected) + "]" + after + "]";
                    foreach (bool mode in Modes)
                    {
                        Assert.Equal(SimdJsonError.None, ReadProbe(mode, json, (ref SimdJsonReader reader) => Elements(ref reader, expected, array: false), out bool textRead));
                        Assert.Equal(mode, textRead);
                        Assert.Equal(SimdJsonError.None, ReadProbe(mode, json, (ref SimdJsonReader reader) => Elements(ref reader, expected, array: true), out textRead));
                        Assert.Equal(mode, textRead);
                    }
                }
            }
        }
        // What the pool gives next holds nothing of it.
        Assert.All(System.Buffers.ArrayPool<string>.Shared.Rent(16), Assert.Null);

        static bool Elements(ref SimdJsonReader reader, string[] expected, bool array)
        {
            Assert.True(reader.ReadElement());
            int start = reader.Position, hint = reader.GetCountHint(), count = 0;
            var list = new List<string>(hint);
            string[] elements = new string[hint];
            while (reader.ReadElement())
            {
                string value = expected[count];
                reader.Skip();
                if (array)
                {
                    if (count == elements.Length)
                    {
                        reader.GrowArray(ref elements, start);
                        Assert.InRange(elements.Length, count + 1, 36 * (count + 65));   // the pool rounds up to a power of two
                    }
                    elements[count] = value;
                }
                else
                {
                    if (list.Count == list.Capacity)
                    {
                        reader.GrowList(list, start);
                        Assert.InRange(list.Capacity, count + 1, 18 * (count + 65));
                        if (expected.Length <= 64 && expected.All(e => e.StartsWith("{\"a\"", StringComparison.Ordinal) && e.EndsWith("2]}", StringComparison.Ordinal)))
                        {
                            Assert.Equal(expected.Length, list.Capacity);   // at the first element
                        }
                    }
                    list.Add(value);
                }
                count++;
            }
            Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
            if (array && count != elements.Length)
            {
                SimdJsonReader.TrimArray(ref elements, count);
            }
            Assert.Equal(expected, array ? elements : list);
            while (reader.ReadElement())
            {
                reader.Skip();
            }
            return reader.TokenType == SimdJsonTokenType.EndArray;
        }
    }

    [Fact]
    public void Lists_hold_no_more_room_than_their_elements_need()
    {
        var parser = new SimdJsonParser();
        foreach (int count in (ReadOnlySpan<int>)[0, 1, 2, 3, 5, 20, 64, 65, 200, 1000])
        {
            byte[] json = Encoding.UTF8.GetBytes("[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"{{\"Value\":\"{i}\"}}")) + "]");
            List<StringHolder?> list = parser.DeserializeList<StringHolder>(json)!;
            Assert.Equal(Enumerable.Range(0, count).Select(i => i.ToString(CultureInfo.InvariantCulture)), list.Select(h => h!.Value));
            Assert.Equal(count, list.Capacity);
        }
    }

    // ------------------------------------------------------------------ types written by hand

    [Fact]
    public void Types_written_by_hand_are_read_from_a_tape()
    {
        foreach ((_, SimdJsonParser parser) in Parsers())
        {
            Weather weather = parser.Deserialize<Weather>("{\"History\":[1,2.5],\"Temperature\":3}"u8)!;
            Assert.Equal(3.0, weather.Temperature.Degrees);
            Assert.Equal([1.0, 2.5], weather.History!.Select(c => c.Degrees));
            Assert.Equal(0, parser.ReadsWithoutTape);
            Assert.Equal(1.0, parser.DeserializeList<Celsius>("[1]"u8)![0].Degrees);
            Assert.Equal(0, parser.ReadsWithoutTape);
        }
    }

    private static readonly bool[] Modes = [false, true];

    private static SimdJsonError ReadProbe(bool withoutTape, string json, Probe.Read code, out bool textRead)
    {
        // A failed assertion must not be taken for a reason to read again from a tape.
        Exception? failure = null;
        Probe.Code = (ref SimdJsonReader reader) =>
        {
            try
            {
                return failure is null && code(ref reader);
            }
            catch (Exception e)
            {
                failure ??= e;
                throw;
            }
        };
        var parser = new SimdJsonParser { WithoutTape = withoutTape };
        SimdJsonError error = parser.TryDeserialize(Encoding.UTF8.GetBytes(json), out Probe? _);
        if (failure is not null)
        {
            ExceptionDispatchInfo.Throw(failure);
        }
        textRead = parser.ReadsWithoutTape == 1;
        return error;
    }

    [Fact]
    public void Names_and_strings_are_read_whole_wherever_their_escape_is()
    {
        // Every length around the sizes of the vectors, with one escape or one character beyond ASCII at every place.
        for (int length = 1; length <= 70; length++)
        {
            var expected = new List<string>();
            var json = new StringBuilder("{");
            foreach ((string raw, string character) in new[] { ("a", "a"), ("\\n", "\n"), ("\\\\", "\\"), ("\\\"", "\""), ("\u00e9", "\u00e9") })
            {
                int size = Encoding.UTF8.GetByteCount(raw);
                for (int place = 0; place + size <= length; place++)
                {
                    string before = Letters(0, place), after = Letters(place + size, length);
                    json.Append(expected.Count == 0 ? "" : ",").Append($"\"{before}{raw}{after}\":\"{before}{raw}{after}\"");
                    expected.Add(before + character + after);
                }
            }
            json.Append('}');
            foreach (bool mode in Modes)
            {
                foreach (bool asString in new[] { false, true })
                {
                    SimdJsonError error = ReadProbe(mode, json.ToString(), (ref SimdJsonReader reader) =>
                    {
                        foreach (string text in expected)
                        {
                            if (asString)
                            {
                                Assert.True(reader.ReadProperty(out string? key));
                                Assert.Equal(text, key);
                                Assert.Equal(text, reader.GetString());
                                Assert.True(reader.TryGetString(out string? value));
                                Assert.Equal(text, value);
                            }
                            else
                            {
                                Assert.True(reader.ReadProperty(out ReadOnlySpan<byte> name));
                                Assert.Equal(text, Encoding.UTF8.GetString(name));
                                Assert.True(reader.TryGetUtf8String(out ReadOnlySpan<byte> utf8));
                                Assert.Equal(text, Encoding.UTF8.GetString(utf8));
                            }
                        }
                        return !reader.ReadProperty(out string? _);
                    }, out bool textRead);
                    Assert.Equal(SimdJsonError.None, error);
                    Assert.Equal(mode, textRead);
                }
            }
        }

        static string Letters(int from, int to) => string.Concat(Enumerable.Range(from, to - from).Select(i => (char)('a' + (i % 26))));
    }

    [Fact]
    public void A_type_written_by_hand_can_read_both_ways()
    {
        foreach (bool mode in Modes)
        {
            var seen = new List<string>();
            SimdJsonError error = ReadProbe(mode, """{"a":1,"b":["x","y"],"c\n":{"d":true,"e":null},"f":[],"g":[1,2,3],"h":[4.5,5],"i":[{},{}]}""", (ref SimdJsonReader reader) =>
            {
                seen.Clear();
                Assert.Equal(SimdJsonTokenType.StartObject, reader.TokenType);
                Assert.True(reader.ReadProperty(out ReadOnlySpan<byte> name));
                Assert.Equal("a", Encoding.UTF8.GetString(name));
                Assert.Equal(1.0, reader.GetDouble());
                bool expected = reader.TryReadProperty("\"b\":"u8);
                Assert.Equal(mode, expected); // on a tape it is never taken
                if (!expected)
                {
                    Assert.True(reader.ReadProperty(out name));
                    Assert.Equal("b", Encoding.UTF8.GetString(name));
                }
                Assert.Equal(2, reader.GetCountHint());
                while (reader.ReadElement())
                {
                    Assert.True(reader.TryGetUtf8String(out ReadOnlySpan<byte> text));
                    seen.Add(Encoding.UTF8.GetString(text));
                }
                Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
                Assert.False(reader.TryReadProperty("\"x\":"u8));
                Assert.True(reader.ReadProperty(out string? key));
                Assert.Equal("c\n", key);
                Assert.Equal(2, reader.GetCountHint());
                while (reader.ReadProperty(out key))
                {
                    seen.Add(key + reader.TokenType);
                }
                Assert.Equal(SimdJsonTokenType.EndObject, reader.TokenType);
                Assert.True(reader.ReadProperty(out key));
                Assert.Equal(0, reader.GetCountHint());
                Assert.False(reader.ReadElement());
                Assert.True(reader.ReadProperty(out key));
                Assert.True(reader.TryReadNumbers("long[]", "long", out long[]? longs));
                Assert.Equal([1, 2, 3], longs!);
                Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
                Assert.True(reader.ReadProperty(out key));
                Assert.True(reader.TryReadNumbers("List<decimal>", "decimal", out List<decimal>? decimals));
                Assert.Equal([4.5m, 5m], decimals);
                Assert.True(reader.ReadProperty(out key));
                Assert.Equal(mode ? 0 : 2, reader.GetCountHint()); // not known without a tape
                reader.Skip();
                Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
                Assert.False(reader.ReadProperty(out key));
                Assert.Null(key);
                return reader.TokenType == SimdJsonTokenType.EndObject;
            }, out bool textRead);
            Assert.Equal(SimdJsonError.None, error);
            Assert.Equal(mode, textRead);
            Assert.Equal(["x", "y", "dTrue", "eNull"], seen);
        }
    }

    [Fact]
    public void What_needs_a_tape_throws_without_one()
    {
        int thrown = 0;
        SimdJsonError error = ReadProbe(true, "{\"a\":[1]}", (ref SimdJsonReader reader) =>
        {
            reader.ReadProperty(out string? _);
            try { Assert.Equal(1, reader.GetArrayLength()); } catch (InvalidOperationException) { thrown++; }
            try { Assert.Equal(1, reader.GetElement().GetArrayLength()); } catch (InvalidOperationException) { thrown++; }
            try { Assert.True(reader.Read()); } catch (InvalidOperationException) { thrown++; }
            // Refused without a tape, and read again from one, where the same members work.
            return reader.TokenType == SimdJsonTokenType.Number;
        }, out bool textRead);
        Assert.Equal(SimdJsonError.None, error);
        Assert.False(textRead);
        Assert.Equal(3, thrown);
    }

    [Theory]
    [InlineData("[]", 0)]
    [InlineData("[1]", 1)]
    [InlineData("[1,\"a\",true,null]", 4)]
    [InlineData("[{}]", 0)]
    [InlineData("[[]]", 0)]
    [InlineData("[{},{}]", 0)]
    [InlineData("[1,[]]", 0)]
    [InlineData("[1,2,{\"a\":1}]", 0)]
    [InlineData("{}", 0)]
    [InlineData("{\"a\":1}", 1)]
    [InlineData("{\"a\":1,\"b\":2}", 2)]
    [InlineData("{\"a\":{}}", 0)]
    [InlineData("{\"a\":1,\"b\":[]}", 0)]
    [InlineData("{\"a\":[1],\"b\":2}", 0)]
    public void A_count_is_exact_or_unknown(string json, int withoutTape)
    {
        SimdJsonElement root = new SimdJsonParser().Parse(Encoding.UTF8.GetBytes(json));
        int count = root.ValueKind == SimdJsonValueKind.Array ? root.GetArrayLength() : root.EnumerateObject().Count();
        Assert.True(withoutTape == 0 || withoutTape == count);
        foreach (bool mode in Modes)
        {
            Assert.Equal(SimdJsonError.None, ReadProbe(mode, json, (ref SimdJsonReader reader) =>
            {
                Assert.Equal(mode ? withoutTape : count, reader.GetCountHint());
                reader.Skip();
                return true;
            }, out bool textRead));
            Assert.Equal(mode, textRead);
        }
    }

    [Fact]
    public void A_type_that_returns_before_its_end_is_refused_both_ways()
    {
        foreach (bool mode in Modes)
        {
            Assert.Equal(SimdJsonError.None, ReadProbe(mode, "{\"a\":1}", (ref SimdJsonReader reader) => true, out bool textRead));
            Assert.False(textRead); // at the root, the rest of the value is only skipped, by the tape
        }
        foreach ((SimdJsonParser tape, SimdJsonParser text) in Parsers())
        {
            Probe.Code = (ref SimdJsonReader reader) => true;
            SimdJsonError expected = tape.TryDeserializeList("[{\"a\":1},{}]"u8, out List<Probe?>? _, out SimdJsonException? exception);
            SimdJsonError actual = text.TryDeserializeList("[{\"a\":1},{}]"u8, out List<Probe?>? _, out SimdJsonException? other);
            Assert.Equal(SimdJsonError.InvalidValue, expected);
            Assert.Equal(Describe(expected, exception), Describe(actual, other));
            Assert.Contains("returned before the end of its value", other!.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_parser_used_during_its_own_read_is_detected()
    {
        foreach (bool mode in Modes)
        {
            var parser = new SimdJsonParser { WithoutTape = mode };
            Probe.Code = (ref SimdJsonReader reader) =>
            {
                parser.Parse("[1,2,3,4,5,6,7,8,9]"u8);
                reader.Skip();
                return true;
            };
            Assert.Throws<InvalidOperationException>(() => parser.Deserialize<Probe>("{\"a\":1}"u8));
        }
    }

    [Fact]
    public void Exceptions_of_the_type_come_after_the_errors_of_the_document()
    {
        foreach ((SimdJsonParser tape, SimdJsonParser text) in Parsers())
        {
            foreach (SimdJsonParser parser in new[] { tape, text })
            {
                Assert.Equal(1, parser.Deserialize<ThrowingSetter>("{\"Value\":1,\"Name\":\"a\"}"u8)!.Value);
                Assert.Throws<ArgumentOutOfRangeException>(() => parser.Deserialize<ThrowingSetter>("{\"Value\":-1,\"Name\":\"a\"}"u8));
                Assert.Throws<SimdJsonException>(() => parser.Deserialize<ThrowingSetter>("{\"Value\":-1,\"Name\":\"a}"u8));
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                {
                    foreach (ThrowingSetter? _ in parser.DeserializeMany<ThrowingSetter>("{\"Value\":1} {\"Value\":-1}"u8))
                    {
                    }
                });
            }
            Assert.Equal(2, text.ReadsWithoutTape);
        }
    }

    [Fact]
    public void The_same_parser_goes_from_one_way_to_the_other()
    {
        foreach ((_, SimdJsonParser parser) in Parsers())
        {
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(1, parser.Deserialize<Node>("{\"Id\":1,\"a\":\"\\n\"}"u8)!.Id);
                Assert.Equal(5, parser.Parse("[1,2,3,4,5]"u8).GetArrayLength());
                Assert.Equal(SimdJsonError.UnexpectedType, parser.TryDeserialize("{\"Id\":[]}"u8, out Node? _));
                Assert.Equal(2, parser.Deserialize<Node>("{\"Id\":2}"u8)!.Id);
            }
            Assert.Equal(6, parser.ReadsWithoutTape);
        }
    }
}
