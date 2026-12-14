using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests;

public class ReaderTests
{
    /// <summary>Reads both documents token by token and checks that they agree (types, strings, numbers bit for bit).</summary>
    private static void AssertSameTokens(byte[] json, SimdJsonReader reader, string what)
    {
        var expected = new Utf8JsonReader(json);
        int token = 0;
        while (expected.Read())
        {
            Assert.True(reader.Read(), $"{what}: reader ended early at token {token}");
            SimdJsonTokenType expectedType = expected.TokenType switch
            {
                JsonTokenType.StartObject => SimdJsonTokenType.StartObject,
                JsonTokenType.EndObject => SimdJsonTokenType.EndObject,
                JsonTokenType.StartArray => SimdJsonTokenType.StartArray,
                JsonTokenType.EndArray => SimdJsonTokenType.EndArray,
                JsonTokenType.PropertyName => SimdJsonTokenType.PropertyName,
                JsonTokenType.String => SimdJsonTokenType.String,
                JsonTokenType.Number => SimdJsonTokenType.Number,
                JsonTokenType.True => SimdJsonTokenType.True,
                JsonTokenType.False => SimdJsonTokenType.False,
                JsonTokenType.Null => SimdJsonTokenType.Null,
                _ => throw new InvalidOperationException(expected.TokenType.ToString()),
            };
            Assert.True(expectedType == reader.TokenType, $"{what}: token {token} is {reader.TokenType}, expected {expectedType}");
            switch (expectedType)
            {
                case SimdJsonTokenType.String:
                case SimdJsonTokenType.PropertyName:
                    Assert.Equal(expected.GetString(), reader.GetString());
                    break;
                case SimdJsonTokenType.Number:
                    // Integers are compared as integers ("-0" is the Int64 0, as in simdjson), doubles bit for bit.
                    if (reader.NumberType == SimdJsonNumberType.Double && expected.TryGetDouble(out double d))
                    {
                        double actualDouble = reader.GetDouble();
                        Assert.True(BitConverter.DoubleToInt64Bits(d) == BitConverter.DoubleToInt64Bits(actualDouble), $"{what}: token {token}: {Encoding.UTF8.GetString(expected.ValueSpan)} gives {actualDouble:R}, expected {d:R} ({reader.NumberType})");
                    }
                    if (expected.TryGetInt64(out long l))
                    {
                        Assert.True(reader.TryGetInt64(out long actual) && actual == l, $"{what}: token {token} as Int64");
                    }
                    break;
                case SimdJsonTokenType.True:
                case SimdJsonTokenType.False:
                    Assert.Equal(expected.GetBoolean(), reader.GetBoolean());
                    break;
            }
            token++;
        }
        Assert.False(reader.Read(), $"{what}: reader has extra tokens");
        Assert.Equal(SimdJsonTokenType.None, reader.TokenType);
    }

    [Fact]
    public void Tokens_match_Utf8JsonReader_on_real_files()
    {
        TestData.Require();
        var parser = new SimdJsonParser();
        foreach (string file in TestData.ExampleFiles)
        {
            byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file));
            if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF)
            {
                json = json[3..];
            }
            AssertSameTokens(json, parser.Parse(json).CreateReader(), file);
        }
    }

    [Fact]
    public void Tokens_match_Utf8JsonReader_on_random_documents()
    {
        var random = new RandomJson(4242);
        var parser = new SimdJsonParser();
        for (int i = 0; i < 2000; i++)
        {
            byte[] json = random.Document();
            AssertSameTokens(json, parser.Parse(json).CreateReader(), $"document {i}: {Encoding.UTF8.GetString(json)}");
        }
    }

    [Fact]
    public void Root_scalars_are_single_tokens()
    {
        var parser = new SimdJsonParser();
        foreach (string json in new[] { "42", "-1.5e3", "\"text\"", "true", "false", "null" })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            AssertSameTokens(bytes, parser.Parse(bytes).CreateReader(), json);
        }
    }

    [Fact]
    public void Reader_on_an_element_covers_only_that_value()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("""{"a":[1,{"b":2}],"c":3}"""u8);
        SimdJsonReader reader = root["a"u8].CreateReader();
        var tokens = new List<SimdJsonTokenType>();
        while (reader.Read())
        {
            tokens.Add(reader.TokenType);
        }
        Assert.Equal(
            [SimdJsonTokenType.StartArray, SimdJsonTokenType.Number, SimdJsonTokenType.StartObject, SimdJsonTokenType.PropertyName,
             SimdJsonTokenType.Number, SimdJsonTokenType.EndObject, SimdJsonTokenType.EndArray],
            tokens);
    }

    [Fact]
    public void Skip_moves_past_containers_and_property_values()
    {
        var parser = new SimdJsonParser();
        SimdJsonReader reader = parser.Parse("""{"skip":{"x":[1,2,{"y":3}]},"keep":"v","arr":[4,5],"n":7}"""u8).CreateReader();

        Assert.True(reader.Read());                 // {
        Assert.True(reader.Read());                 // "skip"
        Assert.True(reader.ValueEquals("skip"u8));
        reader.Skip();                              // past the value: positioned on its closing brace
        Assert.Equal(SimdJsonTokenType.EndObject, reader.TokenType);
        Assert.True(reader.Read());
        Assert.True(reader.ValueEquals("keep"u8));
        Assert.True(reader.Read());
        Assert.Equal("v", reader.GetString());
        Assert.True(reader.Read());                 // "arr"
        Assert.True(reader.Read());                 // [
        reader.Skip();
        Assert.Equal(SimdJsonTokenType.EndArray, reader.TokenType);
        Assert.True(reader.Read());                 // "n"
        reader.Skip();                              // scalar value: moves onto it
        Assert.Equal(7, reader.GetInt64());
        Assert.True(reader.Read());
        Assert.Equal(SimdJsonTokenType.EndObject, reader.TokenType);
        Assert.False(reader.Read());
    }

    [Fact]
    public void GetElement_switches_to_the_random_access_API()
    {
        var parser = new SimdJsonParser();
        SimdJsonReader reader = parser.Parse("""{"user":{"id":12,"name":"x"}}"""u8).CreateReader();
        reader.Read();
        reader.Read();
        reader.Read(); // the "user" object
        SimdJsonElement user = reader.GetElement();
        Assert.Equal(12, user["id"u8].GetInt64());
    }

    [Fact]
    public void Wrong_token_accessors_throw()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("[1]"u8);
        SimdJsonReader reader = root.CreateReader();
        reader.Read();
        try
        {
            reader.GetDouble();
            Assert.Fail("expected InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
        }
    }

    [Fact]
    public void A_reader_from_a_previous_parse_throws()
    {
        var parser = new SimdJsonParser();
        SimdJsonReader reader = parser.Parse("[1,2]"u8).CreateReader();
        Assert.True(reader.Read());
        parser.Parse("[3]"u8);
        try
        {
            reader.Read();
            Assert.Fail("expected InvalidOperationException");
        }
        catch (InvalidOperationException)
        {
        }
    }

    [Fact]
    public void A_reader_from_an_earlier_parse_throws_in_its_getters_too()
    {
        var parser = new SimdJsonParser();
        SimdJsonReader reader = parser.Parse("{\"a\":\"x\",\"n\":1.5,\"l\":[1,2]}"u8).CreateReader();
        reader.Read();
        reader.Read(); // the name "a"
        parser.Parse("[\"other\"]"u8);
        AssertStale(ref reader, (ref SimdJsonReader r) => _ = r.GetUtf8String(), "GetUtf8String");
        AssertStale(ref reader, (ref SimdJsonReader r) => _ = r.ValueEquals("a"u8), "ValueEquals");
        AssertStale(ref reader, (ref SimdJsonReader r) => _ = r.GetString(), "GetString");
        AssertStale(ref reader, (ref SimdJsonReader r) => r.Read(), "Read");

        reader = parser.Parse("{\"n\":1.5,\"l\":[1,2]}"u8).CreateReader();
        reader.Read();
        reader.Read();
        reader.Read(); // 1.5
        parser.Parse("[2.5]"u8);
        AssertStale(ref reader, (ref SimdJsonReader r) => _ = r.GetDouble(), "GetDouble");
        AssertStale(ref reader, (ref SimdJsonReader r) => _ = r.TryGetDecimal(out _), "TryGetDecimal");
    }

    private delegate void ReaderCall(ref SimdJsonReader reader);

    /// <summary>Asserts that <paramref name="call"/> throws, as a reader of a replaced document must.</summary>
    private static void AssertStale(ref SimdJsonReader reader, ReaderCall call, string what)
    {
        try
        {
            call(ref reader);
        }
        catch (InvalidOperationException)
        {
            return;
        }
        Assert.Fail($"{what} did not throw on a reader from an earlier parse");
    }
}
