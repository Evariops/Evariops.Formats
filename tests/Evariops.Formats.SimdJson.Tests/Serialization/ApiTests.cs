using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>The entry points around the generated code: root arrays, streams, the static methods, errors, the writer.</summary>
public class ApiTests
{
    [Fact]
    public void Root_arrays_and_lists()
    {
        var parser = new SimdJsonParser();
        Point[]? points = null;
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            points = new SimdJsonParser(kernel).DeserializeArray<Point>("[{\"X\":1},{\"Y\":2},{}]"u8);
            Assert.Equal([1.0, 0, 0], points!.Select(p => p.X));
        }
        Assert.Null(parser.DeserializeArray<Point>("null"u8));
        Assert.Empty(parser.DeserializeArray<Point>("[]"u8)!);
        List<Person?> people = parser.DeserializeList<Person>("[{\"Name\":\"a\",\"Age\":1},null]"u8)!;
        Assert.Equal("a", people[0]!.Name);
        Assert.Null(people[1]);

        var e = Assert.Throws<SimdJsonException>(() => parser.DeserializeArray<Point>("[{\"X\":1},{\"X\":true}]"u8));
        Assert.Equal((SimdJsonError.UnexpectedType, "$[1].X"), (e.Error, e.Path));
        Assert.Equal(SimdJsonError.UnexpectedType, Assert.Throws<SimdJsonException>(() => parser.DeserializeArray<Point>("{}"u8)).Error);

        var serializer = new SimdJsonSerializer();
        Point[] values = [new() { X = 1 }, new() { Y = 2 }];
        Assert.Equal("[{\"X\":1,\"Y\":0,\"Z\":0},{\"X\":0,\"Y\":2,\"Z\":0}]", Encoding.UTF8.GetString(serializer.Serialize<Point>(values)));
        Assert.Equal("[]", Encoding.UTF8.GetString(serializer.Serialize<Point>(ReadOnlySpan<Point>.Empty)));
        Assert.Equal("[{\"Value\":1},{\"Value\":2}]", Encoding.UTF8.GetString(serializer.Serialize(new List<InternalType> { new() { Value = 1 }, new() { Value = 2 } }.AsEnumerable())));
        Assert.Equal("null", Encoding.UTF8.GetString(serializer.Serialize((IEnumerable<InternalType>?)null)));
    }

    [Fact]
    public void Streams_of_documents()
    {
        var parser = new SimdJsonParser();
        byte[] input = "{\"Value\":1}\n{\"Value\":2}\n\n{\"Value\":3}"u8.ToArray();
        var values = new List<int>();
        foreach (InternalType? item in parser.DeserializeMany<InternalType>(input))
        {
            values.Add(item!.Value);
        }
        Assert.Equal([1, 2, 3], values);

        // A document that does not fit is reported and skipped; invalid JSON ends the stream.
        byte[] mixed = "{\"Value\":1}\n{\"Value\":\"x\"}\n{\"Value\":3}\n{\"Value\":\n{\"Value\":5}"u8.ToArray();
        SimdJsonDocumentStream<InternalType> stream = parser.DeserializeMany<InternalType>(mixed);
        var seen = new List<string>();
        for (int i = 0; i < 6; i++)
        {
            seen.Add(stream.TryMoveNext(out SimdJsonError error) ? $"{stream.Current!.Value}@{stream.CurrentOffset}" : $"{error}@{stream.CurrentOffset}");
        }
        Assert.Equal(["1@0", "UnexpectedType@12", "3@26", "IncompleteArrayOrObject@38", "IncompleteArrayOrObject@38", "IncompleteArrayOrObject@38"], seen);

        SimdJsonDocumentStream<InternalType> throwing = parser.DeserializeMany<InternalType>("{\"Value\":1}{\"Value\":[]}"u8);
        Assert.True(throwing.MoveNext());
        try
        {
            throwing.MoveNext();
            Assert.Fail("expected an exception");
        }
        catch (SimdJsonException e)
        {
            Assert.Equal((SimdJsonError.UnexpectedType, "$.Value"), (e.Error, e.Path));
        }

        // Numbers of the stream's documents are exact (the input offsets point into the whole input).
        byte[] decimals = "{\"Decimal\":1.10}\n{\"Decimal\":2.200}\n{\"Decimal\":79228162514264337593543950335}"u8.ToArray();
        var read = new List<string>();
        foreach (Primitives? p in parser.DeserializeMany<Primitives>(decimals))
        {
            read.Add(p!.Decimal.ToString(CultureInfo.InvariantCulture));
        }
        Assert.Equal(["1.10", "2.200", "79228162514264337593543950335"], read);
    }

    [Fact]
    public void Static_methods_keep_one_instance_per_thread()
    {
        var value = new Person("Grace", 85) { Tags = ["navy"] };
        byte[] utf8 = SimdJsonSerializer.SerializeToUtf8Bytes(value);
        string text = SimdJsonSerializer.SerializeToString(value);
        Assert.Equal(text, Encoding.UTF8.GetString(utf8));
        Assert.Equal(value with { Tags = null }, SimdJsonSerializer.Deserialize<Person>(utf8)! with { Tags = null });

        Parallel.For(0, 64, i =>
        {
            var p = new Person("p" + i, i);
            Assert.Equal(p, SimdJsonSerializer.Deserialize<Person>(SimdJsonSerializer.SerializeToUtf8Bytes(p)));
        });

        // Large outputs work (and their buffer is not kept).
        string big = new('x', 3 << 20);
        Assert.Equal(big.Length + 12, SimdJsonSerializer.SerializeToUtf8Bytes(new StringHolder { Value = big }).Length);
        Assert.Equal("{\"Value\":\"s\"}", SimdJsonSerializer.SerializeToString(new StringHolder { Value = "s" }));
    }

    [Fact]
    public void Errors_carry_a_code_and_the_path_of_the_value()
    {
        var parser = new SimdJsonParser();
        (SimdJsonError, string?) Read<T>(string json)
            where T : ISimdJsonSerializable<T>
        {
            var e = Assert.Throws<SimdJsonException>(() => parser.Deserialize<T>(Encoding.UTF8.GetBytes(json)));
            Assert.Equal(e.Error, parser.TryDeserialize(Encoding.UTF8.GetBytes(json), out T? _));
            return (e.Error, e.Path);
        }

        Assert.Equal((SimdJsonError.UnexpectedType, "$.Points[1].X"), Read<Collections>("{\"Points\":[{\"X\":1},{\"X\":\"a\"}]}"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Mixed.a[0].Y"), Read<Collections>("{\"Mixed\":{\"a\":[{\"Y\":null}]}}"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Strings['a.b']"), Read<Collections>("{\"Strings\":{\"a.b\":1}}"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Jagged[0][2]"), Read<Collections>("{\"Jagged\":[[1,2,\"3\"]]}"));
        Assert.Equal((SimdJsonError.NumberOutOfRange, "$.Byte"), Read<Primitives>("{\"Byte\":256}"));
        Assert.Equal((SimdJsonError.NumberOutOfRange, "$.Int32"), Read<Primitives>("{\"Int32\":1.5}"));
        Assert.Equal((SimdJsonError.InvalidValue, "$.DateTime"), Read<Primitives>("{\"DateTime\":\"yesterday\"}"));
        Assert.Equal((SimdJsonError.InvalidValue, "$.Shade"), Read<Primitives>("{\"Shade\":\"Pink\"}"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Boolean"), Read<Primitives>("{\"Boolean\":1}"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$"), Read<Primitives>("[]"));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Next.Next.Id"), Read<Node>("{\"Next\":{\"Next\":{\"Id\":{}}}}"));
        Assert.Equal((SimdJsonError.MissingRequiredProperty, "$.X"), Read<RequiredHolder>("{\"X\":{\"Id\":\"a\"}}"));

        var number = Assert.Throws<SimdJsonException>(() => parser.Deserialize<Primitives>("{\"Int16\":40000}"u8));
        Assert.Equal("The JSON number 40000 does not fit in short. Path: $.Int16.", number.Message);

        // Invalid JSON: the parser's error, no path.
        var invalid = Assert.Throws<SimdJsonException>(() => parser.Deserialize<Primitives>("{\"Int32\":}"u8));
        Assert.Equal((SimdJsonError.InvalidStructure, null), (invalid.Error, invalid.Path));
        Assert.Equal(SimdJsonError.InvalidUtf8, parser.TryDeserialize([0x22, 0xFF, 0x22], out Primitives? _));
    }

    [Fact]
    public void A_byte_order_mark_is_skipped_and_numbers_stay_exact()
    {
        var parser = new SimdJsonParser();
        byte[] json = [0xEF, 0xBB, 0xBF, .. "{\"Decimal\":12.50,\"Single\":1.00000005960464477539062501}"u8];
        Primitives value = parser.Deserialize<Primitives>(json)!;
        Assert.Equal("12.50", value.Decimal.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(JsonSerializer.Deserialize<float>("1.00000005960464477539062501"), value.Single);
        Assert.Equal(12.50m, parser.DeserializeArray<Primitives>([0xEF, 0xBB, 0xBF, .. "[{\"Decimal\":12.50}]"u8])![0]!.Decimal);
    }

    [Fact]
    public void Reading_structs_allocates_nothing_and_writing_reuses_the_buffer()
    {
        var parser = new SimdJsonParser();
        byte[] json = "{\"X\":1.5,\"Y\":-2,\"Z\":3e10,\"Extra\":[1,2,{\"a\":\"b\"}]}"u8.ToArray();
        _ = parser.Deserialize<Point>(json);
        long before = GC.GetAllocatedBytesForCurrentThread();
        double sum = 0;
        for (int i = 0; i < 100; i++)
        {
            sum += parser.Deserialize<Point>(json).X;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(150, sum);

        var serializer = new SimdJsonSerializer();
        var point = new Point { X = 1.25, Y = 2, Z = 3 };
        _ = serializer.Serialize(point);
        before = GC.GetAllocatedBytesForCurrentThread();
        int length = 0;
        for (int i = 0; i < 100; i++)
        {
            length += serializer.Serialize(point).Length;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(length > 0);
    }

    [Fact]
    public void Cycles_and_depth()
    {
        var a = new Node { Id = 1 };
        a.Next = a;
        var e = Assert.Throws<SimdJsonException>(() => SimdJsonSerializer.SerializeToString(a));
        Assert.Equal(SimdJsonError.DepthExceeded, e.Error);

        var shallow = new SimdJsonSerializer(maxDepth: 2);
        Assert.Equal("{\"Id\":1,\"Next\":{\"Id\":2,\"Next\":null,\"Children\":null},\"Children\":null}", Encoding.UTF8.GetString(shallow.Serialize(new Node { Id = 1, Next = new Node { Id = 2 } })));
        Assert.Throws<SimdJsonException>(() => shallow.Serialize(new Node { Next = new Node { Next = new Node() } }));

        // Deep documents read within the maximum depth of typed reads, when it is raised.
        var deep = new StringBuilder();
        for (int i = 0; i < 500; i++)
        {
            deep.Append("{\"Next\":");
        }
        deep.Append("null").Append('}', 500);
        Node? node = new SimdJsonParser(deserializeMaxDepth: 500).Deserialize<Node>(Encoding.UTF8.GetBytes(deep.ToString()));
        int depth = 0;
        for (; node is not null; node = node.Next)
        {
            depth++;
        }
        Assert.Equal(500, depth);
    }

    [Fact]
    public void Writer_edge_cases()
    {
        Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToString(new Primitives { Double = double.NaN }));
        Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToString(new Primitives { Single = float.PositiveInfinity }));

        // Lone surrogates become U+FFFD, as System.Text.Json writes them.
        Assert.Equal("{\"Value\":\"a�b\"}", SimdJsonSerializer.SerializeToString(new StringHolder { Value = "a\uD800b" }));
        Assert.Equal("{\"Value\":\"😀\"}", SimdJsonSerializer.SerializeToString(new StringHolder { Value = "😀" }));

        // Strings larger than the first reservation, with escapes and multibyte characters across the chunks.
        string large = string.Concat(Enumerable.Repeat("é\"日\n😀ab", 600_000));
        string json = SimdJsonSerializer.SerializeToString(new StringHolder { Value = large });
        Assert.Equal(large, JsonSerializer.Deserialize<StringHolder>(json)!.Value);
        Assert.Equal(large, new SimdJsonParser().Deserialize<StringHolder>(Encoding.UTF8.GetBytes(json))!.Value);

        // An IBufferWriter receives the output in pieces.
        var output = new ArrayBufferWriter<byte>(1);
        new SimdJsonSerializer().Serialize(new StringHolder { Value = large }, output);
        Assert.Equal(json, Encoding.UTF8.GetString(output.WrittenSpan));

        // A writer used directly.
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new SimdJsonWriter(buffer);
        writer.WriteStartObject();
        writer.WritePropertyName("a\"b");
        writer.WriteString("x"u8);
        writer.WriteRaw(","u8);
        writer.WritePropertyName("n"u8);
        writer.WriteNumber(12.5m);
        writer.WriteEndObject();
        Assert.Equal(0, writer.CurrentDepth);
        writer.Flush();
        Assert.Equal("{\"a\\\"b\":\"x\",\"n\":12.5}", Encoding.UTF8.GetString(buffer.WrittenSpan));
        Assert.Equal("utf8Value", Assert.Throws<ArgumentException>(() =>
        {
            var w = new SimdJsonWriter(new ArrayBufferWriter<byte>());
            w.WriteString([0xFF]);
        }).ParamName);
        Assert.Equal("value", Assert.Throws<ArgumentException>(() =>
        {
            var w = new SimdJsonWriter(new ArrayBufferWriter<byte>());
            w.WriteNumber(float.NaN);
        }).ParamName);
    }

    [Fact]
    public void A_writer_counts_the_bytes_it_has_not_flushed()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new SimdJsonWriter(buffer);
        Assert.Equal(0, writer.BytesPending);
        writer.WriteStartArray();
        writer.WriteNumber(12);
        Assert.Equal(3, writer.BytesPending);
        Assert.Equal(0, buffer.WrittenCount);
        writer.Flush();
        Assert.Equal(0, writer.BytesPending);
        Assert.Equal("[12", Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    [Fact]
    public void A_default_writer_says_it_is_not_initialized()
    {
        AssertNotInitialized((ref SimdJsonWriter w) => w.WriteStartObject());
        AssertNotInitialized((ref SimdJsonWriter w) => w.WriteStartArray());
        AssertNotInitialized((ref SimdJsonWriter w) => w.WriteNull());
        AssertNotInitialized((ref SimdJsonWriter w) => w.WriteString("x"));

        static void AssertNotInitialized(WriterCall call)
        {
            var e = Assert.Throws<InvalidOperationException>(() =>
            {
                SimdJsonWriter writer = default;
                call(ref writer);
            });
            Assert.Contains("not initialized", e.Message, StringComparison.Ordinal);
        }
    }

    private delegate void WriterCall(ref SimdJsonWriter writer);

    [Fact]
    public void Elements_still_write_the_same_json()
    {
        TestData.Require();
        byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, "twitter.json"));
        var parser = new SimdJsonParser();
        string written = parser.Parse(json).ToJsonString();
        using var expected = JsonDocument.Parse(json);
        using var actual = JsonDocument.Parse(written);
        Assert.Equal(JsonSerializer.Serialize(expected.RootElement), JsonSerializer.Serialize(actual.RootElement));

        // Documents deeper than the writer's default depth are written: elements count no depth.
        var deepParser = new SimdJsonParser(maxDepth: 4000);
        string deep = new string('[', 3000) + new string(']', 3000);
        Assert.Equal(deep, deepParser.Parse(Encoding.UTF8.GetBytes(deep)).ToJsonString());
    }

    [Fact]
    public void Typed_reads_skip_one_byte_order_mark_as_Parse_does()
    {
        byte[] one = [0xEF, 0xBB, 0xBF, .. "{\"Value\":\"a\"}"u8];
        byte[] two = [0xEF, 0xBB, 0xBF, .. one];
        var parser = new SimdJsonParser();
        Assert.Equal("a", parser.Deserialize<StringHolder>(one)!.Value);
        Assert.Equal(SimdJsonError.None, parser.TryParse(one, out _));

        SimdJsonError expected = parser.TryParse(two, out _);
        Assert.NotEqual(SimdJsonError.None, expected);
        Assert.Equal(expected, parser.TryDeserialize<StringHolder>(two, out _));
        Assert.Equal(expected, Assert.Throws<SimdJsonException>(() => parser.Deserialize<StringHolder>(two)).Error);
        Assert.Throws<SimdJsonException>(() => parser.DeserializeArray<StringHolder>([0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. "[]"u8]));
    }

    [Fact]
    public void Names_from_the_input_are_escaped_and_cut_in_error_paths()
    {
        string name = "line\nbreak\t'quote' \\ " + new string('x', 80);
        string json = "{\"Dictionary\":{" + JsonSerializer.Serialize(name) + ":\"not a number\"}}";
        SimdJsonException e = Assert.Throws<SimdJsonException>(() => new SimdJsonParser().Deserialize<Collections>(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(SimdJsonError.UnexpectedType, e.Error);
        Assert.StartsWith("$.Dictionary['line\\nbreak\\t\\'quote\\' \\\\ xxx", e.Path, StringComparison.Ordinal);
        Assert.EndsWith("...']", e.Path, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', e.Message);
        Assert.True(e.Path!.Length < 100, e.Path);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("é")]
    [InlineData("語")]
    [InlineData("\U0001F600")]
    [InlineData("a\U0001F600")]
    [InlineData("x語")]
    public void A_name_is_cut_at_the_same_place_whatever_its_length(string unit)
    {
        // Decoded in part when it is long: the path is the one of the whole name, cut after 64 characters, never inside one.
        string cut = string.Concat(Enumerable.Repeat(unit, 64))[..64];
        cut = char.IsHighSurrogate(cut[^1]) ? cut[..^1] : cut;
        foreach (int length in new[] { 65, 66, 67, 68, 69, 70, 97, 130, 196, 197, 198, 199, 200, 5000 })
        {
            string name = string.Concat(Enumerable.Repeat(unit, length));
            byte[] json = Encoding.UTF8.GetBytes("{\"Dictionary\":{\"" + name + "\":\"not a number\"}}");
            new SimdJsonParser().TryDeserialize(json, out Collections? _, out SimdJsonException? e);
            Assert.Equal("$.Dictionary['" + cut + "...']", e!.Path);
        }
    }

    [Fact]
    public void Arrays_and_lists_read_without_throwing()
    {
        var parser = new SimdJsonParser();
        foreach (string input in new[] { "[{\"X\":1},{\"X\":true}]", "[{\"X\":1}", "{}", "3", "[{\"X\":1}] x", "" })
        {
            byte[] json = Encoding.UTF8.GetBytes(input);
            SimdJsonException thrown = Assert.Throws<SimdJsonException>(() => parser.DeserializeArray<Point>(json));
            Assert.Equal(thrown.Error, parser.TryDeserializeArray(json, out Point[]? array));
            Assert.Null(array);
            Assert.Equal(thrown.Error, parser.TryDeserializeArray(json, out array, out SimdJsonException? given));
            Assert.Null(array);
            Assert.Equal((thrown.Error, thrown.Path, thrown.Message), (given!.Error, given.Path, given.Message));

            thrown = Assert.Throws<SimdJsonException>(() => parser.DeserializeList<Point>(json));
            Assert.Equal(thrown.Error, parser.TryDeserializeList(json, out List<Point>? list));
            Assert.Null(list);
            Assert.Equal(thrown.Error, parser.TryDeserializeList(json, out list, out given));
            Assert.Null(list);
            Assert.Equal((thrown.Error, thrown.Path, thrown.Message), (given!.Error, given.Path, given.Message));
        }

        Assert.Equal(SimdJsonError.None, parser.TryDeserializeArray("[{\"X\":1},{}]"u8, out Point[]? points, out SimdJsonException? none));
        Assert.Null(none);
        Assert.Equal([1.0, 0], points!.Select(p => p.X));
        Assert.Equal(SimdJsonError.None, parser.TryDeserializeList("[{\"X\":1},{}]"u8, out List<Point>? values, out none));
        Assert.Null(none);
        Assert.Equal([1.0, 0], values!.Select(p => p.X));
        Assert.Equal(SimdJsonError.None, parser.TryDeserializeArray("null"u8, out points));
        Assert.Null(points);
        Assert.Equal(SimdJsonError.None, parser.TryDeserializeList("null"u8, out values));
        Assert.Null(values);
    }

    [Fact]
    public void The_static_TryDeserialize_gives_the_exception_too()
    {
        Assert.Equal(SimdJsonError.UnexpectedType, SimdJsonSerializer.TryDeserialize("{\"X\":\"one\"}"u8, out Point _, out SimdJsonException? e));
        Assert.Equal("$.X", e!.Path);
        Assert.Equal(SimdJsonError.None, SimdJsonSerializer.TryDeserialize("{\"X\":2}"u8, out Point point, out e));
        Assert.Null(e);
        Assert.Equal(2, point.X);
    }

    [Fact]
    public void TryDeserialize_gives_the_exception_Deserialize_would_throw_without_throwing_it()
    {
        var parser = new SimdJsonParser();
        string[] inputs = ["{\"X\":\"one\"}", "{\"X\":1,", "[1]", "{\"X\":1e999}"];
        foreach (string input in inputs)
        {
            byte[] json = Encoding.UTF8.GetBytes(input);
            SimdJsonException thrown = Assert.Throws<SimdJsonException>(() => parser.Deserialize<Point>(json));
            SimdJsonError error = parser.TryDeserialize(json, out Point _, out SimdJsonException? given);
            Assert.NotNull(given);
            Assert.Equal(thrown.Error, error);
            Assert.Equal(thrown.Error, given.Error);
            Assert.Equal(thrown.Path, given.Path);
            Assert.Equal(thrown.Message, given.Message);
            Assert.Equal(error, parser.TryDeserialize(json, out Point _));
        }

        // Success: no exception, and nothing allocated for a struct.
        byte[] valid = "{\"X\":2}"u8.ToArray();
        for (int i = 0; i < 3; i++)
        {
            _ = parser.TryDeserialize(valid, out Point _, out _);
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        double sum = 0;
        int failures = 0;
        for (int i = 0; i < 100; i++)
        {
            if (parser.TryDeserialize(valid, out Point point, out SimdJsonException? none) != SimdJsonError.None || none is not null)
            {
                failures++;
            }
            sum += point.X;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, failures);
        Assert.Equal(200, sum);
    }

    [Fact]
    public void The_first_bytes_of_a_raw_text_are_written()
    {
        // On an output with room to spare, and on one that gives no more than what is asked: the ends of its buffers come at
        // every place of the text.
        foreach (IBufferWriter<byte> output in (IBufferWriter<byte>[])[new ArrayBufferWriter<byte>(), new ExactBufferWriter()])
        {
            var expected = new StringBuilder("[1");
            var writer = new SimdJsonWriter(output);
            writer.WriteRaw("[1, 2, 3]       "u8, 2);
            for (int i = 0; i < 20_000; i++)
            {
                writer.WriteRaw(",23456789"u8, i % 10);
                expected.Append(",23456789", 0, i % 10);
            }
            writer.Flush();
            ReadOnlySpan<byte> written = output is ArrayBufferWriter<byte> array ? array.WrittenSpan : ((ExactBufferWriter)output).Written;
            Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(written));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteRaw("[]"u8, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SimdJsonWriter(new ArrayBufferWriter<byte>()).WriteRaw("[]"u8, -1));
    }
}
