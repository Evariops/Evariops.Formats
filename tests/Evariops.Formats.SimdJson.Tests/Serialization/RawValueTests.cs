using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>A value kept as its text.</summary>
public sealed class RawText : ISimdJsonSerializable<RawText>
{
    public string Text { get; private init; } = "";

    public static bool ReadsWithoutTape => true;

    public static bool TryReadJson(ref SimdJsonReader reader, out RawText? value)
    {
        value = null;
        if (!reader.TryReadRawValue(out ReadOnlySpan<byte> json))
        {
            return false;
        }
        value = new RawText { Text = Encoding.UTF8.GetString(json) };
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, RawText? value) => writer.WriteRaw(Encoding.UTF8.GetBytes(value?.Text ?? "null"));
}

/// <summary>
/// A walk through a document that keeps the text of some values, skips others and enters the rest, all at random. The same walk
/// through System.Text.Json's elements keeps the same texts.
/// </summary>
public sealed class RawWalk : ISimdJsonSerializable<RawWalk>
{
    /// <summary>Set by the tests of one class, which run one after the other.</summary>
    public static int Seed { get; set; }

    public List<string> Texts { get; } = [];

    public static bool ReadsWithoutTape => true;

    public static bool TryReadJson(ref SimdJsonReader reader, out RawWalk? value)
    {
        value = new RawWalk();
        return Walk(ref reader, new Random(Seed), value.Texts);
    }

    public static void WriteJson(ref SimdJsonWriter writer, RawWalk? value) => writer.WriteNull();

    private static bool Walk(ref SimdJsonReader reader, Random random, List<string> texts)
    {
        int choice = random.Next(4);
        if (choice == 0)
        {
            reader.Skip();
            return reader.TokenType != SimdJsonTokenType.None;
        }
        if (choice == 1 || reader.TokenType is not (SimdJsonTokenType.StartArray or SimdJsonTokenType.StartObject))
        {
            bool read = reader.TryReadRawValue(out ReadOnlySpan<byte> json);
            texts.Add(Encoding.UTF8.GetString(json));
            return read;
        }
        if (reader.TokenType == SimdJsonTokenType.StartArray)
        {
            while (reader.ReadElement())
            {
                if (!Walk(ref reader, random, texts))
                {
                    return false;
                }
            }
            return reader.TokenType == SimdJsonTokenType.EndArray;
        }
        while (reader.ReadProperty(out ReadOnlySpan<byte> _))
        {
            if (!Walk(ref reader, random, texts))
            {
                return false;
            }
        }
        return reader.TokenType == SimdJsonTokenType.EndObject;
    }

    public static void Walk(JsonElement element, Random random, List<string> texts)
    {
        int choice = random.Next(4);
        if (choice == 0)
        {
            return;
        }
        if (choice == 1 || element.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object))
        {
            texts.Add(element.GetRawText());
            return;
        }
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in element.EnumerateArray())
            {
                Walk(item, random, texts);
            }
            return;
        }
        foreach (JsonProperty property in element.EnumerateObject())
        {
            Walk(property.Value, random, texts);
        }
    }
}

/// <summary>
/// <see cref="SimdJsonReader.TryReadRawValue"/>: the text that System.Text.Json's <see cref="JsonElement.GetRawText"/> gives, on
/// every kernel, with and without a tape, for single documents and for streams.
/// </summary>
public class RawValueTests
{
    private const int Depth = SimdJsonParser.DefaultMaxDepth;

    private static readonly SimdJsonParser[] Parsers =
        [.. Kernels.Supported.SelectMany(k => new[] { true, false }.Select(text => new SimdJsonParser(k, deserializeMaxDepth: Depth) { WithoutTape = text }))];

    private static void CheckWalk(byte[] json, int seed)
    {
        RawWalk.Seed = seed;
        var expected = new List<string>();
        using (JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = Depth }))
        {
            RawWalk.Walk(document.RootElement, new Random(seed), expected);
        }
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(expected, parser.Deserialize<RawWalk>(json)!.Texts);

            // Among others in a stream, where the document does not start the text.
            byte[] lines = [.. "\uFEFF [1.50] "u8, .. json, .. "\n{\"a\" : [ 1e2 ]}"u8];
            int documents = 0;
            foreach (RawWalk? walk in parser.DeserializeMany<RawWalk>(lines))
            {
                if (documents++ == 1)
                {
                    Assert.Equal(expected, walk!.Texts);
                }
            }
            Assert.Equal(3, documents);
        }
    }

    [Fact]
    public void Random_documents_give_the_text_of_their_values()
    {
        var random = new RandomJson(2024);
        for (int round = 0; round < 3000; round++)
        {
            CheckWalk(random.Document(), round);
        }
    }

    public static TheoryData<string> Files => [.. TestData.ExampleFiles];

    [Theory]
    [MemberData(nameof(Files))]
    public void Reference_files_give_the_text_of_their_values(string file)
    {
        TestData.Require();
        byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file));
        for (int seed = 0; seed < 3; seed++)
        {
            CheckWalk(json, seed);
        }
    }

    [Theory]
    [InlineData("""{ "a" : [ 1 , { "b" : null } ] , "c" : 2 }""")]
    [InlineData("""{"a":"\u0041\/\"\\","b":"é\n"}""")]
    [InlineData("""{"a":"","b":"\\","c":"\"","d":"\\\""}""")]
    [InlineData("""[0.10,1e2,1E+2,-0,-0.0,12345678901234567890123,1.00000000000000000001,18446744073709551615]""")]
    [InlineData("""[true , false , null , "x" , [ ] , { } ]""")]
    [InlineData("""[-74.00597310000001,40.71427780000001,-73.99999999999999,40.70000000000001 , 0.10]""")]
    public void The_text_is_that_of_the_document(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        string[] expected = [.. Children(json)];
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(json, parser.Deserialize<RawText>([.. " \n"u8, .. utf8, .. " "u8])!.Text);
            Assert.Equal(json, parser.Deserialize<RawText>([0xEF, 0xBB, 0xBF, .. utf8])!.Text);
            RawText?[] values = json[0] == '['
                ? parser.DeserializeArray<RawText>(utf8)!
                : [.. parser.Deserialize<RawHolder>(utf8)!.Values!.Values];
            Assert.Equal(expected, values.Select(v => v!.Text));
        }

        static IEnumerable<string> Children(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            return [.. root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().Select(e => e.GetRawText()) : root.EnumerateObject().Select(p => p.Value.GetRawText())];
        }
    }

    [Theory]
    [InlineData("12")]
    [InlineData(" -1.50 ")]
    [InlineData("\"a\\u0041\"")]
    [InlineData(" null")]
    [InlineData("true ")]
    public void A_root_scalar_gives_its_text(string json)
    {
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(json.Trim(), parser.Deserialize<RawText>(Encoding.UTF8.GetBytes(json))!.Text);
        }
    }

    [Fact]
    public void Types_that_hold_raw_values_are_read_without_a_tape()
    {
        var parser = new SimdJsonParser();
        Assert.Equal("{ \"b\" : 1 }", parser.Deserialize<Envelope>("{\"Kind\":\"k\",\"Payload\":{ \"b\" : 1 }}"u8)!.Payload!.Text);
        Assert.Equal(1, parser.ReadsWithoutTape);
    }

    [Fact]
    public void Coordinates_keep_their_text_too()
    {
        // Enough long numbers for a parser of batches to choose the tape and to parse them eight at a time, which uses up the
        // positions that it had found. The others read them from the text, unless told to go through a tape.
        string coordinates = string.Join(" , ", Enumerable.Range(0, 400).Select(i => $"[-{i}.0059731000000{i:D3}0, 4{i}.71427780000{i:D3}00]"));
        string json = $"{{\"Kind\":\"line\",\"Payload\":[{coordinates}]}}";
        foreach (SimdJsonParser parser in Parsers)
        {
            int before = parser.ReadsWithoutTape;
            Assert.Equal($"[{coordinates}]", parser.Deserialize<Envelope>(Encoding.UTF8.GetBytes(json))!.Payload!.Text);
            bool batches = parser.Implementation is SimdJsonImplementation.Avx512 or SimdJsonImplementation.Avx2;
            Assert.Equal(before + (parser.WithoutTape && !batches ? 1 : 0), parser.ReadsWithoutTape);
        }
    }

    [Theory]
    [InlineData("{\"Payload\":{\"a\":01}}")]
    [InlineData("{\"Payload\":{\"a\":[1,]}}")]
    [InlineData("{\"Payload\":{\"a\":\"\\x\"}}")]
    [InlineData("{\"Payload\":\"\\x\"}")]
    [InlineData("{\"Payload\":1.}")]
    [InlineData("{\"Payload\":1e400}")]
    [InlineData("{\"Payload\":nul}")]
    [InlineData("{\"Payload\":[}")]
    [InlineData("{\"Payload\":[1}")]
    [InlineData("{\"Payload\":")]
    [InlineData("{\"Payload\":\"a")]
    [InlineData("{\"Payload\":[[[")]
    [InlineData("{\"Payload\":1 2}")]
    [InlineData("{\"Payload\":tru")]
    [InlineData("[1")]
    [InlineData("\"")]
    public void Invalid_JSON_is_refused_as_everywhere(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        SimdJsonError expected = new SimdJsonParser().TryParse(utf8, out _);
        Assert.NotEqual(SimdJsonError.None, expected);
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(expected, parser.TryDeserialize(utf8, out Envelope? _));
            Assert.Equal(expected, parser.TryDeserialize(utf8, out RawText? _));
        }
    }

    [Theory]
    [InlineData("[1,]")]
    [InlineData("[01]")]
    [InlineData("{\"a\":nul}")]
    [InlineData("[\"\\x\"]")]
    [InlineData("[[1}]")]
    [InlineData("{\"a\" 1}")]
    public void The_text_of_an_invalid_value_is_never_given(string json)
    {
        foreach (SimdJsonParser parser in Parsers)
        {
            RawSeen.Texts = 0;
            Assert.NotEqual(SimdJsonError.None, parser.TryDeserialize(Encoding.UTF8.GetBytes(json), out RawSeen? _));
            Assert.Equal(0, RawSeen.Texts);
        }
    }

    [Fact]
    public void Values_deeper_than_the_limit_are_refused()
    {
        foreach (bool text in new[] { true, false })
        {
            var parser = new SimdJsonParser(deserializeMaxDepth: 100) { WithoutTape = text };
            foreach (int depth in new[] { 1, 63, 64, 65, 99, 100, 101 })
            {
                string nested = new string('[', depth - 1) + "[ 1 ]" + new string(']', depth - 1);
                SimdJsonError error = parser.TryDeserialize(Encoding.UTF8.GetBytes($"[{nested}]"), out RawArray? value);
                Assert.Equal(depth < 100 ? SimdJsonError.None : SimdJsonError.DepthExceeded, error);
                Assert.Equal(depth < 100 ? nested : null, value?.Items![0]!.Text);
            }
        }
    }

    [Fact]
    public void A_reader_without_the_text_writes_the_value_again()
    {
        SimdJsonElement root = new SimdJsonParser().Parse("""{ "a" : [ 0.10 , 1e2, "\u0041" ] , "b" : 1.0 }"""u8);
        SimdJsonReader reader = root.CreateReader();
        Assert.True(reader.Read());
        Assert.True(reader.ReadProperty(out string? name));
        Assert.True(reader.TryReadRawValue(out ReadOnlySpan<byte> json));
        Assert.Equal("a [0.1,100.0,\"A\"]", name + " " + Encoding.UTF8.GetString(json));
        Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
        Assert.True(reader.ReadProperty(out name));
        Assert.True(reader.TryReadRawValue(out json));
        Assert.Equal("b 1.0", name + " " + Encoding.UTF8.GetString(json));
        Assert.False(reader.ReadProperty(out name));
        Assert.Equal(SimdJsonTokenType.EndObject, reader.TokenType);
    }

    [Fact]
    public void Anything_but_the_start_of_a_value_throws()
    {
        SimdJsonReader reader = new SimdJsonParser().Parse("{\"a\":[]}"u8).CreateReader();
        AssertThrows(ref reader); // before the first token
        reader.Read();
        reader.Read();
        Assert.Equal(SimdJsonTokenType.PropertyName, reader.TokenType);
        AssertThrows(ref reader);
        reader.Read();
        Assert.True(reader.TryReadRawValue(out _));
        AssertThrows(ref reader); // on the closing bracket
        Assert.Throws<InvalidOperationException>(() => new SimdJsonParser().Deserialize<RawTwice>("[1]"u8));

        static void AssertThrows(ref SimdJsonReader reader)
        {
            try
            {
                reader.TryReadRawValue(out _);
            }
            catch (InvalidOperationException)
            {
                return;
            }
            Assert.Fail("no exception");
        }
    }

    [Fact]
    public void A_scalar_can_be_read_after_its_text()
    {
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(["1.50 1.50 1.5", "2 2 2", "-7e1 -7e1 -70"], parser.DeserializeArray<TextAndValue>("[1.50, 2 ,-7e1]"u8)!.Select(v => v!.All));
        }
    }

    [Fact]
    public void Reading_the_text_allocates_nothing()
    {
        byte[] json = Encoding.UTF8.GetBytes($"{{\"a\":[{string.Join(",", Enumerable.Range(0, 200))}],\"b\":\"x\"}}");
        foreach (SimdJsonParser parser in Parsers)
        {
            parser.Deserialize<RawLength>(json);
            long before = GC.GetAllocatedBytesForCurrentThread();
            RawLength length = parser.Deserialize<RawLength>(json);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(json.Length, length.Value);
        }
    }

    /// <summary>The length of a text: a struct, so that the read has nothing to allocate.</summary>
    private readonly struct RawLength : ISimdJsonSerializable<RawLength>
    {
        public int Value { get; private init; }

        public static bool ReadsWithoutTape => true;

        public static bool TryReadJson(ref SimdJsonReader reader, out RawLength value)
        {
            bool read = reader.TryReadRawValue(out ReadOnlySpan<byte> json);
            value = new RawLength { Value = json.Length };
            return read;
        }

        public static void WriteJson(ref SimdJsonWriter writer, RawLength value) => writer.WriteNull();
    }

    private sealed class TextAndValue : ISimdJsonSerializable<TextAndValue>
    {
        public string All { get; private init; } = "";

        public static bool ReadsWithoutTape => true;

        public static bool TryReadJson(ref SimdJsonReader reader, out TextAndValue? value)
        {
            value = null;
            if (!reader.TryReadRawValue(out ReadOnlySpan<byte> first) || !reader.TryReadRawValue(out ReadOnlySpan<byte> second) || !reader.TryGetDouble(out double number))
            {
                return false;
            }
            value = new TextAndValue { All = string.Create(CultureInfo.InvariantCulture, $"{Encoding.UTF8.GetString(first)} {Encoding.UTF8.GetString(second)} {number}") };
            return true;
        }

        public static void WriteJson(ref SimdJsonWriter writer, TextAndValue? value) => writer.WriteNull();
    }

    /// <summary>Counts the texts that it was given, whatever becomes of the read.</summary>
    private sealed class RawSeen : ISimdJsonSerializable<RawSeen>
    {
        public static int Texts { get; set; }

        public static bool ReadsWithoutTape => true;

        public static bool TryReadJson(ref SimdJsonReader reader, out RawSeen? value)
        {
            value = new RawSeen();
            bool read = reader.TryReadRawValue(out _);
            Texts += read ? 1 : 0;
            return read;
        }

        public static void WriteJson(ref SimdJsonWriter writer, RawSeen? value) => writer.WriteNull();
    }

    private sealed class RawTwice : ISimdJsonSerializable<RawTwice>
    {
        public static bool ReadsWithoutTape => true;

        public static bool TryReadJson(ref SimdJsonReader reader, out RawTwice? value)
        {
            value = new RawTwice();
            return reader.TryReadRawValue(out _) && reader.TryReadRawValue(out _); // from the closing bracket
        }

        public static void WriteJson(ref SimdJsonWriter writer, RawTwice? value) => writer.WriteNull();
    }

    private sealed class RawArray : ISimdJsonSerializable<RawArray>
    {
        public List<RawText?>? Items { get; private init; }

        public static bool ReadsWithoutTape => true;

        public static bool TryReadJson(ref SimdJsonReader reader, out RawArray? value)
        {
            var items = new List<RawText?>();
            value = null;
            while (reader.ReadElement())
            {
                if (!reader.TryReadValue(out RawText? item))
                {
                    return false;
                }
                items.Add(item);
            }
            value = new RawArray { Items = items };
            return reader.TokenType == SimdJsonTokenType.EndArray;
        }

        public static void WriteJson(ref SimdJsonWriter writer, RawArray? value) => writer.WriteNull();
    }
}

[SimdJsonSerializable]
public sealed partial class Envelope
{
    public string? Kind { get; set; }
    public RawText? Payload { get; set; }
}

/// <summary>An object of any shape: the text of each value.</summary>
public sealed class RawHolder : ISimdJsonSerializable<RawHolder>
{
    public Dictionary<string, RawText?>? Values { get; private init; }

    public static bool ReadsWithoutTape => true;

    public static bool TryReadJson(ref SimdJsonReader reader, out RawHolder? value)
    {
        var values = new Dictionary<string, RawText?>();
        value = null;
        while (reader.ReadProperty(out string? key))
        {
            if (!reader.TryReadValue(out RawText? text))
            {
                return false;
            }
            values[key] = text;
        }
        value = new RawHolder { Values = values };
        return reader.TokenType == SimdJsonTokenType.EndObject;
    }

    public static void WriteJson(ref SimdJsonWriter writer, RawHolder? value) => writer.WriteNull();
}
