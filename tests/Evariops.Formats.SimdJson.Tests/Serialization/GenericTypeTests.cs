using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>Generic types marked [SimdJsonSerializable]: members of their type parameters read and write with the code of the type arguments.</summary>
public class GenericTypeTests
{
    private static readonly JsonSerializerOptions Stj = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Fact]
    public void A_generic_page_reads_and_writes_as_System_Text_Json_does()
    {
        const string json = """{"items":[{"name":"a","count":1},{"name":"b","count":2}],"first":{"name":"a","count":1},"byName":{"b":{"name":"b","count":2}},"array":[null,{"name":"c","count":3}],"next":"n"}""";
        var parser = new SimdJsonParser();
        GenericPage<GenericEntry> page = parser.Deserialize<GenericPage<GenericEntry>>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal(["a", "b"], page.Items!.Select(e => e.Name));
        Assert.Equal(2, page.ByName!["b"].Count);
        Assert.Null(page.Array![0]);
        Assert.Equal("n", page.Next);

        string written = SimdJsonSerializer.SerializeToString(page);
        Assert.Equal(JsonSerializer.Serialize(page, Stj), written);
        Assert.Equal(json + "", written.Replace(",\"previous\":null", "", StringComparison.Ordinal));
    }

    [Fact]
    public void Generic_types_nest_and_recurse()
    {
        var parser = new SimdJsonParser();
        GenericPage<GenericPage<GenericEntry>> pages = parser.Deserialize<GenericPage<GenericPage<GenericEntry>>>(
            """{"items":[{"items":[{"name":"x","count":9}],"previous":{"next":"p"}}]}"""u8)!;
        Assert.Equal("x", pages.Items![0].Items![0].Name);
        Assert.Equal("p", pages.Items[0].Previous!.Next);

        GenericHolder holder = parser.Deserialize<GenericHolder>("""{"page":{"items":[{"name":"h","count":0}]}}"""u8)!;
        Assert.Equal("h", holder.Page!.Items![0].Name);
    }

    [Fact]
    public void A_mismatch_in_a_type_argument_names_its_path()
    {
        SimdJsonException error = Assert.Throws<SimdJsonException>(() =>
            new SimdJsonParser().Deserialize<GenericPage<GenericEntry>>("""{"items":[{"name":"a"},{"count":"two"}]}"""u8));
        Assert.Equal(SimdJsonError.UnexpectedType, error.Error);
        Assert.Equal("$.items[1].count", error.Path);
    }

    [Fact]
    public void Init_required_members_and_constructors_of_generic_types_are_set()
    {
        var parser = new SimdJsonParser();
        GenericBox<GenericEntry> box = parser.Deserialize<GenericBox<GenericEntry>>("""{"value":{"name":"v","count":4},"count":7}"""u8)!;
        Assert.Equal(("v", 7), (box.Value.Name, box.Count));
        Assert.Equal(SimdJsonError.MissingRequiredProperty, parser.TryDeserialize("""{"count":7}"""u8, out GenericBox<GenericEntry>? _));

        GenericEnvelope<GenericEntry> envelope = parser.Deserialize<GenericEnvelope<GenericEntry>>("""{"kind":"entry","payload":{"name":"p","count":1}}"""u8)!;
        Assert.Equal(("entry", "p"), (envelope.Kind, envelope.Payload.Name));
        Assert.Equal("""{"kind":"entry","payload":{"name":"p","count":1}}""", SimdJsonSerializer.SerializeToString(envelope));
    }

    [Fact]
    public void Struct_type_arguments_and_nullable_ones_work()
    {
        var parser = new SimdJsonParser();
        GenericPair<GenericEntry, GenericPoint> pair = parser.Deserialize<GenericPair<GenericEntry, GenericPoint>>("""{"key":{"name":"k","count":1},"value":{"x":1,"y":2}}"""u8);
        Assert.Equal("k", pair.Key!.Name);
        Assert.Equal(new GenericPoint { X = 1, Y = 2 }, pair.Value);
        Assert.Equal("""{"key":{"name":"k","count":1},"value":{"x":1,"y":2}}""", SimdJsonSerializer.SerializeToString(pair));

        pair = parser.Deserialize<GenericPair<GenericEntry, GenericPoint>>("""{"key":null,"value":null}"""u8);
        Assert.Null(pair.Key);
        Assert.Null(pair.Value);
        Assert.Equal("""{"key":null,"value":null}""", SimdJsonSerializer.SerializeToString(pair));
    }

    [Fact]
    public void A_cycle_through_a_generic_type_ends_with_an_error_not_a_stack_overflow()
    {
        var page = new GenericPage<GenericEntry>();
        page.Previous = page;
        SimdJsonException error = Assert.Throws<SimdJsonException>(() => SimdJsonSerializer.SerializeToString(page));
        Assert.Equal(SimdJsonError.DepthExceeded, error.Error);
    }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class GenericEntry
{
    public string? Name { get; set; }

    public int Count { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class GenericPage<T>
    where T : ISimdJsonSerializable<T>
{
    public List<T>? Items { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public T? First { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, T>? ByName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public T?[]? Array { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Next { get; set; }

    public GenericPage<T>? Previous { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class GenericHolder
{
    public GenericPage<GenericEntry>? Page { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class GenericBox<T>
    where T : ISimdJsonSerializable<T>
{
    public required T Value { get; init; }

    public int Count { get; init; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial record GenericEnvelope<T>(string Kind, T Payload)
    where T : ISimdJsonSerializable<T>;

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial struct GenericPoint
{
    public int X { get; set; }

    public int Y { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial struct GenericPair<TKey, TValue>
    where TKey : class, ISimdJsonSerializable<TKey>
    where TValue : struct, ISimdJsonSerializable<TValue>
{
    public TKey? Key { get; set; }

    public TValue? Value { get; set; }
}
