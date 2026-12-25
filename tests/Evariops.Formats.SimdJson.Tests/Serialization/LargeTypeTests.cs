using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// The members of a large type are read and written in groups, by a method each: a document goes from one to the other in
/// any order, and the commas, the required members and the values of a constructor go with it.
/// </summary>
public class LargeTypeTests
{
    [Fact]
    public void A_class() => Check<LargeClass>(random => new LargeClass
    {
        M0 = Values.Int(random),
        M1 = Values.Text(random),
        M2 = Values.Number(random),
        M3 = Values.Flag(random),
        M4 = Values.Long(random),
        M5 = Values.Amount(random),
        M6 = Values.Date(random),
        M7 = Values.List(random),
        M8 = Values.Id(random),
        M9 = Values.Int(random),
        M10 = Values.Text(random),
        M11 = Values.Number(random),
        M12 = Values.Flag(random),
        M13 = Values.Long(random),
        M14 = Values.Amount(random),
        M15 = Values.Date(random),
        M16 = Values.List(random),
        M17 = Values.Id(random),
        M18 = Values.Int(random),
        M19 = Values.Text(random),
        M20 = Values.Number(random),
        M21 = Values.Flag(random),
        M22 = Values.Long(random),
        M23 = Values.Amount(random),
        M24 = Values.Date(random),
        M25 = Values.List(random),
        M26 = Values.Id(random),
        M27 = Values.Int(random),
        M28 = Values.Text(random),
        M29 = Values.Number(random),
        M30 = Values.Flag(random),
        M31 = Values.Long(random),
        M32 = Values.Amount(random),
        M33 = Values.Date(random),
        M34 = Values.List(random),
        M35 = Values.Id(random),
        M36 = Values.Int(random),
        M37 = Values.Text(random),
        M38 = Values.Number(random),
        M39 = Values.Flag(random),
    });

    [Fact]
    public void A_class_of_one_more_member_than_a_group() => Check<LargeByOne>(random => new LargeByOne
    {
        M0 = Values.Int(random),
        M1 = Values.Text(random),
        M2 = Values.Number(random),
        M3 = Values.Flag(random),
        M4 = Values.Long(random),
        M5 = Values.Amount(random),
        M6 = Values.Date(random),
        M7 = Values.List(random),
        M8 = Values.Id(random),
        M9 = Values.Int(random),
        M10 = Values.Text(random),
        M11 = Values.Number(random),
        M12 = Values.Flag(random),
    });

    [Fact]
    public void A_struct() => Check<LargeStruct>(random => new LargeStruct
    {
        M0 = Values.Int(random),
        M1 = Values.Text(random),
        M2 = Values.Number(random),
        M3 = Values.Flag(random),
        M4 = Values.Long(random),
        M5 = Values.Amount(random),
        M6 = Values.Date(random),
        M7 = Values.List(random),
        M8 = Values.Id(random),
        M9 = Values.Int(random),
        M10 = Values.Text(random),
        M11 = Values.Number(random),
        M12 = Values.Flag(random),
        M13 = Values.Long(random),
        M14 = Values.Amount(random),
        M15 = Values.Date(random),
        M16 = Values.List(random),
        M17 = Values.Id(random),
        M18 = Values.Int(random),
        M19 = Values.Text(random),
    });

    [Fact]
    public void Required_members_past_the_64th() => Check<LargeRequired>(random => new LargeRequired
    {
        M0 = Values.Int(random),
        M1 = Values.Text(random),
        M2 = Values.Number(random),
        M3 = Values.Flag(random),
        M4 = Values.Long(random),
        M5 = Values.Amount(random),
        M6 = Values.Date(random),
        M7 = Values.List(random),
        M8 = Values.Id(random),
        M9 = Values.Int(random),
        M10 = Values.Text(random),
        M11 = Values.Number(random),
        M12 = Values.Flag(random),
        M13 = Values.Long(random),
        M14 = Values.Amount(random),
        M15 = Values.Date(random),
        M16 = Values.List(random),
        M17 = Values.Id(random),
        M18 = Values.Int(random),
        M19 = Values.Text(random),
        M20 = Values.Number(random),
        M21 = Values.Flag(random),
        M22 = Values.Long(random),
        M23 = Values.Amount(random),
        M24 = Values.Date(random),
        M25 = Values.List(random),
        M26 = Values.Id(random),
        M27 = Values.Int(random),
        M28 = Values.Text(random),
        M29 = Values.Number(random),
        M30 = Values.Flag(random),
        M31 = Values.Long(random),
        M32 = Values.Amount(random),
        M33 = Values.Date(random),
        M34 = Values.List(random),
        M35 = Values.Id(random),
        M36 = Values.Int(random),
        M37 = Values.Text(random),
        M38 = Values.Number(random),
        M39 = Values.Flag(random),
        M40 = Values.Long(random),
        M41 = Values.Amount(random),
        M42 = Values.Date(random),
        M43 = Values.List(random),
        M44 = Values.Id(random),
        M45 = Values.Int(random),
        M46 = Values.Text(random),
        M47 = Values.Number(random),
        M48 = Values.Flag(random),
        M49 = Values.Long(random),
        M50 = Values.Amount(random),
        M51 = Values.Date(random),
        M52 = Values.List(random),
        M53 = Values.Id(random),
        M54 = Values.Int(random),
        M55 = Values.Text(random),
        M56 = Values.Number(random),
        M57 = Values.Flag(random),
        M58 = Values.Long(random),
        M59 = Values.Amount(random),
        M60 = Values.Date(random),
        M61 = Values.List(random),
        M62 = Values.Id(random),
        M63 = Values.Int(random),
        M64 = Values.Text(random),
        M65 = Values.Number(random),
        M66 = Values.Flag(random),
        M67 = Values.Long(random),
        M68 = Values.Amount(random),
        M69 = Values.Date(random),
    });

    [Fact]
    public void A_constructor_and_init_members() => Check<LargeRecord>(random => new LargeRecord(
        Values.Int(random),
        Values.Text(random),
        Values.Number(random),
        Values.Flag(random),
        Values.Long(random),
        Values.Amount(random),
        Values.Date(random),
        Values.List(random),
        Values.Id(random),
        Values.Int(random),
        Values.Text(random),
        Values.Number(random),
        Values.Flag(random),
        Values.Long(random),
        Values.Amount(random),
        Values.Date(random),
        Values.List(random),
        Values.Id(random),
        Values.Int(random),
        Values.Text(random),
        Values.Number(random),
        Values.Flag(random),
        Values.Long(random),
        Values.Amount(random),
        Values.Date(random),
        Values.List(random))
    {
        M26 = Values.Id(random),
        M27 = Values.Int(random),
        M28 = Values.Text(random),
        M29 = Values.Number(random),
        M30 = Values.Flag(random),
        M31 = Values.Long(random),
    });

    [Fact]
    public void Members_written_or_not() => Check<LargeConditional>(random =>
    {
        var value = new LargeConditional();
        if (random.Next(3) == 0) value.M0 = Values.Int(random);
        if (random.Next(3) == 0) value.M1 = Values.Text(random);
        if (random.Next(3) == 0) value.M2 = Values.Number(random);
        if (random.Next(3) == 0) value.M3 = Values.Flag(random);
        if (random.Next(3) == 0) value.M4 = Values.Long(random);
        if (random.Next(3) == 0) value.M5 = Values.Amount(random);
        if (random.Next(3) == 0) value.M6 = Values.Date(random);
        if (random.Next(3) == 0) value.M7 = Values.List(random);
        if (random.Next(3) == 0) value.M8 = Values.Id(random);
        if (random.Next(3) == 0) value.M9 = Values.Int(random);
        if (random.Next(3) == 0) value.M10 = Values.Text(random);
        if (random.Next(3) == 0) value.M11 = Values.Number(random);
        if (random.Next(3) == 0) value.M12 = Values.Flag(random);
        if (random.Next(3) == 0) value.M13 = Values.Long(random);
        if (random.Next(3) == 0) value.M14 = Values.Amount(random);
        if (random.Next(3) == 0) value.M15 = Values.Date(random);
        if (random.Next(3) == 0) value.M16 = Values.List(random);
        if (random.Next(3) == 0) value.M17 = Values.Id(random);
        if (random.Next(3) == 0) value.M18 = Values.Int(random);
        if (random.Next(3) == 0) value.M19 = Values.Text(random);
        if (random.Next(3) == 0) value.M20 = Values.Number(random);
        if (random.Next(3) == 0) value.M21 = Values.Flag(random);
        if (random.Next(3) == 0) value.M22 = Values.Long(random);
        if (random.Next(3) == 0) value.M23 = Values.Amount(random);
        if (random.Next(3) == 0) value.M24 = Values.Date(random);
        if (random.Next(3) == 0) value.M25 = Values.List(random);
        if (random.Next(3) == 0) value.M26 = Values.Id(random);
        if (random.Next(3) == 0) value.M27 = Values.Int(random);
        if (random.Next(3) == 0) value.M28 = Values.Text(random);
        if (random.Next(3) == 0) value.M29 = Values.Number(random);
        return value;
    });

    [Fact]
    public void Unknown_members_refused() => Check<LargeStrict>(random => new LargeStrict
    {
        M0 = Values.Int(random),
        M1 = Values.Text(random),
        M2 = Values.Number(random),
        M3 = Values.Flag(random),
        M4 = Values.Long(random),
        M5 = Values.Amount(random),
        M6 = Values.Date(random),
        M7 = Values.List(random),
        M8 = Values.Id(random),
        M9 = Values.Int(random),
        M10 = Values.Text(random),
        M11 = Values.Number(random),
        M12 = Values.Flag(random),
        M13 = Values.Long(random),
        M14 = Values.Amount(random),
        M15 = Values.Date(random),
    });

    private static void Check<T>(Func<Random, T> create)
        where T : ISimdJsonSerializable<T>
    {
        var options = new JsonSerializerOptions { AllowDuplicateProperties = true };
        var random = new Random(42);
        var parser = new SimdJsonParser();
        var serializer = new SimdJsonSerializer();
        int read = 0, refused = 0;
        for (int i = 0; i < 400; i++)
        {
            T value = create(random);
            string json = JsonSerializer.Serialize(value, options);
            Assert.Equal(json, Encoding.UTF8.GetString(serializer.Serialize(value)));
            CheckRead(json);

            // The members in another order, or all but some, or with others, twice, or with a value of another type.
            List<string> members = [.. JsonNode.Parse(json)!.AsObject().Select(p => $"\"{p.Key}\":{p.Value?.ToJsonString() ?? "null"}")];
            for (int change = 0; change < 6; change++)
            {
                List<string> others = [.. members];
                if (change is 0 or 4)
                {
                    random.Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(others));
                }
                for (int k = random.Next(1, 4); k > 0 && change is not 0; k--)
                {
                    int at = random.Next(others.Count + 1), of = random.Next(70);
                    switch (change)
                    {
                        case 1 when others.Count > 1: others.RemoveAt(Math.Min(at, others.Count - 1)); break;
                        case 2: others.Insert(at, $"\"N{of}\":{{\"M1\":[1,{{}}]}}"); break;
                        case 3 or 4: others.Insert(at, members.Count == 0 ? "\"M0\":1" : members[random.Next(members.Count)]); break;
                        case 5: others.Insert(at, $"\"M{of}\":" + random.Next(5) switch { 0 => "null", 1 => "[]", 2 => "\"x\"", 3 => "1.5", _ => "tru" }); break;
                    }
                }
                CheckRead("{" + string.Join(change == 2 ? " , " : ",", others) + "}");
            }
            CheckRead(json[..random.Next(json.Length)]);
        }
        Assert.True(read > 400 && refused > 400, $"{read} documents read, {refused} refused");

        void CheckRead(string text)
        {
            string? expected = null;
            try
            {
                expected = JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(text, options), options);
            }
            catch (JsonException)
            {
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            string? actual = parser.TryDeserialize(utf8, out T? value) == SimdJsonError.None ? JsonSerializer.Serialize(value, options) : null;
            Assert.True(expected == actual, $"{text}\n{expected ?? "refused"} expected\n{actual ?? "refused"}");
            string? parsed = null;
            if (parser.TryParse(utf8, out SimdJsonElement element) == SimdJsonError.None)
            {
                SimdJsonReader reader = element.CreateReader();
                parsed = reader.Read() && T.TryReadJson(ref reader, out value) ? JsonSerializer.Serialize(value, options) : null;
            }
            Assert.True(expected == parsed, $"From a parsed document: {text}\n{expected ?? "refused"} expected\n{parsed ?? "refused"}");
            _ = expected is null ? refused++ : read++;
        }
    }

    private static class Values
    {
        public static int Int(Random random) => random.Next();
        public static string? Text(Random random) => random.Next(5) == 0 ? null : new string('x', random.Next(40));
        public static double Number(Random random) => Math.Round(random.NextDouble() * 1000, 3);
        public static bool Flag(Random random) => random.Next(2) == 0;
        public static long? Long(Random random) => random.Next(3) == 0 ? null : random.NextInt64();
        public static decimal Amount(Random random) => random.Next(1, 100_000) / 100m;
        public static DateTime Date(Random random) => new(2026, 1, 1 + random.Next(28), random.Next(24), random.Next(60), 0, DateTimeKind.Utc);
        public static List<int>? List(Random random) => random.Next(4) == 0 ? null : [.. Enumerable.Range(0, random.Next(4))];
        public static Guid Id(Random random) => new(random.Next(), 2, 3, 4, 5, 6, 7, 8, 9, 10, 11);
    }
}

[SimdJsonSerializable]
public sealed partial class LargeClass
{
    public int M0 { get; set; }
    public string? M1 { get; set; }
    public double M2 { get; set; }
    public bool M3 { get; set; }
    public long? M4 { get; set; }
    public decimal M5 { get; set; }
    public DateTime M6 { get; set; }
    public List<int>? M7 { get; set; }
    public Guid M8 { get; set; }
    public int M9 { get; set; }
    public string? M10 { get; set; }
    public double M11 { get; set; }
    public bool M12 { get; set; }
    public long? M13 { get; set; }
    public decimal M14 { get; set; }
    public DateTime M15 { get; set; }
    public List<int>? M16 { get; set; }
    public Guid M17 { get; set; }
    public int M18 { get; set; }
    public string? M19 { get; set; }
    public double M20 { get; set; }
    public bool M21 { get; set; }
    public long? M22 { get; set; }
    public decimal M23 { get; set; }
    public DateTime M24 { get; set; }
    public List<int>? M25 { get; set; }
    public Guid M26 { get; set; }
    public int M27 { get; set; }
    public string? M28 { get; set; }
    public double M29 { get; set; }
    public bool M30 { get; set; }
    public long? M31 { get; set; }
    public decimal M32 { get; set; }
    public DateTime M33 { get; set; }
    public List<int>? M34 { get; set; }
    public Guid M35 { get; set; }
    public int M36 { get; set; }
    public string? M37 { get; set; }
    public double M38 { get; set; }
    public bool M39 { get; set; }
}

[SimdJsonSerializable]
public sealed partial class LargeByOne
{
    public int M0 { get; set; }
    public string? M1 { get; set; }
    public double M2 { get; set; }
    public bool M3 { get; set; }
    public long? M4 { get; set; }
    public decimal M5 { get; set; }
    public DateTime M6 { get; set; }
    public List<int>? M7 { get; set; }
    public Guid M8 { get; set; }
    public int M9 { get; set; }
    public string? M10 { get; set; }
    public double M11 { get; set; }
    public bool M12 { get; set; }
}

[SimdJsonSerializable]
public partial struct LargeStruct
{
    public int M0 { get; set; }
    public string? M1 { get; set; }
    public double M2 { get; set; }
    public bool M3 { get; set; }
    public long? M4 { get; init; }
    public decimal M5 { get; set; }
    public DateTime M6 { get; set; }
    public List<int>? M7 { get; set; }
    public Guid M8 { get; set; }
    public int M9 { get; init; }
    public string? M10 { get; set; }
    public double M11 { get; set; }
    public bool M12 { get; set; }
    public long? M13 { get; set; }
    public decimal M14 { get; init; }
    public DateTime M15 { get; set; }
    public List<int>? M16 { get; set; }
    public Guid M17 { get; set; }
    public int M18 { get; set; }
    public string? M19 { get; init; }
}

[SimdJsonSerializable]
public sealed partial class LargeRequired
{
    public required int M0 { get; set; }
    public string? M1 { get; set; }
    public double M2 { get; set; }
    public bool M3 { get; set; }
    public long? M4 { get; set; }
    public decimal M5 { get; set; }
    public DateTime M6 { get; set; }
    public List<int>? M7 { get; set; }
    public Guid M8 { get; set; }
    public int M9 { get; set; }
    public string? M10 { get; set; }
    public double M11 { get; set; }
    public bool M12 { get; set; }
    public required long? M13 { get; set; }
    public decimal M14 { get; set; }
    public DateTime M15 { get; set; }
    public List<int>? M16 { get; set; }
    public Guid M17 { get; set; }
    public int M18 { get; set; }
    public string? M19 { get; set; }
    public double M20 { get; set; }
    public bool M21 { get; set; }
    public long? M22 { get; set; }
    public decimal M23 { get; set; }
    public DateTime M24 { get; set; }
    public List<int>? M25 { get; set; }
    public Guid M26 { get; set; }
    public int M27 { get; set; }
    public string? M28 { get; set; }
    public double M29 { get; set; }
    public required bool M30 { get; set; }
    public long? M31 { get; set; }
    public decimal M32 { get; set; }
    public DateTime M33 { get; set; }
    public List<int>? M34 { get; set; }
    public Guid M35 { get; set; }
    public int M36 { get; set; }
    public string? M37 { get; set; }
    public double M38 { get; set; }
    public bool M39 { get; set; }
    public long? M40 { get; set; }
    public decimal M41 { get; set; }
    public DateTime M42 { get; set; }
    public List<int>? M43 { get; set; }
    public Guid M44 { get; set; }
    public int M45 { get; set; }
    public string? M46 { get; set; }
    public double M47 { get; set; }
    public bool M48 { get; set; }
    public long? M49 { get; set; }
    public decimal M50 { get; set; }
    public DateTime M51 { get; set; }
    public List<int>? M52 { get; set; }
    public Guid M53 { get; set; }
    public int M54 { get; set; }
    public string? M55 { get; set; }
    public double M56 { get; set; }
    public bool M57 { get; set; }
    public long? M58 { get; set; }
    public decimal M59 { get; set; }
    public DateTime M60 { get; set; }
    public List<int>? M61 { get; set; }
    public Guid M62 { get; set; }
    public required int M63 { get; set; }
    public required string? M64 { get; set; }
    public double M65 { get; set; }
    public bool M66 { get; set; }
    public long? M67 { get; set; }
    public decimal M68 { get; set; }
    public required DateTime M69 { get; set; }
}

[SimdJsonSerializable]
public sealed partial record LargeRecord(
    int M0,
    string? M1,
    double M2,
    bool M3,
    long? M4,
    decimal M5,
    DateTime M6,
    List<int>? M7,
    Guid M8,
    int M9,
    string? M10,
    double M11,
    bool M12,
    long? M13,
    decimal M14,
    DateTime M15,
    List<int>? M16,
    Guid M17,
    int M18,
    string? M19,
    double M20,
    bool M21,
    long? M22,
    decimal M23 = 7.5m,
    DateTime M24 = default,
    List<int>? M25 = null)
{
    public Guid M26 { get; set; }
    public int M27 { get; init; }
    public string? M28 { get; set; }
    public double M29 { get; init; }
    public bool M30 { get; set; }
    public long? M31 { get; init; }
}

[SimdJsonSerializable]
public sealed partial class LargeConditional
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int M0 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? M1 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double M2 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool M3 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? M4 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public decimal M5 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime M6 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<int>? M7 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Guid M8 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int M9 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? M10 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double M11 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool M12 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? M13 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public decimal M14 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime M15 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<int>? M16 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Guid M17 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int M18 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? M19 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double M20 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool M21 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? M22 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public decimal M23 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public DateTime M24 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<int>? M25 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public Guid M26 { get; set; }
    public int M27 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? M28 { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public double M29 { get; set; }
}

[SimdJsonSerializable]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed partial class LargeStrict
{
    public int M0 { get; set; }
    public string? M1 { get; set; }
    public double M2 { get; set; }
    public bool M3 { get; set; }
    public long? M4 { get; set; }
    public decimal M5 { get; set; }
    public DateTime M6 { get; set; }
    public List<int>? M7 { get; set; }
    public Guid M8 { get; set; }
    public int M9 { get; set; }
    public string? M10 { get; set; }
    public double M11 { get; set; }
    public bool M12 { get; set; }
    public long? M13 { get; set; }
    public decimal M14 { get; set; }
    public DateTime M15 { get; set; }
}
