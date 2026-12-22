using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests;

public class ParserTests
{
    private static SimdJsonElement ParseRoot(SimdJsonParser parser, string json)
        => parser.Parse(Encoding.UTF8.GetBytes(json));

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Parses_scalars_at_root(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        Assert.Equal(42, ParseRoot(parser, "42").GetInt64());
        Assert.Equal(-7, ParseRoot(parser, " -7 ").GetInt64());
        Assert.Equal(3.25, ParseRoot(parser, "3.25").GetDouble());
        Assert.True(ParseRoot(parser, "true").GetBoolean());
        Assert.False(ParseRoot(parser, "false").GetBoolean());
        Assert.True(ParseRoot(parser, "null").IsNull);
        Assert.Equal("héllo", ParseRoot(parser, "\"héllo\"").GetString());
        Assert.Equal("", ParseRoot(parser, "\"\"").GetString());
        Assert.Equal(ulong.MaxValue, ParseRoot(parser, "18446744073709551615").GetUInt64());
        Assert.Equal(long.MinValue, ParseRoot(parser, "-9223372036854775808").GetInt64());
    }

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Parses_nested_document(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        SimdJsonElement root = ParseRoot(parser, """
            {
              "id": 123456789012,
              "name": "simd\njson \u00e9\ud83d\ude00",
              "tags": ["a", "b", "c"],
              "nested": { "pi": 3.141592653589793, "ok": true, "nothing": null, "empty": {}, "list": [] },
              "matrix": [[1, 2], [3, 4], []]
            }
            """);

        Assert.Equal(SimdJsonValueKind.Object, root.ValueKind);
        Assert.Equal(5, root.GetPropertyCount());
        Assert.Equal(123456789012, root["id"u8].GetInt64());
        Assert.Equal("simd\njson é😀", root["name"].GetString());
        Assert.Equal(3, root["tags"].GetArrayLength());
        Assert.Equal("c", root["tags"][2].GetString());
        Assert.Equal(Math.PI, root["nested"]["pi"].GetDouble());
        Assert.True(root["nested"]["ok"].GetBoolean());
        Assert.True(root["nested"]["nothing"].IsNull);
        Assert.Equal(0, root["nested"]["empty"].GetPropertyCount());
        Assert.Equal(0, root["nested"]["list"].GetArrayLength());
        Assert.Equal(4, root["matrix"][1][1].GetInt64());
        Assert.Equal(0, root["matrix"][2].GetArrayLength());

        Assert.False(root.TryGetProperty("missing"u8, out _));
        Assert.Throws<KeyNotFoundException>(() => root["missing"]);
        Assert.Throws<IndexOutOfRangeException>(() => root["tags"][3]);
    }

    [Theory]
    [InlineData("", SimdJsonError.Empty)]
    [InlineData("   \n\t ", SimdJsonError.Empty)]
    [InlineData("[1,2", SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("[[1]", SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("{\"a\":{}", SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("{\"a\" 1}", SimdJsonError.InvalidStructure)]
    [InlineData("{1:1}", SimdJsonError.InvalidStructure)]
    [InlineData("[1,]", SimdJsonError.InvalidStructure)]
    [InlineData("[1 2]", SimdJsonError.InvalidStructure)]
    [InlineData("{} {}", SimdJsonError.TrailingContent)]
    [InlineData("1 2", SimdJsonError.TrailingContent)]
    [InlineData("\"abc", SimdJsonError.UnclosedString)]
    [InlineData("[\"a\tb\"]", SimdJsonError.UnescapedControlCharacter)]
    [InlineData("[\"\\x\"]", SimdJsonError.InvalidEscape)]
    [InlineData("[\"\\ud800\"]", SimdJsonError.InvalidEscape)]
    [InlineData("[\"\\udc00\"]", SimdJsonError.InvalidEscape)]
    [InlineData("[\"\\u12\"]", SimdJsonError.InvalidEscape)]
    [InlineData("[tru]", SimdJsonError.InvalidLiteral)]
    [InlineData("[truex]", SimdJsonError.InvalidLiteral)]
    [InlineData("[fals]", SimdJsonError.InvalidLiteral)]
    [InlineData("[nul]", SimdJsonError.InvalidLiteral)]
    [InlineData("[01]", SimdJsonError.InvalidNumber)]
    [InlineData("[1.]", SimdJsonError.InvalidNumber)]
    [InlineData("[1e]", SimdJsonError.InvalidNumber)]
    [InlineData("[-]", SimdJsonError.InvalidNumber)]
    [InlineData("[1e400]", SimdJsonError.InvalidNumber)]
    [InlineData("[1x]", SimdJsonError.InvalidNumber)]
    [InlineData("[01,]", SimdJsonError.InvalidNumber)] // the invalid number comes before the misplaced comma
    [InlineData("[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 01, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32]", SimdJsonError.InvalidNumber)]
    [InlineData("[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 1x, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, {]", SimdJsonError.InvalidNumber)]
    [InlineData("[1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, {]", SimdJsonError.InvalidStructure)]
    [InlineData("tru", SimdJsonError.InvalidLiteral)]
    [InlineData("12a", SimdJsonError.InvalidNumber)]
    public void Reports_errors(string json, SimdJsonError expected)
    {
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            SimdJsonError error = parser.TryParse(Encoding.UTF8.GetBytes(json), out SimdJsonElement root);
            Assert.True(expected == error, $"{kernel}: expected {expected}, got {error}");
            Assert.Equal(SimdJsonValueKind.Undefined, root.ValueKind);
            Assert.Throws<InvalidOperationException>(() => root.GetInt64());
        }
    }

    /// <summary>
    /// Literals and near-literals, followed by 0 to 11 bytes before the end of the input (the 8 bytes read at once, or
    /// the end near): accepted exactly as System.Text.Json accepts them, alone and in a stream, with the same values.
    /// </summary>
    [Fact]
    public void Literals_are_validated_at_any_distance_from_the_end()
    {
        string[] tokens =
        [
            "true", "false", "null", "tru", "fals", "nul", "t", "f", "n", "truex", "falsex", "nullx", "true1", "false-",
            "null0", "trUe", "falsE", "nulL", "fale", "ttrue", "true\"", "false\"\"", "nulll",
        ];
        string[] shapes = ["[{0}]", "[{0},1]", "{{\"a\":{0}}}", "[ {0} ]", "[{0}\n]", "[{0},{0}]"];
        foreach (string token in tokens)
        {
            foreach (string shape in shapes)
            {
                for (int padding = 0; padding < 12; padding++)
                {
                    string json = string.Format(CultureInfo.InvariantCulture, shape, token) + new string(' ', padding);
                    string? expected;
                    try
                    {
                        using var document = JsonDocument.Parse(json);
                        expected = JsonSerializer.Serialize(document.RootElement);
                    }
                    catch (JsonException)
                    {
                        expected = null;
                    }

                    foreach (SimdJsonImplementation kernel in Kernels.Supported)
                    {
                        var parser = new SimdJsonParser(kernel);
                        SimdJsonError error = parser.TryParse(Encoding.UTF8.GetBytes(json), out SimdJsonElement root);
                        Assert.True((error == SimdJsonError.None) == (expected is not null), $"{kernel}: {error} for {json}");
                        if (expected is not null)
                        {
                            Assert.Equal(expected, root.ToJsonString());
                        }

                        SimdJsonDocumentStream stream = parser.ParseMany(Encoding.UTF8.GetBytes(json));
                        bool moved = stream.TryMoveNext(out error);
                        Assert.True(moved == (expected is not null), $"{kernel}, stream: {error} for {json}");
                        if (moved)
                        {
                            Assert.Equal(expected, stream.Current.ToJsonString());
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public void Rejects_invalid_utf8_with_every_kernel()
    {
        byte[][] inputs =
        [
            [(byte)'"', 0xC3, (byte)'"'],                 // truncated 2-byte sequence
            [(byte)'"', 0xED, 0xA0, 0x80, (byte)'"'],     // encoded surrogate
            [(byte)'"', 0xC0, 0x80, (byte)'"'],           // overlong
            [(byte)'"', 0xF4, 0x90, 0x80, 0x80, (byte)'"'], // > U+10FFFF
            [(byte)'"', 0x80, (byte)'"'],                 // lone continuation
            [(byte)'"', 0xFF, (byte)'"'],
        ];
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            foreach (byte[] input in inputs)
            {
                Assert.Equal(SimdJsonError.InvalidUtf8, parser.TryParse(input, out _));
            }
        }
    }

    [Fact]
    public void Skips_utf8_bom()
    {
        var parser = new SimdJsonParser();
        Assert.Equal(1, parser.Parse([0xEF, 0xBB, 0xBF, (byte)'[', (byte)'1', (byte)']'])[0].GetInt64());
    }

    [Fact]
    public void Enforces_max_depth()
    {
        var parser = new SimdJsonParser(maxDepth: 4);
        Assert.Equal(SimdJsonError.None, parser.TryParse("[[[[1]]]]"u8, out _));
        Assert.Equal(SimdJsonError.DepthExceeded, parser.TryParse("[[[[[1]]]]]"u8, out _));

        var deep = new SimdJsonParser();
        string nested = new string('[', 1024) + new string(']', 1024);
        Assert.Equal(SimdJsonError.None, deep.TryParse(Encoding.ASCII.GetBytes(nested), out _));
        nested = new string('[', 1025) + new string(']', 1025);
        Assert.Equal(SimdJsonError.DepthExceeded, deep.TryParse(Encoding.ASCII.GetBytes(nested), out _));
    }

    [Fact]
    public void Elements_from_a_previous_parse_throw()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement old = parser.Parse("{\"a\":1}"u8);
        SimdJsonArrayEnumerator oldArray = parser.Parse("[1,2]"u8).EnumerateArray();
        parser.Parse("[3]"u8);

        Assert.Throws<InvalidOperationException>(() => old.ValueKind);
        Assert.Throws<InvalidOperationException>(() => oldArray.MoveNext());
        Assert.Equal(SimdJsonValueKind.Undefined, default(SimdJsonElement).ValueKind);

        // A failed parse invalidates the previous values too.
        SimdJsonElement last = parser.Parse("[4]"u8);
        Assert.NotEqual(SimdJsonError.None, parser.TryParse("[5,"u8, out _));
        Assert.Throws<InvalidOperationException>(() => last.ValueKind);
    }

    [Fact]
    public void Elements_end_when_EnsureCapacity_replaces_the_buffers()
    {
        var parser = new SimdJsonParser();
        parser.EnsureCapacity(1000);
        SimdJsonElement root = parser.Parse("{\"a\":[1,\"b\"]}"u8);
        parser.EnsureCapacity(1000);   // large enough: nothing changes
        parser.EnsureCapacity(10);
        Assert.Equal("{\"a\":[1,\"b\"]}", root.ToJsonString());

        SimdJsonArrayEnumerator items = root["a"].EnumerateArray();
        parser.EnsureCapacity(1001);
        Assert.Throws<InvalidOperationException>(() => root.ValueKind);
        Assert.Throws<InvalidOperationException>(() => root["a"]);
        Assert.Throws<InvalidOperationException>(() => root.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => items.MoveNext());

        // The tape alone too small: a document of strings leaves one smaller than the worst case.
        parser = new SimdJsonParser();
        root = parser.Parse(Encoding.UTF8.GetBytes("[\"" + new string('a', 5000) + "\"]"));
        parser.EnsureCapacity(5000);
        Assert.Throws<InvalidOperationException>(() => root.ValueKind);
        Assert.Equal(1, parser.Parse("[1]"u8)[0].GetInt64());
    }

    [Fact]
    public void Enumerates_arrays_and_objects()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("""{"a":[1,2.5,"x",true,null,{"b":[]}],"c":{"d":-1,"e":"f"}}"""u8);

        var kinds = new List<SimdJsonValueKind>();
        foreach (SimdJsonElement item in root["a"].EnumerateArray())
        {
            kinds.Add(item.ValueKind);
        }
        Assert.Equal(
            [SimdJsonValueKind.Number, SimdJsonValueKind.Number, SimdJsonValueKind.String, SimdJsonValueKind.True, SimdJsonValueKind.Null, SimdJsonValueKind.Object],
            kinds);

        var names = new List<string>();
        foreach (SimdJsonProperty property in root.EnumerateObject())
        {
            names.Add(property.Name);
            Assert.True(property.NameEquals(property.Name));
            Assert.True(property.NameEquals(Encoding.UTF8.GetBytes(property.Name)));
        }
        Assert.Equal(["a", "c"], names);

        SimdJsonObjectEnumerator properties = root["c"u8].EnumerateObject();
        Assert.True(properties.MoveNext());
        (ReadOnlySpan<byte> name, SimdJsonElement value) = properties.Current;
        Assert.True(name.SequenceEqual("d"u8));
        Assert.Equal(-1, value.GetInt64());

        // LINQ works through the IEnumerable implementation.
        Assert.Equal(3.5, root["a"].EnumerateArray().Take(2).Sum(e => e.GetDouble()));
        Assert.Equal(["d", "e"], root["c"].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Foreach_starts_from_the_first_item_whatever_the_enumerator_went_through()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("""{"a":[1,2,3],"b":2,"c":3}"""u8);

        SimdJsonArrayEnumerator items = root["a"u8].EnumerateArray();
        Assert.True(items.MoveNext());
        long sum = 0;
        foreach (SimdJsonElement item in items)
        {
            sum += item.GetInt64();
        }
        Assert.Equal(6, sum);
        Assert.Equal(3, items.Count());

        SimdJsonObjectEnumerator properties = root.EnumerateObject();
        Assert.True(properties.MoveNext());
        Assert.True(properties.MoveNext());
        Assert.Equal(["a", "b", "c"], properties.Select(p => p.Name));
    }

    [Fact]
    public void Default_enumerators_and_readers_are_empty()
    {
        SimdJsonArrayEnumerator array = default;
        Assert.False(array.MoveNext());
        SimdJsonObjectEnumerator properties = default;
        Assert.False(properties.MoveNext());
        Assert.Empty(default(SimdJsonArrayEnumerator));
        Assert.Empty(default(SimdJsonObjectEnumerator));

        SimdJsonReader reader = default;
        Assert.False(reader.Read());
        Assert.Equal(SimdJsonTokenType.None, reader.TokenType);

        var e = Assert.Throws<InvalidOperationException>(() => default(SimdJsonProperty).Name);
        Assert.Contains("not initialized", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Number_types_and_conversions()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("[1, -2, 9223372036854775808, 1.5, 100000000000000000000, 2147483648]"u8);

        Assert.Equal(SimdJsonNumberType.Int64, root[0].NumberType);
        Assert.Equal(SimdJsonNumberType.Int64, root[1].NumberType);
        Assert.Equal(SimdJsonNumberType.UInt64, root[2].NumberType);
        Assert.Equal(SimdJsonNumberType.Double, root[3].NumberType);
        Assert.Equal(SimdJsonNumberType.Double, root[4].NumberType); // beyond 64 bits
        Assert.Equal(1e20, root[4].GetDouble());

        Assert.Equal(1, root[0].GetInt32());
        Assert.Equal(1UL, root[0].GetUInt64());
        Assert.False(root[1].TryGetUInt64(out _));
        Assert.Equal(9223372036854775808UL, root[2].GetUInt64());
        Assert.False(root[2].TryGetInt64(out _));
        Assert.Equal(9223372036854775808.0, root[2].GetDouble());
        Assert.False(root[3].TryGetInt64(out _));
        Assert.False(root[5].TryGetInt32(out _));
        Assert.Throws<InvalidOperationException>(() => root[3].GetInt64());
    }

    [Fact]
    public void Strings_compare_and_copy_without_allocating()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("""{"clé":"værdi 😀","ascii":"plain"}"""u8);

        Assert.True(root.TryGetProperty("clé", out SimdJsonElement value));
        Assert.True(value.ValueEquals("værdi 😀"));
        Assert.True(value.ValueEquals("værdi 😀"u8));
        Assert.False(value.ValueEquals("værdi"));
        Assert.True(root["ascii"].ValueEquals("plain"));
        Assert.False(root["ascii"].ValueEquals("plaiN"));

        Span<char> buffer = stackalloc char[16];
        Assert.True(value.TryCopyString(buffer, out int written));
        Assert.Equal("værdi 😀", buffer[..written].ToString());
        Assert.False(value.TryCopyString(buffer[..3], out _));
    }

    [Fact]
    public void Json_pointer()
    {
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse("""{"a":{"b":[10,20,{"c/d":1,"e~f":2}]},"":3}"""u8);

        Assert.Equal(20, root.AtPointer("/a/b/1"u8).GetInt64());
        Assert.Equal(1, root.AtPointer("/a/b/2/c~1d"u8).GetInt64());
        Assert.True(root.TryAtPointer("/a/b/2/e~0f", out SimdJsonElement e));
        Assert.Equal(2, e.GetInt64());
        Assert.Equal(3, root.AtPointer("/"u8).GetInt64());
        Assert.Equal(SimdJsonValueKind.Object, root.AtPointer(""u8).ValueKind);
        Assert.False(root.TryAtPointer("/a/b/3"u8, out _));
        Assert.False(root.TryAtPointer("/a/b/01"u8, out _));
        Assert.False(root.TryAtPointer("/a/b/-"u8, out _));
        Assert.False(root.TryAtPointer("a"u8, out _));
    }

    [Fact]
    public void Serializes_back_to_minified_json()
    {
        var parser = new SimdJsonParser();
        const string json = """ { "a" : [ 1 , -2.5 , 1e300, "x\"\\\n\u0001é" , true , false , null , { } , [ ] ] , "b" : { "c" : 18446744073709551615 } } """;
        SimdJsonElement root = ParseRoot(parser, json);
        string minified = root.ToJsonString();
        Assert.Equal("""{"a":[1,-2.5,1E+300,"x\"\\\n\u0001é",true,false,null,{},[]],"b":{"c":18446744073709551615}}""", minified);
        Assert.Equal("""[1,-2.5,1E+300,"x\"\\\n\u0001é",true,false,null,{},[]]""", root["a"].ToString());

        var writer = new ArrayBufferWriter<byte>();
        root["b"].WriteTo(writer);
        Assert.Equal("""{"c":18446744073709551615}""", Encoding.UTF8.GetString(writer.WrittenSpan));

        // Round trip.
        Assert.Equal(minified, ParseRoot(parser, minified).ToJsonString());
    }

    [Fact]
    public void Container_count_saturates_and_is_recomputed()
    {
        var parser = new SimdJsonParser();
        const int count = 0xFFFFFF + 3;
        var sb = new StringBuilder(count * 2 + 2).Append('[');
        for (int i = 0; i < count; i++)
        {
            sb.Append(i == 0 ? "0" : ",0");
        }
        sb.Append(']');
        Assert.Equal(count, parser.Parse(Encoding.ASCII.GetBytes(sb.ToString())).GetArrayLength());
    }

    [Fact]
    public void Parser_is_reusable_with_growing_and_shrinking_documents()
    {
        var parser = new SimdJsonParser();
        var random = new RandomJson(7);
        for (int i = 0; i < 200; i++)
        {
            byte[] doc = random.Document(maxDepth: i % 7, maxWidth: (i % 13) + 1);
            SimdJsonElement root = parser.Parse(doc);
            using var expected = JsonDocument.Parse(doc);
            DomComparer.AssertEqual(root, expected.RootElement);
        }
    }

    [Fact]
    public void Unsupported_kernel_throws()
    {
        foreach (SimdJsonImplementation kernel in Enum.GetValues<SimdJsonImplementation>())
        {
            if (!SimdJsonParser.IsSupported(kernel))
            {
                Assert.Throws<PlatformNotSupportedException>(() => new SimdJsonParser(kernel));
            }
        }
        Assert.NotEqual(SimdJsonImplementation.Auto, SimdJsonParser.BestImplementation);
        Assert.Equal(SimdJsonParser.BestImplementation, new SimdJsonParser().Implementation);
    }

    [Fact]
    public void Elements_write_doubles_that_parse_back_as_doubles()
    {
        var parser = new SimdJsonParser();
        string written = parser.Parse("[1.0,-0.0,1e2,0.5,1E16,1.5e300,12345678901234567890123,7]"u8).ToJsonString();
        Assert.Equal("[1.0,-0.0,100.0,0.5,10000000000000000.0,1.5E+300,1.2345678901234568E+22,7]", written);
        SimdJsonElement back = parser.Parse(Encoding.UTF8.GetBytes(written));
        for (int i = 0; i < 7; i++)
        {
            Assert.Equal(SimdJsonNumberType.Double, back[i].NumberType);
        }
        Assert.True(double.IsNegative(back[1].GetDouble()));
        Assert.Equal(SimdJsonNumberType.Int64, back[7].NumberType);
    }
}
