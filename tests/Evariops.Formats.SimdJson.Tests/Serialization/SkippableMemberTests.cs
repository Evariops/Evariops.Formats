using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

[SimdJsonSerializable]
public sealed partial class Report
{
    public string? Name { get; set; }
    [SimdJsonSkippable] public List<Point>? Samples { get; set; } = [];
    public int Count { get; set; }
    [SimdJsonSkippable, SimdJsonRepeated] public string? Author { get; set; }
    [SimdJsonSkippable] public int Pages { get; init; } = 7;
    [SimdJsonSkippable] public RawText? Extra { get; set; }
    public Report? Next { get; set; }
}

[SimdJsonSerializable]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed partial record SkippableRecord(string Name, [property: SimdJsonSkippable] int Size = 3);

/// <summary>More members than one method reads: they go in groups, whose first and last members are skippable here.</summary>
[SimdJsonSerializable]
public sealed partial class LargeReport
{
    [SimdJsonSkippable] public List<int>? P0 { get; set; } = [9];
    public int P1 { get; set; }
    public string? P2 { get; set; }
    [SimdJsonRepeated] public string? P3 { get; set; }
    public int P4 { get; set; }
    public required int P5 { get; set; }
    [SimdJsonSkippable] public List<Point>? P6 { get; set; }
    [SimdJsonSkippable, SimdJsonRepeated] public string? P7 { get; set; } = "nobody";
    public int P8 { get; set; }
    public int P9 { get; init; }
    [SimdJsonRepeated] public List<string>? P10 { get; set; }
    public int P11 { get; set; }
    public string? P12 { get; set; }
    [SimdJsonSkippable] public int P13 { get; init; } = 7;
}

/// <summary>The same members, which wait for a constructor.</summary>
[SimdJsonSerializable]
public sealed partial record LargeReportRecord(
    [property: SimdJsonSkippable] List<int>? P0,
    int P1,
    string? P2,
    [property: SimdJsonRepeated] string? P3,
    int P4,
    int P5,
    [property: SimdJsonSkippable] List<Point>? P6,
    [property: SimdJsonSkippable, SimdJsonRepeated] string? P7 = "nobody",
    int P8 = 8,
    int P9 = 9,
    [property: SimdJsonRepeated] List<string>? P10 = null,
    int P11 = 11)
{
    public string? P12 { get; set; }
    [SimdJsonSkippable] public int P13 { get; init; } = 7;
}

/// <summary>
/// <see cref="SimdJsonSkippableAttribute"/>: read by default, and as if the JSON did not have it for a parser that skips it.
/// </summary>
public class SkippableMemberTests
{
    private const string Json = """
        {"Name":"a","Samples":[{"X":1},{"X":2}],"Count":2,"Author":"b","Pages":9,"Extra":{ "c" : [1.50] },
         "Next":{"Extra":null,"Name":"n","Samples":null,"Pages":8,"Author":"d","Count":3}}
        """;

    private static IEnumerable<SimdJsonParser> Parsers(bool skip) =>
        Kernels.Supported.SelectMany(k => new[] { true, false }.Select(text => new SimdJsonParser(k) { WithoutTape = text, SkipSkippableMembers = skip }));

    private static string Describe(Report? r)
        => r is null ? "-" : $"{r.Name} {r.Samples?.Count.ToString() ?? "null"} {r.Count} {r.Author ?? "null"} {r.Pages} {r.Extra?.Text ?? "null"} / {Describe(r.Next)}";

    [Fact]
    public void They_are_read_by_default()
    {
        Assert.False(new SimdJsonParser().SkipSkippableMembers);
        foreach (SimdJsonParser parser in Parsers(skip: false).Append(new SimdJsonParser()))
        {
            Assert.Equal("a 2 2 b 9 { \"c\" : [1.50] } / n null 3 d 8 null / -", Describe(parser.Deserialize<Report>(Encoding.UTF8.GetBytes(Json))));
        }
        Assert.Equal("a 2 2 b 9 { \"c\" : [1.50] } / n null 3 d 8 null / -", Describe(SimdJsonSerializer.Deserialize<Report>(Encoding.UTF8.GetBytes(Json))));
    }

    [Fact]
    public void They_keep_the_value_of_a_new_object_when_skipped()
    {
        byte[] json = Encoding.UTF8.GetBytes(Json);
        const string Expected = "a 0 2 null 7 null / n 0 3 null 7 null / -";
        foreach (SimdJsonParser parser in Parsers(skip: true))
        {
            Assert.True(parser.SkipSkippableMembers);
            Assert.Equal(Expected, Describe(parser.Deserialize<Report>(json)));

            // Every typed read of the parser.
            byte[] array = [.. "["u8, .. json, .. ","u8, .. json, .. "]"u8];
            Assert.Equal([Expected, Expected], parser.DeserializeArray<Report>(array)!.Select(Describe));
            Assert.Equal([Expected, Expected], parser.DeserializeList<Report>(array)!.Select(Describe));
            Assert.Equal(SimdJsonError.None, parser.TryDeserialize(json, out Report? value));
            Assert.Equal(Expected, Describe(value));
            var values = new List<string>();
            foreach (Report? report in parser.DeserializeMany<Report>([.. json, .. json]))
            {
                values.Add(Describe(report));
            }
            Assert.Equal([Expected, Expected], values);

            // A reader of one of its documents too.
            SimdJsonReader reader = parser.Parse(json).CreateReader();
            Assert.True(reader.SkipSkippableMembers);
            reader.Read();
            Assert.True(reader.TryReadValue(out value));
            Assert.Equal(Expected, Describe(value));
        }
    }

    [Fact]
    public void Constructors_get_the_default_value()
    {
        byte[] json = "{\"Size\":5,\"Name\":\"a\"}"u8.ToArray();
        Assert.All(Parsers(skip: false), p => Assert.Equal(new SkippableRecord("a", 5), p.Deserialize<SkippableRecord>(json)));
        Assert.All(Parsers(skip: true), p => Assert.Equal(new SkippableRecord("a", 3), p.Deserialize<SkippableRecord>(json)));
    }

    [Fact]
    public void Large_types_skip_them_too()
    {
        CheckLarge<LargeReport>();
        CheckLarge<LargeReportRecord>();
    }

    /// <summary>In any order, and with some of the members only: what System.Text.Json reads without those that are skipped.</summary>
    private static void CheckLarge<T>()
        where T : ISimdJsonSerializable<T>
    {
        string[] members =
        [
            "\"P0\":[1,2,3]", "\"P1\":1", "\"P2\":\"b\"", "\"P3\":\"large-kind\"", "\"P4\":4", "\"P5\":5", "\"P6\":[{\"X\":1},{\"X\":2}]",
            "\"P7\":\"large-author\"", "\"P8\":80", "\"P9\":90", "\"P10\":[\"large-tag\",\"é\"]", "\"P11\":110", "\"P12\":\"l\"", "\"P13\":130",
        ];
        int[] skippable = [0, 6, 7, 13];
        var random = new Random(3);
        for (int round = 0; round < 300; round++)
        {
            int[] order = [.. Enumerable.Range(0, members.Length)];
            if (round % 3 == 1)
            {
                random.Shuffle(order);
            }
            if (round % 3 != 0)
            {
                order = [.. order.Where(i => i == 5 || random.Next(4) != 0)]; // P5 is required
            }
            byte[] json = Encoding.UTF8.GetBytes(Object(order));
            string whenRead = JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(json));
            string whenSkipped = JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(Object(order.Except(skippable))));
            Assert.All(Parsers(skip: false), p => Assert.Equal(whenRead, JsonSerializer.Serialize(p.Deserialize<T>(json))));
            Assert.All(Parsers(skip: true), p => Assert.Equal(whenSkipped, JsonSerializer.Serialize(p.Deserialize<T>(json))));
        }

        string Object(IEnumerable<int> order) => "{" + string.Join(',', order.Select(i => members[i])) + "}";
    }

    [Theory]
    [InlineData("{\"Pages\":\"nine\",\"Count\":1}", SimdJsonError.UnexpectedType, SimdJsonError.None)] // not looked at
    [InlineData("{\"Samples\":[1,{}],\"Count\":1}", SimdJsonError.UnexpectedType, SimdJsonError.None)]
    [InlineData("{\"Pages\":01}", SimdJsonError.InvalidNumber, SimdJsonError.InvalidNumber)] // still JSON
    [InlineData("{\"Samples\":[{},]}", null, null)]
    [InlineData("{\"Author\":\"\\x\"}", SimdJsonError.InvalidEscape, SimdJsonError.InvalidEscape)]
    [InlineData("{\"Extra\":[1}", null, null)]
    [InlineData("{\"Extra\":{\"a\":nul}}", null, null)]
    [InlineData("{\"Pages\":1", null, null)]
    [InlineData("{\"Pages\":1 \"Count\":2}", null, null)]
    [InlineData("{\"Count\":\"x\",\"Pages\":1}", SimdJsonError.UnexpectedType, SimdJsonError.UnexpectedType)] // the others are as before
    public void What_is_skipped_is_still_validated(string json, SimdJsonError? whenRead, SimdJsonError? whenSkipped)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        // Without an expected error: that of the document, invalid.
        SimdJsonError invalid = new SimdJsonParser().TryParse(utf8, out _);
        Assert.Equal(whenRead is null, invalid != SimdJsonError.None && whenSkipped is null);
        Assert.All(Parsers(skip: false), p => Assert.Equal(whenRead ?? invalid, p.TryDeserialize(utf8, out Report? _)));
        Assert.All(Parsers(skip: true), p => Assert.Equal(whenSkipped ?? invalid, p.TryDeserialize(utf8, out Report? _)));
    }

    [Fact]
    public void Skipping_creates_nothing()
    {
        byte[] json = Encoding.UTF8.GetBytes($"{{\"Name\":\"a\",\"Extra\":[{string.Join(',', Enumerable.Repeat("{\"b\":\"some text\"}", 500))}]}}");
        foreach (SimdJsonParser parser in Parsers(skip: true))
        {
            parser.Deserialize<Report>(json);
            // The least of three rounds, without the one-off allocations of the runtime (see AllocationTests).
            long allocated = long.MaxValue;
            for (int round = 0; round < 3; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Report report = parser.Deserialize<Report>(json)!;
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Null(report.Extra);
            }
            Assert.InRange(allocated, 1, 200); // the report, its name and its empty list
        }
    }
}
