using System.Text;
using System.Text.Json;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// The strings left where stage 1 copies them (<see cref="TapeBuilder.BuildInPlace"/>): the copy and the backslashes of each
/// kernel, then the distances on which the code depends, between a string and what follows it, and from an escape to the
/// ends of the string and of the blocks. The expected strings come from System.Text.Json.
/// </summary>
public class StringsInPlaceTests
{
    [Fact]
    public void Stage_1_copies_the_input_and_marks_its_backslashes()
    {
        var random = new Random(91);
        byte[] alphabet = "\\\\\"\"\"   \t\n{}[]:,abc123-.\u00e9"u8.ToArray();
        for (int length = 1; length <= 400; length++)
        {
            byte[] input = new byte[length];
            foreach (ref byte b in input.AsSpan())
            {
                b = alphabet[random.Next(alphabet.Length)];
            }
            uint[] expected = new uint[length + Stage1.IndexSlack];
            Stage1.Run(new ScalarClassifier(true), input, expected, out int expectedCount);
            foreach (SimdJsonImplementation kernel in Kernels.Supported)
            {
                uint[] indices = new uint[length + Stage1.IndexSlack];
                byte[] copy = new byte[length + 64];
                ulong[] escapes = new ulong[(length + 63) / 64];
                int count;
                _ = kernel switch
                {
                    SimdJsonImplementation.Avx512 => Stage1.RunWithCopy<Avx512Classifier>(input, indices, copy, escapes, out count, out _),
                    SimdJsonImplementation.Avx2 => Stage1.RunWithCopy<Avx2Classifier>(input, indices, copy, escapes, out count, out _),
                    SimdJsonImplementation.Vector128 => Stage1.RunWithCopy<Vector128Classifier>(input, indices, copy, escapes, out count, out _),
                    _ => Stage1.RunWithCopy<ScalarClassifier>(input, indices, copy, escapes, out count, out _),
                };
                Assert.True(input.AsSpan().SequenceEqual(copy.AsSpan(0, length)), $"{kernel}, {length} bytes: the copy differs");
                for (int i = 0; i < length; i++)
                {
                    Assert.True((input[i] == (byte)'\\') == ((escapes[i / 64] >> (i % 64) & 1) != 0), $"{kernel}, {length} bytes: backslash at {i}");
                }
                Assert.True(expected.AsSpan(0, expectedCount).SequenceEqual(indices.AsSpan(0, count)), $"{kernel}, {length} bytes: the indices differ");
            }
        }
    }

    /// <summary>The closing quote is found from the next structural, back over any whitespace.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Any_whitespace_may_follow_a_string(string kernel)
    {
        SimdJsonParser parser = Parser(kernel);
        for (int space = 0; space <= 70; space++)
        {
            string blank = new(' ', space);
            for (int length = 0; length <= 20; length++)
            {
                string text = new('x', length);
                Check(parser, $"[\"{text}\"{blank},\"\"{blank},{{\"{text}\"{blank}:\"{text}\"{blank},\"b\"{blank}:1{blank},\"c\":\"{text}\"{blank}}}{blank},\"{text}\"{blank}]{blank}");
            }
        }
    }

    /// <summary>One escape at each place of strings of each length, at each place of a block, next to other strings.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void An_escape_changes_its_own_string_only(string kernel)
    {
        SimdJsonParser parser = Parser(kernel);
        string[] escapes = ["\\n", "\\\\", "\\\"", "\\u00e9", "\\uD83D\\uDE00"];
        for (int before = 0; before <= 70; before++)
        {
            for (int after = 0; after <= 70; after += after < 4 ? 1 : 11)
            {
                string escape = escapes[(before + after) % escapes.Length];
                string text = new string('a', before) + escape + new string('b', after);
                Check(parser, $"[\"before the escape\",\"{text}\",\"after it, in the same vectors: more than 64 bytes of text to be left alone\",[\"{text}\",7]]");
                Check(parser, $"{{\"{text}\":\"{text}\" ,\"{text}2\":\"plain\",\"plain\":\"{text}\"}}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Random_strings_match_System_Text_Json(string kernel)
    {
        SimdJsonParser parser = Parser(kernel);
        var random = new Random(92);
        string[] pieces = ["\\n", "\\\\", "\\\"", "\\/", "\\u0041", "\\u20AC", "\\uD83D\\uDE00", "é", "€", "😀", "a", "bc", "def", "0123456789", "{\\\"x\\\":[1,2]}",
            "a text without any escape that is longer than the thirty-two bytes of a vector, and than sixty-four"];
        for (int i = 0; i < 3000; i++)
        {
            var sb = new StringBuilder("[");
            int strings = 1 + random.Next(30);
            for (int k = 0; k < strings; k++)
            {
                sb.Append(k == 0 ? "" : ",").Append(' ', random.Next(8) == 0 ? random.Next(40) : 0).Append('"');
                for (int p = random.Next(6); p > 0; p--)
                {
                    sb.Append(pieces[random.Next(pieces.Length)]);
                }
                sb.Append('"').Append(' ', random.Next(8) == 0 ? random.Next(40) : 0);
            }
            Check(parser, sb.Append(']').ToString());
        }
    }

    [Theory]
    [InlineData("""["a","\x"]""", SimdJsonError.InvalidEscape)]
    [InlineData("""{"\u12G4":1}""", SimdJsonError.InvalidEscape)]
    [InlineData("""["a\u123"]""", SimdJsonError.InvalidEscape)]
    [InlineData("""["a" "b"]""", SimdJsonError.InvalidStructure)]
    [InlineData("""["a"b]""", SimdJsonError.InvalidStructure)]
    [InlineData("""["a"\n]""", SimdJsonError.InvalidStructure)]
    [InlineData("""{"a" "b"}""", SimdJsonError.InvalidStructure)]
    [InlineData("""{"a":"b" "c"}""", SimdJsonError.InvalidStructure)]
    [InlineData("""{"a":"b",}""", SimdJsonError.InvalidStructure)]
    [InlineData("""{"a":"b","c"}""", SimdJsonError.InvalidStructure)]
    [InlineData("""{"a":"b"]""", SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("""["a",["b"]""", SimdJsonError.IncompleteArrayOrObject)]
    [InlineData("""["a"]["b"]""", SimdJsonError.TrailingContent)]
    [InlineData("""["a","b]""", SimdJsonError.UnclosedString)]
    public void Errors_are_those_of_the_other_builder(string json, SimdJsonError expected)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            foreach (bool inPlace in new[] { true, false })
            {
                var parser = new SimdJsonParser(kernel) { StringsInPlace = inPlace };
                Assert.Equal(expected, parser.TryParse(utf8, out _));
                // The parser is as good as new after an error.
                Assert.Equal(SimdJsonError.None, parser.TryParse("""["a\n"]"""u8, out SimdJsonElement root));
                Assert.Equal("a\n", root[0].GetString());
            }
        }
    }

    /// <summary>The choice: text is worth the copy, numbers and whitespace are not. The samples cover the whole document.</summary>
    [Fact]
    public void The_copy_is_for_text()
    {
        Assert.True(SimdJsonParser.HasText("[1]"u8)); // too small to matter
        foreach (int count in new[] { 10, 100, 1_000, 100_000 })
        {
            string names = string.Join(',', Enumerable.Repeat("\"some text here\"", count)), numbers = string.Join(',', Enumerable.Repeat("1234.5678", count));
            Assert.True(SimdJsonParser.HasText(Encoding.UTF8.GetBytes($"[{names}]")));
            Assert.False(SimdJsonParser.HasText(Encoding.UTF8.GetBytes($"[{numbers}]")));
            Assert.False(SimdJsonParser.HasText(Encoding.UTF8.GetBytes($"[{new string(' ', 10 * count)}1]")));
            // Two thirds of text, first or last.
            Assert.True(SimdJsonParser.HasText(Encoding.UTF8.GetBytes($"[{names},{numbers}]")));
            Assert.True(SimdJsonParser.HasText(Encoding.UTF8.GetBytes($"[{numbers},{names}]")));
        }
    }

    /// <summary>The choice on x64: mostly text and, with AVX-512, few escapes. The samples reach both ends of the document.</summary>
    [Fact]
    public void The_copy_is_for_plain_text_on_x64()
    {
        Assert.False(SimdJsonParser.HasPlainText("[\"some text here\"]"u8, fewEscapes: false)); // too small to pay
        foreach (int count in new[] { 20, 100, 1_000, 100_000 })
        {
            string names = string.Join(',', Enumerable.Repeat("\"some text here\"", count)), numbers = string.Join(',', Enumerable.Repeat("1234.5678", count));
            string escaped = string.Join(',', Enumerable.Repeat("\"some \\\"text\\\" here\"", count));
            Assert.True(Choice($"[{names}]", fewEscapes: true));
            Assert.False(Choice($"[{numbers}]", fewEscapes: false));
            Assert.False(Choice($"[{new string(' ', 20 * count)}1]", fewEscapes: false));
            Assert.False(Choice($"[{names},{numbers},{numbers}]", fewEscapes: false)); // a third of text
            Assert.True(Choice($"[{escaped}]", fewEscapes: false));
            Assert.False(Choice($"[{escaped}]", fewEscapes: true));
            // Half of the document escaped, first or last.
            Assert.False(Choice($"[{names},{escaped}]", fewEscapes: true));
            Assert.False(Choice($"[{escaped},{names}]", fewEscapes: true));
        }

        static bool Choice(string json, bool fewEscapes) => SimdJsonParser.HasPlainText(Encoding.UTF8.GetBytes(json), fewEscapes);
    }

    /// <summary>What the parser does by default, on this CPU and with each kernel.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void The_default_follows_the_CPU(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        bool arm = System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported;
        string text = $"[{string.Join(',', Enumerable.Repeat("\"some text here\"", 100))}]";
        string escaped = $"[{string.Join(',', Enumerable.Repeat("\"some \\\"text\\\" here\"", 100))}]";
        Check(parser, text);
        Assert.Equal(arm || kernel is "Avx512" or "Avx2", parser.IsInPlace);
        Check(parser, escaped);
        Assert.Equal(arm || kernel is "Avx2", parser.IsInPlace);
        Check(parser, "[\"a short document\"]");
        Assert.Equal(arm, parser.IsInPlace);
    }

    /// <summary>Each choice in turn with the same parser: nothing is left of the document before.</summary>
    [Fact]
    public void A_parser_changes_its_choice_from_a_document_to_the_next()
    {
        SimdJsonParser parser = new() { StringsInPlace = true };
        string text = $"[{string.Join(',', Enumerable.Repeat("\"some \\\"text\\\" here\"", 200))}]";
        string numbers = $"[{string.Join(',', Enumerable.Repeat("1234.5678,\"\\t\"", 900))}]";
        for (int i = 0; i < 3; i++)
        {
            Check(parser, text);
            Check(parser, numbers);
        }
    }

    // ------------------------------------------------------------------ streams

    /// <summary>Documents of every kind, strings as documents included: the start of the buffer is theirs too.</summary>
    [Theory]
    [MemberData(nameof(Kernels.All), MemberType = typeof(Kernels))]
    public void Streams_match_System_Text_Json(string kernel)
    {
        SimdJsonParser parser = Parser(kernel);
        var random = new Random(93);
        var json = new RandomJson(94);
        int inPlace = 0;
        for (int i = 0; i < 1500; i++)
        {
            var documents = new List<string>();
            for (int k = 1 + random.Next(40); k > 0; k--)
            {
                documents.Add(random.Next(6) switch
                {
                    0 => $"\"a document that is a string{new string('s', random.Next(200))}\"",
                    1 => $"\"\\u00e9{new string('e', random.Next(80))}\\n\"",
                    2 => $"{{\"name\":\"no escape here\",\"text\":\"one \\\"escape\\\" there\",\"n\":{random.Next(1000)}}}",
                    _ => Encoding.UTF8.GetString(json.Document(maxDepth: 1 + i % 5, maxWidth: 1 + i % 9)).Trim(),
                });
            }
            string separator = (i % 3) switch { 0 => "\n", 1 => " \r\n ", _ => "\n\n" };
            byte[] input = Encoding.UTF8.GetBytes(string.Join(separator, documents));
            int next = 0;
            foreach (SimdJsonElement document in parser.ParseMany(input))
            {
                inPlace += next == 0 && parser.IsInPlace ? 1 : 0;
                using JsonDocument expected = JsonDocument.Parse(documents[next]);
                Same(expected.RootElement, document, documents[next]);
                next++;
            }
            Assert.Equal(documents.Count, next);
        }
        Assert.True(inPlace > 1000, inPlace.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>A copy of a stream starts again from where it was made: the escapes before the other one's place too.</summary>
    [Fact]
    public void A_copy_of_a_stream_reads_the_same_documents_again()
    {
        SimdJsonParser parser = new() { StringsInPlace = true };
        string[] documents = [.. Enumerable.Range(0, 60).Select(i => $"[\"document {i}\",\"{(i % 4 == 0 ? "\\t\\\"" : "")}text of {i}{(i % 5 == 0 ? "\\u20ac" : "")}\"]")];
        SimdJsonDocumentStream stream = parser.ParseMany(Encoding.UTF8.GetBytes(string.Join('\n', documents)));
        for (int i = 0; i < documents.Length; i++)
        {
            Assert.True(parser.IsInPlace);
            SimdJsonDocumentStream copy = stream;
            for (int k = i; k < Math.Min(i + 20, documents.Length); k++)
            {
                Assert.True(copy.MoveNext());
                using JsonDocument expected = JsonDocument.Parse(documents[k]);
                Same(expected.RootElement, copy.Current, documents[k]);
            }
            Assert.True(stream.MoveNext());
        }
        Assert.False(stream.MoveNext());
    }

    /// <summary>
    /// The next backslash may be at the other end of the input, or nowhere: a stream looks for it once, not once per call of
    /// the tape builder. Scalars between the arrays make as many calls as there are arrays. 8 MB take some 20 ms, and took
    /// 16 s when each call looked for it.
    /// </summary>
    [Fact]
    public void A_stream_without_escapes_is_read_in_linear_time()
    {
        SimdJsonParser parser = new() { StringsInPlace = true };
        const string pair = "\"aa\" [\"bb\"]\n";
        byte[] input = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(pair, 8_000_000 / pair.Length)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int count = 0;
        foreach (SimdJsonElement _ in parser.ParseMany(input))
        {
            count++;
        }
        Assert.True(parser.IsInPlace);
        Assert.Equal(2 * (8_000_000 / pair.Length), count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
    }

    /// <summary>The same documents, then the same error at the same place, as without the copy.</summary>
    [Fact]
    public void Invalid_streams_end_as_without_the_copy()
    {
        SimdJsonParser inPlace = new() { StringsInPlace = true }, other = new() { StringsInPlace = false };
        var json = new RandomJson(95);
        var mutate = new Random(96);
        byte[] alphabet = "{}[],:\"\\0123456789.-+eE tfnaluxr"u8.ToArray();
        int errors = 0;
        for (int i = 0; i < 6000; i++)
        {
            var bytes = new List<byte>();
            for (int k = 1 + i % 7; k > 0; k--)
            {
                bytes.AddRange(json.Document(maxDepth: 1 + i % 4, maxWidth: 1 + i % 6));
                bytes.Add((byte)'\n');
            }
            byte[] input = [.. bytes];
            input[mutate.Next(input.Length)] = alphabet[mutate.Next(alphabet.Length)];
            string text = Encoding.UTF8.GetString(input);
            SimdJsonDocumentStream actual = inPlace.ParseMany(input), expected = other.ParseMany(input);
            while (true)
            {
                bool moved = expected.TryMoveNext(out SimdJsonError expectedError);
                Assert.True(moved == actual.TryMoveNext(out SimdJsonError error), text);
                Assert.True(expectedError == error, $"{expectedError}, in place {error}: {text}");
                Assert.True(expected.CurrentOffset == actual.CurrentOffset, text);
                if (!moved)
                {
                    errors += error == SimdJsonError.None ? 0 : 1;
                    break;
                }
                Assert.True(expected.Current.ToString() == actual.Current.ToString(), text);
            }
        }
        Assert.True(errors > 1000, errors.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // Every document that has text, whatever the CPU: the default leaves some out on x64.
    private static SimdJsonParser Parser(string kernel)
    {
        SimdJsonParser parser = Kernels.CreateParser(kernel);
        parser.StringsInPlace = true;
        return parser;
    }

    private static void Check(SimdJsonParser parser, string json)
    {
        using JsonDocument expected = JsonDocument.Parse(json);
        SimdJsonError error = parser.TryParse(Encoding.UTF8.GetBytes(json), out SimdJsonElement root);
        Assert.True(error == SimdJsonError.None, $"{error}: {json}");
        Same(expected.RootElement, root, json);
    }

    private static void Same(JsonElement expected, SimdJsonElement actual, string json)
    {
        switch (expected.ValueKind)
        {
            case JsonValueKind.Array:
                Assert.Equal(expected.GetArrayLength(), actual.GetArrayLength());
                int i = 0;
                foreach (SimdJsonElement item in actual.EnumerateArray())
                {
                    Same(expected[i++], item, json);
                }
                break;
            case JsonValueKind.Object:
                using (JsonElement.ObjectEnumerator members = expected.EnumerateObject())
                {
                    foreach (SimdJsonProperty member in actual.EnumerateObject())
                    {
                        Assert.True(members.MoveNext(), json);
                        Assert.True(members.Current.Name == member.Name, $"{member.Name} in {json}");
                        Same(members.Current.Value, member.Value, json);
                    }
                    Assert.False(members.MoveNext(), json);
                }
                break;
            case JsonValueKind.String:
                Assert.True(expected.GetString() == actual.GetString(), $"{actual.GetString()} in {json}");
                break;
            case JsonValueKind.Number:
                Assert.Equal(expected.GetDouble(), actual.GetDouble());
                break;
            default:
                Assert.Equal(expected.ValueKind.ToString(), actual.ValueKind.ToString());
                break;
        }
    }
}
