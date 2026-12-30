using System.Globalization;
using System.Text;
using System.Text.Json;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

public class ParseManyTests
{
    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    /// <summary>The documents of a stream as minified JSON, and the offset of each.</summary>
    private static List<(string Json, int Offset)> ReadAll(SimdJsonParser parser, byte[] input, out SimdJsonError error)
    {
        var documents = new List<(string, int)>();
        SimdJsonDocumentStream stream = parser.ParseMany(input);
        while (stream.TryMoveNext(out error))
        {
            documents.Add((stream.Current.ToJsonString(), stream.CurrentOffset));
        }
        return documents;
    }

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Reads_newline_delimited_documents(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        string[] lines = ["{\"id\":1,\"tags\":[\"a\",\"b\"]}", "[1,2.5,{\"x\":null}]", "  {\"s\":\"\\u00e9\\n\"}"];
        string text = lines[0] + "\n" + lines[1] + "\r\n\n" + lines[2] + "\n";

        List<(string Json, int Offset)> documents = ReadAll(parser, Utf8(text), out SimdJsonError error);

        Assert.Equal(SimdJsonError.None, error);
        var single = new SimdJsonParser();
        Assert.Equal(lines.Select(line => single.Parse(Utf8(line)).ToJsonString()), documents.Select(d => d.Json));
        Assert.Equal(lines.Select(line => text.IndexOf(line.TrimStart(), StringComparison.Ordinal)), documents.Select(d => d.Offset));
    }

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Reads_concatenated_documents_and_root_scalars(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        byte[] input = Utf8("{\"a\":1}{\"b\":[]}[3] 42 -1.5e3 \"str\" true false null [] {} 7");

        List<(string Json, int Offset)> documents = ReadAll(parser, input, out SimdJsonError error);

        Assert.Equal(SimdJsonError.None, error);
        var single = new SimdJsonParser();
        string[] expected = ["{\"a\":1}", "{\"b\":[]}", "[3]", "42", "-1.5e3", "\"str\"", "true", "false", "null", "[]", "{}", "7"];
        Assert.Equal(expected.Select(e => single.Parse(Utf8(e)).ToJsonString()), documents.Select(d => d.Json));
        Assert.Equal([0, 7, 15, 19, 22, 29, 35, 40, 46, 51, 54, 57], documents.Select(d => d.Offset));
    }

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Gives_the_values_of_each_document(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        byte[] input = Utf8("{\"id\":1,\"active\":true,\"score\":-7}\n{\"id\":2,\"active\":false,\"score\":12}\n");
        long sum = 0;
        int count = 0;
        foreach (SimdJsonElement document in parser.ParseMany(input))
        {
            count++;
            Assert.Equal(count, document["id"u8].GetInt64());
            if (document["active"u8].GetBoolean())
            {
                sum += document["score"u8].GetInt64();
            }
        }
        Assert.Equal(2, count);
        Assert.Equal(-7, sum);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n\t\r\n ")]
    [InlineData("\uFEFF")]
    [InlineData("\uFEFF\n")]
    public void Empty_input_has_no_documents(string input)
    {
        var parser = new SimdJsonParser();
        SimdJsonDocumentStream stream = parser.ParseMany(Utf8(input));
        Assert.False(stream.TryMoveNext(out SimdJsonError error));
        Assert.Equal(SimdJsonError.None, error);
        Assert.False(stream.MoveNext());
        Assert.Equal(default, stream.Current);
    }

    [Fact]
    public void Skips_a_leading_byte_order_mark()
    {
        var parser = new SimdJsonParser();
        List<(string Json, int Offset)> documents = ReadAll(parser, Utf8("\uFEFF[1]\n[2]"), out SimdJsonError error);
        Assert.Equal(SimdJsonError.None, error);
        Assert.Equal([("[1]", 0), ("[2]", 4)], documents);
    }

    [Fact]
    public void A_default_stream_is_empty()
    {
        SimdJsonDocumentStream stream = default;
        Assert.False(stream.MoveNext());
        Assert.False(stream.TryMoveNext(out SimdJsonError error));
        Assert.Equal(SimdJsonError.None, error);
    }

    [Theory]
    [InlineData("{\"a\":1}\n{\"b\":}\n{\"c\":3}", 1, 8, SimdJsonError.InvalidStructure)]
    [InlineData("{\"a\":1}\n{\"b\":2", 1, 8, SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("[1,2]\n[3,", 1, 6, SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("[1,2]\n[3,[4]", 1, 6, SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("[1]\n{\"a\":[}\n[2]", 1, 4, SimdJsonError.InvalidStructure)]
    [InlineData("[1]\n}", 1, 4, SimdJsonError.InvalidStructure)]
    [InlineData("[1] , [2]", 1, 4, SimdJsonError.InvalidStructure)]
    [InlineData("[1]\n\"a\":1", 2, 7, SimdJsonError.InvalidStructure)]
    [InlineData("1 tru", 1, 2, SimdJsonError.InvalidLiteral)]
    [InlineData("[1] 01", 1, 4, SimdJsonError.InvalidNumber)]
    [InlineData("1\"a\"", 0, 0, SimdJsonError.InvalidNumber)]
    [InlineData("{\"a\":\"\\x\"}", 0, 0, SimdJsonError.InvalidEscape)]
    [InlineData("[1]\n[[[2]]]\n[3]", 1, 4, SimdJsonError.DepthExceeded)]
    // After documents that the tape builder of streams builds in the same call as the invalid one.
    [InlineData("[1]\n[2]\n[3]\n[4]\n{\"b\":}\n[5]", 4, 16, SimdJsonError.InvalidStructure)]
    [InlineData("[1]\n[2]\n[[[3]]]", 2, 8, SimdJsonError.DepthExceeded)]
    [InlineData("{\"a\":1}\n{\"a\":{\"b\":{}}}", 1, 8, SimdJsonError.DepthExceeded)]
    [InlineData("[1]\n[2]\n[3", 2, 8, SimdJsonError.IncompleteArrayOrObject)]
    public void Ends_at_the_first_invalid_document(string input, int valid, int offset, SimdJsonError expected)
    {
        var parser = new SimdJsonParser(maxDepth: 2);
        SimdJsonDocumentStream stream = parser.ParseMany(Utf8(input));
        SimdJsonError error;
        int documents = 0;
        while (stream.TryMoveNext(out error))
        {
            documents++;
        }
        Assert.Equal(expected, error);
        Assert.Equal(valid, documents);
        Assert.Equal(offset, stream.CurrentOffset);

        // The error stays.
        Assert.False(stream.TryMoveNext(out SimdJsonError again));
        Assert.Equal(expected, again);
        SimdJsonException exception = Assert.Throws<SimdJsonException>(() =>
        {
            SimdJsonDocumentStream s = parser.ParseMany(Utf8(input));
            while (s.MoveNext())
            {
            }
        });
        Assert.Equal(expected, exception.Error);
    }

    public static TheoryData<byte[], SimdJsonError> Stage1Errors => new()
    {
        { [.. Utf8("[1]\n[\""), 0xFF, .. Utf8("\"]\n[2]")], SimdJsonError.InvalidUtf8 },
        { Utf8("[1]\n[\"a\n\"]\n[2]"), SimdJsonError.UnescapedControlCharacter },
        { Utf8("[1]\n[2]\n[\"a]"), SimdJsonError.UnclosedString },
    };

    [Theory]
    [MemberData(nameof(Stage1Errors))]
    public void Rejects_the_whole_input_for_a_stage_1_error(byte[] input, SimdJsonError expected)
    {
        var parser = new SimdJsonParser();
        SimdJsonDocumentStream stream = parser.ParseMany(input);
        Assert.False(stream.TryMoveNext(out SimdJsonError error));
        Assert.Equal(expected, error);
        Assert.Equal(0, stream.CurrentOffset);
    }

    [Fact]
    public void Documents_built_in_one_call_have_their_own_root()
    {
        // Small documents: the tape builder of streams builds a few of them in one call, one after the other on the tape.
        var parser = new SimdJsonParser(maxDepth: 3);
        var text = new StringBuilder();
        for (int i = 0; i < 40; i++)
        {
            text.Append(i % 3 == 0 ? "[[[1]],[2]]\n" : "").Append("{\"a\":[").Append(i).Append(",{\"b\":\"").Append(i).Append("\"}]}\n");
        }
        int k = 0;
        foreach (SimdJsonElement document in parser.ParseMany(Utf8(text.ToString())))
        {
            if (document.ValueKind == SimdJsonValueKind.Array)
            {
                Assert.Equal("[[[1]],[2]]", document.ToJsonString()); // at the maximum depth
                continue;
            }
            Assert.Equal(k, document["a"u8][0].GetInt64());
            Assert.Equal(k.ToString(CultureInfo.InvariantCulture), document["a"u8][1]["b"u8].GetString());

            // The path of a typed read's error starts at the root of the document, not at the first one of the call.
            SimdJsonReader reader = document["a"u8][1].CreateReader();
            Assert.True(reader.Read()); // {
            Assert.True(reader.Read()); // "b"
            Assert.True(reader.Read()); // its value
            reader.Fail(SimdJsonError.UnexpectedType, "int");
            Assert.Equal("$.a[1].b", reader.CreateException().Path);
            k++;
        }
        Assert.Equal(40, k);
    }

    [Fact]
    public void Elements_of_a_previous_document_are_stale()
    {
        var parser = new SimdJsonParser();
        SimdJsonDocumentStream stream = parser.ParseMany(Utf8("[1] [2]"));
        Assert.True(stream.MoveNext());
        SimdJsonElement first = stream.Current;
        Assert.Equal(1, first[0].GetInt64());
        Assert.True(stream.MoveNext());
        Assert.Throws<InvalidOperationException>(() => first.ValueKind);
        Assert.Equal(2, stream.Current[0].GetInt64());
    }

    /// <summary>What may follow a document: another one, on the tape already or not, a scalar, an error, nothing.</summary>
    public static TheoryData<string> Followers =>
        ["{\"b\":[1,2,3]}", "5", "\"text\"", "-1.5", "null", "[1,[2,", "[1,x]", "{\"b\":7", "nul", "]", "{\"b\":\"\\q\"}", new string('[', 2000) + new string(']', 2000)];

    [Theory]
    [MemberData(nameof(Followers))]
    public void Elements_end_when_the_stream_moves_on_whatever_comes_next(string follower)
    {
        // Enough documents before the last one for it to be in the same call of the tape builder, or not.
        foreach (int before in new[] { 1, 2, 3, 40 })
        {
            var parser = new SimdJsonParser();
            byte[] input = Utf8(string.Concat(Enumerable.Repeat("{\"a\":1,\"c\":[7,8]} ", before)) + follower);
            SimdJsonDocumentStream stream = parser.ParseMany(input);
            for (int i = 0; i < before; i++)
            {
                Assert.True(stream.MoveNext());
            }
            SimdJsonElement last = stream.Current;
            Assert.Equal("{\"a\":1,\"c\":[7,8]}", last.ToJsonString());
            stream.TryMoveNext(out _);
            Assert.Throws<InvalidOperationException>(() => last.ToJsonString());
            Assert.Throws<InvalidOperationException>(() => last["a"]);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(200)]
    public void A_copy_of_a_stream_moves_on_its_own(int length)
    {
        // Documents of several sizes, so that the tape builder makes one or many of them at a time, and scalars.
        string[] documents = [.. Enumerable.Range(0, 60).Select(i => i % 7 == 3 ? i.ToString(CultureInfo.InvariantCulture)
            : "{\"id\":" + i.ToString(CultureInfo.InvariantCulture) + ",\"v\":[" + string.Join(',', Enumerable.Repeat("0", length)) + "]}")];
        byte[] input = Utf8(string.Join('\n', documents));
        for (int first = 0; first < 12; first++)
        {
            for (int stop = first; stop < 60; stop += 5)
            {
                var parser = new SimdJsonParser();
                SimdJsonDocumentStream stream = parser.ParseMany(input);
                for (int i = 0; i < first; i++)
                {
                    Assert.True(stream.MoveNext());
                    Assert.Equal(documents[i], stream.Current.ToJsonString());
                }
                int offset = stream.CurrentOffset;
                int k = first;
                foreach (SimdJsonElement document in stream)
                {
                    Assert.Equal(documents[k], document.ToJsonString());
                    if (k++ == stop)
                    {
                        break;
                    }
                }
                Assert.Equal(offset, stream.CurrentOffset);
                for (int i = first; i < documents.Length; i++)
                {
                    Assert.True(stream.MoveNext());
                    Assert.Equal(documents[i], stream.Current.ToJsonString());
                }
                Assert.False(stream.MoveNext());
            }
        }
    }

    [Fact]
    public void Two_copies_of_a_stream_read_in_turn()
    {
        var parser = new SimdJsonParser();
        string[] documents = [.. Enumerable.Range(0, 100).Select(i => $"{{\"id\":{i}}}")];
        SimdJsonDocumentStream one = parser.ParseMany(Utf8(string.Join('\n', documents) + "\n[1,x]"));
        Assert.True(one.MoveNext());
        SimdJsonDocumentStream two = one;
        for (int i = 1; i < documents.Length; i++)
        {
            Assert.True(one.MoveNext());
            SimdJsonElement mine = one.Current;
            Assert.Equal(documents[i], mine.ToJsonString());
            Assert.True(two.MoveNext());
            Assert.Equal(documents[i], two.Current.ToJsonString());
            Assert.Throws<InvalidOperationException>(() => mine.ToJsonString());
        }
        SimdJsonError expected = new SimdJsonParser().TryParse("[1,x]"u8, out _);
        Assert.False(one.TryMoveNext(out SimdJsonError error));
        Assert.Equal(expected, error);
        Assert.False(two.TryMoveNext(out error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void Another_parse_ends_the_stream()
    {
        var parser = new SimdJsonParser();
        byte[] input = Utf8("[1] [2] [3]");
        Assert.Throws<InvalidOperationException>(() =>
        {
            SimdJsonDocumentStream stream = parser.ParseMany(input);
            stream.MoveNext();
            parser.Parse(Utf8("{}"));
            stream.MoveNext();
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            SimdJsonDocumentStream stream = parser.ParseMany(input);
            stream.MoveNext();
            parser.ParseMany(input);
            stream.TryMoveNext(out _);
        });
        Assert.Throws<InvalidOperationException>(() =>
        {
            SimdJsonDocumentStream stream = parser.ParseMany(input);
            stream.MoveNext();
            parser.EnsureCapacity(100_000);
            stream.TryMoveNext(out _);
        });
    }

    /// <summary>Every prefix of a stream: the documents before the cut, then at most an error, never an exception.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Every_prefix_of_a_stream_is_read_safely(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        string text = "{\"a\":[1,{\"b\":\"c\\\"d\"}],\"e\":null,\"f\":-0.5e-3}\n[true,false,[],{},[[\"\\u00e9\"]]]\n\"str\" 42 null\n{\"k\":{\"l\":{\"m\":[1,2,3]}}}\n";
        byte[] input = Utf8(text);
        List<(string Json, int Offset)> all = ReadAll(parser, input, out SimdJsonError fullError);
        Assert.Equal(SimdJsonError.None, fullError);
        Assert.Equal(6, all.Count);

        for (int length = 0; length <= input.Length; length++)
        {
            List<(string Json, int Offset)> documents = ReadAll(parser, input[..length], out SimdJsonError error);
            // Every document returned is one of the full stream's, except a number or literal cut short at the end.
            for (int i = 0; i < documents.Count; i++)
            {
                Assert.Equal(all[i].Offset, documents[i].Offset);
                if (i < documents.Count - 1 || documents[i].Json[0] is '{' or '[' or '"')
                {
                    Assert.Equal(all[i].Json, documents[i].Json);
                }
            }
            if (error == SimdJsonError.None)
            {
                Assert.True(documents.Count <= all.Count);
            }
        }
    }

    /// <summary>Random documents, joined with random whitespace (or nothing between containers): the same as one by one.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Random_documents_match_one_by_one_parsing(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        var single = new SimdJsonParser();
        var rng = new Random(1234);
        for (int round = 0; round < 50; round++)
        {
            var generator = new RandomJson(round);
            var documents = new List<byte[]>();
            var input = new List<byte>();
            int count = rng.Next(1, 40);
            for (int i = 0; i < count; i++)
            {
                byte[] document = generator.Document(maxDepth: 4, maxWidth: 6);
                documents.Add(document);
                input.AddRange(document);
                // Whitespace between documents; none only when the next one cannot merge with this one.
                string[] separators = ["\n", " ", "\r\n", "\t\n  ", "\n\n"];
                input.AddRange(Utf8(separators[rng.Next(separators.Length)]));
            }

            int k = 0;
            byte[] bytes = input.ToArray();
            foreach (SimdJsonElement document in parser.ParseMany(bytes))
            {
                using var expected = JsonDocument.Parse(documents[k], new JsonDocumentOptions { MaxDepth = 2048 });
                DomComparer.AssertEqual(document, expected.RootElement);
                TapeChecks.AssertNoNumberOffsets(parser, document.TapeIndex, SimdJsonElement.NextIndex(parser.Document, document.TapeIndex));
                Assert.Equal(single.Parse(documents[k]).ToJsonString(), document.ToJsonString());
                k++;
            }
            Assert.Equal(count, k);

            // With the offsets kept (typed reads), numbers point to their text in the whole input.
            k = 0;
            foreach (SimdJsonElement document in parser.ParseManyKeepingNumberOffsets(bytes))
            {
                Assert.Equal(single.Parse(documents[k]).ToJsonString(), document.ToJsonString());
                TapeChecks.AssertNumberOffsets(parser, bytes, 1, SimdJsonElement.NextIndex(parser.Document, 1));
                k++;
            }
            Assert.Equal(count, k);
        }
    }

    /// <summary>
    /// Numbers in objects and arrays, minified or not, valid or not, the last one near the end of the input: the same
    /// values, number types and errors as one by one (the stream reads short numbers up to the next structural).
    /// </summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Numbers_match_one_by_one_parsing(string kernel)
    {
        var numbers = new List<string>
        {
            "0", "-0", "1", "-1", "7", "10", "-10", "99", "100", "12345678", "-12345678", "123456789", "999999999999999",
            "1234567890123456", "-123456789012345", "12345678901234567", "9223372036854775807", "-9223372036854775808",
            "9223372036854775808", "18446744073709551615", "18446744073709551616", "-9223372036854775809",
            "123456789012345678901", "0.5", "-0.5", "0.0", "-0.0", "1.0", "123.456", "-654.603958", "1.25", "0.1",
            "1234567.89012345", "12345678.9012345", "-1234567.8901234", "123456789012345.6", "1.23456789012345",
            "0.000000000000001", "9007199254740993.5", "1e5", "1E-2", "-1.5e+3", "0.5e1", "1.5E308", "1e400",
            "01", "-01", "00", "1.", ".5", "-", "-.5", "1.e5", "01.5", "00.5", "1..2", "--1", "+1", "1.2.3", "1e", "1e+",
            "0x1", "1a", "-a", "1-", "1.5-", "1.5.",
        };
        var rng = new Random(77);
        for (int i = 0; i < 2000; i++)
        {
            string digits = string.Concat(Enumerable.Range(0, rng.Next(1, 19)).Select(_ => (char)('0' + rng.Next(10))));
            string number = (rng.Next(2) == 0 ? "-" : "") + digits.TrimStart('0').PadLeft(1, '0');
            if (rng.Next(2) == 0)
            {
                number += "." + string.Concat(Enumerable.Range(0, rng.Next(1, 12)).Select(_ => (char)('0' + rng.Next(10))));
            }
            numbers.Add(number);
        }

        SimdJsonParser parser = Kernels.CreateParser(kernel);
        var single = new SimdJsonParser();
        string[] shapes = ["{{\"a\":{0}}}", "[{0}]", "[{0},{0},1]", "{{\"a\":{0},\"b\":[{0},{0}],\"c\":{0}}}", "[ {0} , {0} ]", "{{\"a\": {0} }}", "[[{0}],-2.5,{0}]"];
        foreach (string number in numbers)
        {
            foreach (string shape in shapes)
            {
                string document = string.Format(CultureInfo.InvariantCulture, shape, number);
                // Alone (the number near the end of the input), and before whitespace and another document.
                foreach (string input in new[] { document, document + "\n" + new string(' ', 32) + "[0]" })
                {
                    SimdJsonError expected = single.TryParse(Utf8(document), out SimdJsonElement root);
                    string? expectedJson = expected == SimdJsonError.None ? Describe(root) : null;
                    SimdJsonDocumentStream stream = parser.ParseMany(Utf8(input));
                    bool moved = stream.TryMoveNext(out SimdJsonError error);
                    Assert.True(expected == error, $"{input}: {error} instead of {expected}");
                    if (moved)
                    {
                        Assert.Equal(expectedJson, Describe(stream.Current));
                    }
                }
            }
        }

        // Values with their number types: "Int64 -5", "Double 2.5"...
        static string Describe(SimdJsonElement element) => element.ValueKind switch
        {
            SimdJsonValueKind.Object => "{" + string.Join(",", element.EnumerateObject().ToArray().Select(p => Describe(p.Value))) + "}",
            SimdJsonValueKind.Array => "[" + string.Join(",", element.EnumerateArray().ToArray().Select(Describe)) + "]",
            SimdJsonValueKind.Number => element.NumberType switch
            {
                SimdJsonNumberType.Int64 => "Int64 " + element.GetInt64(),
                SimdJsonNumberType.UInt64 => "UInt64 " + element.GetUInt64(),
                _ => "Double " + BitConverter.DoubleToUInt64Bits(element.GetDouble()).ToString("X16"),
            },
            _ => element.ToJsonString(),
        };
    }

    /// <summary>
    /// Records with an escaped string each mix the outcomes of stage 1's branches from block to block: the stream's
    /// stage 1 goes branch-free for the next inputs, and back once the inputs no longer mix them. The documents are the
    /// same throughout.
    /// </summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Stage1_choices_follow_the_inputs(string kernel)
    {
        var rng = new Random(79);
        byte[] mixed = Utf8(string.Concat(Enumerable.Range(0, 300).Select(i =>
            $"{{\"id\":{i},\"active\":{(rng.Next(3) == 0 ? "false" : "true")},\"user\":{{\"name\":\"user_{i}\",\"tags\":[\"guest\"{(rng.Next(2) == 0 ? ",\"admin\"" : "")}]}}," +
            $"\"score\":{rng.Next(-9999, 9999)},\"note\":\"tricky }},{{ \\\"quoted\\\" ]\\n{{\\n {new string('x', rng.Next(60))}\"}}\n")));
        byte[] plain = Utf8(string.Concat(Enumerable.Range(0, 300).Select(i => $"{{\"id\":{i},\"name\":\"{new string('n', 40 + rng.Next(80))}\"}}\n")));

        var single = new SimdJsonParser();
        string[] Expected(byte[] input) => Encoding.UTF8.GetString(input).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => single.Parse(Utf8(line)).ToJsonString()).ToArray();
        string[] mixedDocuments = Expected(mixed);
        string[] plainDocuments = Expected(plain);

        SimdJsonParser parser = Kernels.CreateParser(kernel);
        parser.StringsInPlace = false; // the choices are for the streams whose strings are copied one by one
        bool adapts = parser.Implementation == SimdJsonImplementation.Avx512;
        for (int i = 0; i < 40; i++)
        {
            bool isMixed = i < 20;
            List<(string Json, int Offset)> documents = ReadAll(parser, isMixed ? mixed : plain, out SimdJsonError error);
            Assert.Equal(SimdJsonError.None, error);
            Assert.Equal(isMixed ? mixedDocuments : plainDocuments, documents.Select(d => d.Json));
            if (i == 0 && adapts)
            {
                Assert.Equal((true, Avx512Classifier.UsesCompressFlatten), parser.NextStreamStage1);
            }
        }
        Assert.Equal((false, false), parser.NextStreamStage1);
    }

    /// <summary>The real-world files joined into one stream: the same values as parsed one by one.</summary>
    [Fact]
    public void Real_files_in_one_stream_match_System_Text_Json()
    {
        TestData.Require();
        string[] files = TestData.ExampleFiles.ToArray();
        Assert.NotEmpty(files);
        var input = new List<byte>();
        var expected = new List<byte[]>();
        foreach (string file in files)
        {
            byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file));
            expected.Add(json);
            input.AddRange(json);
            input.Add((byte)'\n');
        }
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            int k = 0;
            foreach (SimdJsonElement document in parser.ParseMany(input.ToArray()))
            {
                using var reference = JsonDocument.Parse(expected[k], new JsonDocumentOptions { MaxDepth = 2048 });
                DomComparer.AssertEqual(document, reference.RootElement);
                k++;
            }
            Assert.Equal(files.Length, k);
        }
    }

    /// <summary>The JSONTestSuite files, valid or not, as streams: an error or documents, never an exception.</summary>
    [Fact]
    public void Test_suite_files_as_streams_never_throw()
    {
        TestData.Require();
        var accepted = new List<byte>();
        int acceptedCount = 0;
        foreach (string path in Directory.GetFiles(TestData.JsonTestSuite, "*.json"))
        {
            byte[] json = File.ReadAllBytes(path);
            foreach (SimdJsonImplementation kernel in Kernels.Supported)
            {
                var parser = new SimdJsonParser(kernel);
                SimdJsonDocumentStream stream = parser.ParseMany(json);
                while (stream.TryMoveNext(out _))
                {
                    _ = stream.Current.ToJsonString();
                }
            }
            if (Path.GetFileName(path).StartsWith("y_", StringComparison.Ordinal))
            {
                accepted.AddRange(json);
                accepted.Add((byte)'\n');
                acceptedCount++;
            }
        }

        // The valid files in one stream: as many documents, none rejected.
        var all = new SimdJsonParser();
        SimdJsonDocumentStream valid = all.ParseMany(accepted.ToArray());
        int documents = 0;
        SimdJsonError error;
        while (valid.TryMoveNext(out error))
        {
            documents++;
        }
        Assert.Equal(SimdJsonError.None, error);
        Assert.Equal(acceptedCount, documents);
    }
}
