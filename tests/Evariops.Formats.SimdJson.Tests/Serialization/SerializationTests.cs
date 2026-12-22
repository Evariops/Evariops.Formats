using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// The generated code against System.Text.Json (reflection, relaxed escaping, the same naming policy): the same bytes
/// when writing, the same objects when reading what System.Text.Json wrote.
/// </summary>
public class SerializationTests
{
    internal static JsonSerializerOptions Stj(JsonNamingPolicy? policy = null) => new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = policy,
    };

    /// <summary>Writes with both libraries (same bytes), then reads System.Text.Json's output back with the generated code.</summary>
    internal static void AssertSameAsStj<T>(T? value, JsonNamingPolicy? policy = null)
        where T : ISimdJsonSerializable<T>
    {
        JsonSerializerOptions options = Stj(policy);
        string expected = JsonSerializer.Serialize(value, options);
        string actual = SimdJsonSerializer.SerializeToString(value);
        Assert.Equal(expected, actual);

        var parser = new SimdJsonParser();
        T? back = parser.Deserialize<T>(Encoding.UTF8.GetBytes(expected));
        Assert.Equal(expected, JsonSerializer.Serialize(back, options));
    }

    internal static Primitives SamplePrimitives(int seed = 1) => new()
    {
        Boolean = seed % 2 == 0,
        Byte = (byte)(200 + seed),
        SByte = (sbyte)-seed,
        Int16 = (short)(-30000 + seed),
        UInt16 = (ushort)(60000 + seed),
        Int32 = -2_000_000_000 + seed,
        UInt32 = 4_000_000_000 + (uint)seed,
        Int64 = long.MinValue + seed,
        UInt64 = ulong.MaxValue - (ulong)seed,
        Single = 3.14159274f * seed,
        Double = 0.1 + seed,
        Decimal = 12.50m + seed,
        Char = (char)('a' + seed),
        String = "tab\there \"quoted\" back\\slash é 日本 \u0001" + seed,
        DateTime = new DateTime(2024, 1, 15, 10, 30, 0, DateTimeKind.Utc).AddTicks(seed * 1234567),
        DateTimeOffset = new DateTimeOffset(2024, 2, 29, 23, 59, 59, TimeSpan.FromHours(-5)).AddMilliseconds(seed),
        DateOnly = new DateOnly(1999, 12, 31).AddDays(seed),
        TimeOnly = new TimeOnly(23, 59, 58).Add(TimeSpan.FromTicks(seed)),
        TimeSpan = TimeSpan.FromDays(-seed) + TimeSpan.FromTicks(seed),
        Guid = new Guid(seed, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11),
        Uri = new Uri("https://example.com/path?q=" + seed),
        Bytes = [1, 2, 3, (byte)seed],
        Color = Color.Blue,
        Shade = Shade.VeryDark,
        Big = Big.Large,
        ColorName = Color.Green,
    };

    [Fact]
    public void Primitives_match_System_Text_Json()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            AssertSameAsStj(SamplePrimitives(seed));
        }
        AssertSameAsStj(new Primitives());
    }

    [Fact]
    public void Nullables_match_System_Text_Json()
    {
        AssertSameAsStj(new Nullables());
        AssertSameAsStj(new Nullables
        {
            Int32 = -5,
            Double = 1e-300,
            Decimal = 79228162514264337593543950335m,
            DateTime = new DateTime(2020, 5, 6, 7, 8, 9, 123, DateTimeKind.Unspecified),
            Guid = Guid.Empty,
            Color = (Color)42,
            Shade = (Shade)99,
            Point = new Point { X = 1.5, Y = -2.25, Z = double.Epsilon },
            String = "",
            Object = SamplePrimitives(3),
        });
    }

    [Fact]
    public void Collections_match_System_Text_Json()
    {
        AssertSameAsStj(new Collections());
        AssertSameAsStj(new Collections
        {
            Array = [1, -2, int.MaxValue],
            List = ["a", null, "", "é"],
            Points = [new Point { X = 1 }, new Point { Y = 2, Z = 3 }],
            Enumerable = [5, 6],
            ReadOnly = [1, null, 3],
            Colors = [Color.Red, Color.Blue],
            Shades = [Shade.Light, Shade.Dark, (Shade)7],
            Dictionary = new() { ["one"] = 1, ["two \"2\""] = 2, [""] = 0 },
            Strings = new Dictionary<string, string?> { ["k"] = null, ["l"] = "v" },
            PointsByName = new Dictionary<string, Point> { ["origin"] = default },
            Jagged = [[1, 2], [], [3]],
            Nested = [[1], [2, 3], []],
            Blobs = [[1, 2], [], [255]],
            Mixed = new() { ["a"] = [new Point { X = 9 }, null] },
        });
        AssertSameAsStj(new Collections { Array = [], List = [], Dictionary = [], Jagged = [] });
    }

    [Fact]
    public void Records_and_constructors_match_System_Text_Json()
    {
        AssertSameAsStj(new Person("Ada", 36) { Email = "ada@example.com", Tags = ["math"] });
        AssertSameAsStj(new Person("", 0));
        AssertSameAsStj(new WithConstructor("x", 3, Color.Green) { Extra = 2.5 });
        AssertSameAsStj(new WithConstructor());

        var parser = new SimdJsonParser();
        Coordinates c = parser.Deserialize<Coordinates>("{\"Latitude\":48.85,\"Longitude\":2.35}"u8);
        Assert.Equal(new Coordinates(48.85, 2.35), c);
        Assert.Equal("{\"Latitude\":48.85,\"Longitude\":2.35}", SimdJsonSerializer.SerializeToString(c));
    }

    [Fact]
    public void Missing_constructor_parameters_get_their_default_values()
    {
        var parser = new SimdJsonParser();
        WithConstructor value = parser.Deserialize<WithConstructor>("{\"Name\":\"n\"}"u8)!;
        WithConstructor expected = JsonSerializer.Deserialize<WithConstructor>("{\"Name\":\"n\"}")!;
        Assert.Equal(expected.Name, value.Name);
        Assert.Equal(expected.Count, value.Count);
        Assert.Equal(expected.Color, value.Color);
        Assert.Equal(expected.Extra, value.Extra);
        Assert.Equal((7, Color.Blue, 1.5), (value.Count, value.Color, value.Extra));
    }

    [Fact]
    public void Init_members_the_json_lacks_keep_their_initial_values()
    {
        var parser = new SimdJsonParser();
        WithInit empty = parser.Deserialize<WithInit>("{}"u8)!;
        Assert.Equal(("default", 42), (empty.Name, empty.Value));
        Assert.Equal([1, 2], empty.Items);

        WithInit set = parser.Deserialize<WithInit>("{\"Name\":\"n\",\"Value\":1,\"Items\":[]}"u8)!;
        Assert.Equal(("n", 1), (set.Name, set.Value));
        Assert.Empty(set.Items);
        AssertSameAsStj(set);
    }

    [Fact]
    public void Required_members_are_required()
    {
        var parser = new SimdJsonParser();
        WithRequired value = parser.Deserialize<WithRequired>("{\"Id\":\"a\",\"Count\":2,\"Label\":null}"u8)!;
        Assert.Equal(("a", 2, null, "none"), (value.Id, value.Count, value.Label, value.Note));

        var e = Assert.Throws<SimdJsonException>(() => parser.Deserialize<WithRequired>("{\"Id\":\"a\",\"Label\":\"l\"}"u8));
        Assert.Equal(SimdJsonError.MissingRequiredProperty, e.Error);
        Assert.Contains("'Count'", e.Message, StringComparison.Ordinal);
        Assert.Equal("$", e.Path);
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<WithRequired>("{\"Id\":\"a\",\"Label\":\"l\"}"));

        Assert.Equal(SimdJsonError.MissingRequiredProperty, parser.TryDeserialize("{\"Id\":\"a\",\"Count\":1}"u8, out WithRequired? _));
        AssertSameAsStj(new WithRequired { Id = "x", Count = 3, Label = "y", Note = "z" });
    }

    [Fact]
    public void System_Text_Json_attributes_are_honored()
    {
        var value = new WithAttributes
        {
            Renamed = 1,
            Ignored = 99,
            SkippedWhenNull = null,
            SkippedWhenDefault = 0,
            NullableWhenDefault = null,
            Kept = null,
            First = 2,
            Last = 3,
            Field = 4,
            Escaped = "a\"b",
            Strange = 6,
        };
        value.SetPrivate(5);
        AssertSameAsStj(value);
        value.SkippedWhenNull = "s";
        value.SkippedWhenDefault = 7;
        value.NullableWhenDefault = 0;
        AssertSameAsStj(value);

        // Read: [JsonIgnore] members and getter-only properties are not read; a private setter with [JsonInclude] is.
        var parser = new SimdJsonParser();
        WithAttributes read = parser.Deserialize<WithAttributes>("{\"Ignored\":1,\"PublicGetterOnly\":9,\"PrivateSetter\":8,\"custom_name\":2,\"Field\":3}"u8)!;
        Assert.Equal((5, 3, 8, 2, 3), (read.Ignored, read.PublicGetterOnly, read.PrivateSetter, read.Renamed, read.Field));
    }

    [Fact]
    public void Naming_policies_match_System_Text_Json()
    {
        AssertSameAsStj(new SnakeCase { UserId = 1, XMLHttpRequest = "x", SHA512Hash = 2, Kept = 3 }, JsonNamingPolicy.SnakeCaseLower);
        AssertSameAsStj(new CamelCase { UserId = 1, URLValue = "u", A = 2 }, JsonNamingPolicy.CamelCase);
        Assert.Equal("{\"user_id\":1,\"xml_http_request\":null,\"sha512_hash\":0,\"Explicit\":0}", SimdJsonSerializer.SerializeToString(new SnakeCase { UserId = 1 }));
    }

    [Fact]
    public void Inherited_members_hidden_members_and_overrides_match_System_Text_Json()
    {
        AssertSameAsStj(new Dog { Name = "Rex", GoodBoy = true, Legs = 3, Hidden = "h" });
        AssertSameAsStj(new Dog());
    }

    [Fact]
    public void Nested_recursive_empty_keyword_and_internal_types()
    {
        AssertSameAsStj(new Outer.Inner { Value = 5 });
        AssertSameAsStj(new Node { Id = 1, Next = new Node { Id = 2 }, Children = [new Node { Id = 3, Children = [] }] });
        AssertSameAsStj(new Empty());
        AssertSameAsStj(new Keywords { @class = 1, @event = "e" });
        AssertSameAsStj(new InternalType { Value = 7 });
    }

    [Fact]
    public void Types_implemented_by_hand_can_be_members()
    {
        var weather = new Weather { Temperature = new Celsius(21.5), History = [new Celsius(-3), new Celsius(0.25)] };
        string json = SimdJsonSerializer.SerializeToString(weather);
        Assert.Equal("{\"Temperature\":21.5,\"History\":[-3,0.25]}", json);
        Weather back = new SimdJsonParser().Deserialize<Weather>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal(21.5, back.Temperature.Degrees);
        Assert.Equal([-3, 0.25], back.History!.Select(c => c.Degrees));
    }

    [Fact]
    public void Null_root_and_null_members()
    {
        var parser = new SimdJsonParser();
        Assert.Null(parser.Deserialize<Primitives>("null"u8));
        Assert.Equal("null", SimdJsonSerializer.SerializeToString<Primitives>(null));
        Assert.Null(parser.Deserialize<Nullables>("{\"Object\":null,\"String\":null}"u8)!.Object);
        Assert.Equal(SimdJsonError.UnexpectedType, parser.TryDeserialize("null"u8, out Point _));
    }

    [Fact]
    public void Unknown_properties_are_skipped_or_rejected()
    {
        var parser = new SimdJsonParser();
        Point p = parser.Deserialize<Point>("{\"W\":{\"deep\":[1,{\"x\":2}]},\"X\":1,\"V\":[],\"Q\":null,\"Z\":3,\"x\":5}"u8);
        Assert.Equal((1.0, 0.0, 3.0), (p.X, p.Y, p.Z));

        // A known property with a value of another kind is an error, with its path.
        var mismatch = Assert.Throws<SimdJsonException>(() => parser.Deserialize<Point>("{\"X\":1,\"Y\":[]}"u8));
        Assert.Equal((SimdJsonError.UnexpectedType, "$.Y"), (mismatch.Error, mismatch.Path));

        var e = Assert.Throws<SimdJsonException>(() => parser.Deserialize<Strict>("{\"X\":1,\"Y\":2}"u8));
        Assert.Equal(SimdJsonError.UnknownProperty, e.Error);
        Assert.Equal("$.Y", e.Path);
        Assert.Equal(1, parser.Deserialize<Strict>("{\"X\":1}"u8)!.X);
    }

    [Fact]
    public void Duplicate_properties_keep_the_last_value()
    {
        var parser = new SimdJsonParser();
        Assert.Equal(2, parser.Deserialize<InternalType>("{\"Value\":1,\"Value\":2}"u8)!.Value);
        Assert.Equal(2, parser.Deserialize<Collections>("{\"Dictionary\":{\"a\":1,\"a\":2}}"u8)!.Dictionary!["a"]);

        // Elements give the first, a documented difference from typed reads and from System.Text.Json.
        SimdJsonElement root = parser.Parse("{\"Value\":1,\"Value\":2}"u8);
        Assert.Equal((1, 1, 1), (root["Value"u8].GetInt32(), root["Value"].GetInt32(), root.AtPointer("/Value"u8).GetInt32()));
        Assert.Equal(2, root.GetPropertyCount());
    }

    [Fact]
    public void Property_names_are_compared_after_unescaping_and_case_sensitively()
    {
        var parser = new SimdJsonParser();
        Assert.Equal(5, parser.Deserialize<InternalType>("{\"\\u0056alue\":5}"u8)!.Value);
        Assert.Equal(0, parser.Deserialize<InternalType>("{\"value\":5}"u8)!.Value);
        Assert.Equal(6, parser.Deserialize<WithAttributes>("{\"é\\\"\\\\\\t\":6}"u8)!.Strange);
    }
}
