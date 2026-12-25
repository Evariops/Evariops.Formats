using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

[SimdJsonSerializable]
public sealed partial class Repeated
{
    [SimdJsonRepeated] public string? Kind { get; set; }
    [SimdJsonRepeated] public List<string?>? Names { get; set; }
    [SimdJsonRepeated] public string[]? Array { get; set; }
    [SimdJsonRepeated] public IReadOnlyList<string>? ReadOnly { get; set; }
    [SimdJsonRepeated] public Dictionary<string, string?>? Labels { get; set; }
    [SimdJsonRepeated] public IReadOnlyDictionary<string, int>? Counts { get; set; }
    [SimdJsonRepeated] public Dictionary<string, List<string>>? Groups { get; set; }
    [SimdJsonRepeated] public Dictionary<string, Point>? Points { get; set; }
    [SimdJsonRepeated, JsonInclude] public string? Field;

    // Next to the same shapes without the attribute, whose code must not be shared.
    public string? Id { get; set; }
    public List<string?>? Ids { get; set; }
    public Dictionary<string, string?>? Notes { get; set; }
}

[SimdJsonSerializable]
public sealed partial record RepeatedRecord([property: SimdJsonRepeated] string Unit, [property: SimdJsonRepeated] string? Zone = "none")
{
    [SimdJsonRepeated] public required string Kind { get; init; }
}

/// <summary>The same members without the attribute: what they read must not depend on it.</summary>
[SimdJsonSerializable]
public sealed partial class NotRepeated
{
    public string? Kind { get; set; }
    public List<string?>? Names { get; set; }
    public Dictionary<string, string?>? Labels { get; set; }
}

/// <summary>
/// <see cref="SimdJsonRepeatedAttribute"/>: the same strings as without it, and one instance for those that come again.
/// </summary>
public class RepeatedStringTests
{
    private static readonly JsonSerializerOptions s_unescaped = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly SimdJsonParser[] Parsers =
        [.. Kernels.Supported.SelectMany(k => new[] { true, false }.Select(text => new SimdJsonParser(k) { WithoutTape = text }))];

    [Fact]
    public void A_string_that_comes_again_is_the_same_instance()
    {
        // Texts of this test only: the table is shared with the other tests, which run at the same time.
        byte[] json = """
            {"Kind":"rep-kind","Names":["rep-a","rep-b","rep-a"],"Array":["rep-c"],"ReadOnly":["rep-d"],"Labels":{"rep-key":"rep-value"},
             "Counts":{"rep-count":1},"Groups":{"rep-group":["rep-e"]},"Points":{"rep-point":{"X":1}},"Field":"rep-field",
             "Id":"rep-kind","Ids":["rep-a"],"Notes":{"rep-key":"rep-value"}}
            """u8.ToArray();
        foreach (SimdJsonParser parser in Parsers)
        {
            Retry(() =>
            {
                Repeated a = parser.Deserialize<Repeated>(json)!, b = parser.Deserialize<Repeated>(json)!;
                return ReferenceEquals(a.Kind, b.Kind) && ReferenceEquals(a.Names![0], b.Names![2]) && ReferenceEquals(a.Names[0], a.Names[2])
                    && ReferenceEquals(a.Array![0], b.Array![0]) && ReferenceEquals(a.ReadOnly![0], b.ReadOnly![0])
                    && SameKeys(a.Labels!, b.Labels!) && ReferenceEquals(a.Labels!["rep-key"], b.Labels!["rep-key"])
                    && SameKeys(a.Counts!, b.Counts!) && SameKeys(a.Points!, b.Points!)
                    && SameKeys(a.Groups!, b.Groups!) && ReferenceEquals(a.Groups!["rep-group"][0], b.Groups!["rep-group"][0])
                    && ReferenceEquals(a.Field, b.Field);
            });

            // Only the members that ask for it.
            Repeated c = parser.Deserialize<Repeated>(json)!, d = parser.Deserialize<Repeated>(json)!;
            Assert.NotSame(c.Id, d.Id);
            Assert.NotSame(c.Id, c.Kind);
            Assert.NotSame(c.Ids![0], d.Ids![0]);
            Assert.NotSame(c.Notes!.Keys.Single(), d.Notes!.Keys.Single());
            Assert.NotSame(c.Notes!["rep-key"], d.Notes!["rep-key"]);
        }

        static bool SameKeys<T>(IReadOnlyDictionary<string, T> a, IReadOnlyDictionary<string, T> b) => ReferenceEquals(a.Keys.Single(), b.Keys.Single());
    }

    /// <summary>Another test may take the place of a string between two reads: seldom, and not five times in a row.</summary>
    private static void Retry(Func<bool> check) => Assert.Contains(Enumerable.Range(0, 5), _ => check());

    [Fact]
    public void Constructors_and_init_members_take_them_too()
    {
        byte[] json = """{"Unit":"rep-unit","Kind":"rep-init"}"""u8.ToArray();
        foreach (SimdJsonParser parser in Parsers)
        {
            Retry(() =>
            {
                RepeatedRecord a = parser.Deserialize<RepeatedRecord>(json)!, b = parser.Deserialize<RepeatedRecord>(json)!;
                Assert.Equal(("rep-unit", "none", "rep-init"), (a.Unit, a.Zone, a.Kind));
                return ReferenceEquals(a.Unit, b.Unit) && ReferenceEquals(a.Kind, b.Kind);
            });
        }
    }

    [Fact]
    public void Large_types_take_them_too()
    {
        // Read in groups of members, by a method each: P3 is in the first one, the others in the second.
        byte[] json = """{"P3":"rep-large","P5":5,"P7":"rep-author","P10":["rep-tag"]}"""u8.ToArray();
        foreach (SimdJsonParser parser in Parsers)
        {
            Retry(() =>
            {
                LargeReport a = parser.Deserialize<LargeReport>(json)!, b = parser.Deserialize<LargeReport>(json)!;
                return ReferenceEquals(a.P3, b.P3) && ReferenceEquals(a.P7, b.P7) && ReferenceEquals(a.P10![0], b.P10![0]);
            });
        }
    }

    [Fact]
    public void The_values_are_those_that_System_Text_Json_reads()
    {
        // From a small alphabet, so that strings come again, and share a place in the table with others.
        var random = new Random(5);
        string[] pieces = ["a", "b", "abcdefgh", "é", "\\n", "\\u00e9", "\\\"", "日本", "\\ud83d\\ude00", "\U0001F600", "\\u0000", "-", new string('x', 60), " "];
        for (int round = 0; round < 3000; round++)
        {
            string labels = string.Join(',', Enumerable.Range(0, random.Next(4)).Select(_ => $"{Text()}:{Value()}"));
            string names = string.Join(" , ", Enumerable.Range(0, random.Next(5)).Select(_ => Value()));
            byte[] json = Encoding.UTF8.GetBytes($"{{\"Kind\":{Value()},\"Names\":[{names}],\"Labels\":{{{labels}}}}}");
            string expected = JsonSerializer.Serialize(JsonSerializer.Deserialize<NotRepeated>(json));
            foreach (SimdJsonParser parser in Parsers)
            {
                Repeated value = parser.Deserialize<Repeated>(json)!;
                Assert.Equal(expected, JsonSerializer.Serialize(new NotRepeated { Kind = value.Kind, Names = value.Names, Labels = value.Labels }));
            }
        }

        string Value() => random.Next(8) == 0 ? "null" : Text();

        string Text() => "\"" + string.Concat(Enumerable.Range(0, random.Next(5)).Select(_ => pieces[random.Next(pieces.Length)])) + "\"";
    }

    [Fact]
    public void Reads_and_writes_agree_with_System_Text_Json()
    {
        byte[] json = """{"Kind":null,"Names":[],"Counts":{"a":1,"b":2},"Groups":{"g":["x","y"],"h":[]},"Points":{"p":{"X":1.5,"Y":2,"Z":0}},"Labels":{"k":null},"Field":"f"}"""u8.ToArray();
        Repeated value = SimdJsonSerializer.Deserialize<Repeated>(json)!;
        Assert.Equal(JsonSerializer.Serialize(JsonSerializer.Deserialize<Repeated>(json)), JsonSerializer.Serialize(value));
        Assert.Equal(JsonSerializer.Serialize(value), SimdJsonSerializer.SerializeToString(value));
    }

    [Theory]
    [InlineData("""{"Kind":1}""", "$.Kind")]
    [InlineData("""{"Names":["a",true]}""", "$.Names[1]")]
    [InlineData("""{"Labels":{"a":{}}}""", "$.Labels.a")]
    [InlineData("""{"Labels":[]}""", "$.Labels")]
    public void What_does_not_fit_fails_as_before(string json, string path)
    {
        foreach (SimdJsonParser parser in Parsers)
        {
            Assert.Equal(SimdJsonError.UnexpectedType, parser.TryDeserialize(Encoding.UTF8.GetBytes(json), out Repeated? _, out SimdJsonException? exception));
            Assert.Equal(path, exception!.Path);
        }
    }

    // ------------------------------------------------------------------ the table

    [Fact]
    public void Every_length_gives_the_string_of_its_bytes()
    {
        for (int length = 0; length <= RepeatedStrings.MaxLength + 2; length++)
        {
            string text = string.Create(length, length, static (chars, n) =>
            {
                for (int i = 0; i < chars.Length; i++)
                {
                    chars[i] = (char)('!' + (i * 7 + n) % 90);
                }
            });
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            bool kept = length is > 0 and <= RepeatedStrings.MaxLength;
            Assert.Equal(kept ? text : null, RepeatedStrings.Get(utf8));
            Assert.Equal(kept ? text : null, RepeatedStrings.Get(utf8));

            // One byte differs, wherever it is: never the string of the other.
            for (int i = 0; i < length; i++)
            {
                byte[] other = (byte[])utf8.Clone();
                other[i] ^= 1;
                Assert.Equal(kept ? Encoding.UTF8.GetString(other) : null, RepeatedStrings.Get(other));
            }
        }
    }

    [Fact]
    public void Strings_that_are_not_ASCII_are_not_taken_for_others()
    {
        // As many bytes as the ASCII string before it, or as many characters.
        foreach (string text in new[] { "aa", "é", "é1", "aaa", "日", "日本", "aaaaaa", "\u007f", "\u0080", "a\u0000b" })
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            Assert.Equal(Ascii.IsValid(text) ? text : null, RepeatedStrings.Get(utf8));
            Assert.Equal(Ascii.IsValid(text) ? text : null, RepeatedStrings.Get(utf8));
        }
    }

    [Fact]
    public void Strings_that_the_table_does_not_keep_are_read_all_the_same()
    {
        // Too long, or not ASCII: the reader makes them, from the text or once unescaped, at every length of its blocks.
        foreach (string piece in new[] { "a", "é", "日", "\U0001F600", "aé日", "\n", "\\é" })
        {
            foreach (int count in Enumerable.Range(0, 70).Append(RepeatedStrings.MaxLength).Append(RepeatedStrings.MaxLength + 1).Append(2000))
            {
                string text = string.Concat(Enumerable.Repeat(piece, count));
                string json = JsonSerializer.Serialize(text, s_unescaped);
                byte[] utf8 = Encoding.UTF8.GetBytes($"{{\"Kind\":{json},\"Names\":[{json}],\"Labels\":{{{json}:{json}}}}}");
                foreach (SimdJsonParser parser in Parsers)
                {
                    Repeated value = parser.Deserialize<Repeated>(utf8)!;
                    Assert.Equal(text, value.Kind);
                    Assert.Equal([text], value.Names!);
                    Assert.Equal(KeyValuePair.Create(text, (string?)text), value.Labels!.Single());
                }
            }
        }
    }

    [Fact]
    public void Names_of_one_kind_spread_over_the_table()
    {
        // 1,000 names that differ by a few characters, at the start, in the middle or at the end: thrown at random, 1,000
        // strings would take 887 places of 4,096.
        Func<int, string>[] kinds =
        [
            i => $"node-{i}", i => $"{i}-node", i => $"app-{i}-7d9f8c6b5d-web", i => $"registry.example.com/team-{i % 10}/service-{i / 10}:v1.2.3",
            i => $"10.0.{i % 4}.{i / 4}", i => $"kubernetes.io/metadata.name-{i:D6}-suffix-of-the-label", i => new string((char)('a' + i % 26), 1 + i / 26),
        ];
        foreach (Func<int, string> kind in kinds)
        {
            int places = Enumerable.Range(0, 1000).Select(i => RepeatedStrings.Index(Encoding.UTF8.GetBytes(kind(i)))).Distinct().Count();
            Assert.True(places > 800, $"{kind(1)}: {places} places");
        }
    }

    [Fact]
    public async Task Threads_share_the_table()
    {
        // More strings than places, so that they keep replacing one another.
        byte[][] texts = [.. Enumerable.Range(0, 6000).Select(i => Encoding.UTF8.GetBytes($"thread-{i}-{new string('z', i % 40)}"))];
        string[] expected = [.. texts.Select(Encoding.UTF8.GetString)];
        await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(() =>
        {
            var random = new Random(seed);
            for (int i = 0; i < 200_000; i++)
            {
                int k = random.Next(texts.Length);
                if (RepeatedStrings.Get(texts[k]) != expected[k])
                {
                    Assert.Fail($"{expected[k]} gave another string");
                }
            }
        })));
    }
}
