using System.Text;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

// Typed reads and writes under Native AOT: every feature that could need reflection (init accessors and required
// members through UnsafeAccessor, enums read by name, dates, collections, streams) is exercised and checked.

const string Json = """
    {"name":"Ada","age":36,"email":"ada@example.com","status":"active","born":"1815-12-10T00:00:00Z",
     "scores":[1.5,2.25,-0.125],"tags":{"field":"math","era":"19th"},"id":"0123abcd-4567-89ef-0123-456789abcdef",
     "address":{"city":"London","zip":null},"balance":1234.50,"extra":{"ignored":[1,2,3]}}
    """;

var parser = new SimdJsonParser();
Person person = parser.Deserialize<Person>(Encoding.UTF8.GetBytes(Json))!;
string written = SimdJsonSerializer.SerializeToString(person);
const string Expected = """{"name":"Ada","age":36,"email":"ada@example.com","status":"Active","born":"1815-12-10T00:00:00Z","scores":[1.5,2.25,-0.125],"tags":{"field":"math","era":"19th"},"id":"0123abcd-4567-89ef-0123-456789abcdef","address":{"city":"London","zip":null},"balance":1234.50}""";

int failures = 0;
Check("round trip", written == Expected, written);
Check("init member kept when absent", parser.Deserialize<Person>("""{"name":"x","age":1}"""u8)!.Status == Status.Unknown, "");
Check("enum read ignoring case", parser.Deserialize<Person>("""{"name":"x","age":1,"status":"ACTIVE"}"""u8)!.Status == Status.Active, "");

SimdJsonError error = parser.TryDeserialize("""{"zip":1}"""u8, out Address? _);
Check("required member", error == SimdJsonError.MissingRequiredProperty, error.ToString());

try
{
    parser.Deserialize<Person>("""{"name":"x","age":"old"}"""u8);
    Check("error path", false, "no exception");
}
catch (SimdJsonException e)
{
    Check("error path", e.Error == SimdJsonError.UnexpectedType && e.Path == "$.age", $"{e.Error} {e.Path}");
}

long total = 0;
foreach (Address? address in parser.DeserializeMany<Address>("{\"city\":\"a\",\"zip\":1}\n{\"city\":\"b\",\"zip\":2}\n"u8))
{
    total += address!.Zip ?? 0;
}
Check("stream", total == 3, total.ToString());

// A generic type: its members of type T read and write with the code of the type argument, init members included.
Page<Address> page = parser.Deserialize<Page<Address>>("""{"items":[{"city":"a"},{"city":"b","zip":2}],"next":"n"}"""u8)!;
Check("generic read", page.Items.Count == 2 && page.Items[1].Zip == 2 && page.Next == "n", page.Items.Count.ToString());
string pageJson = SimdJsonSerializer.SerializeToString(page);
Check("generic write", pageJson == """{"items":[{"city":"a","zip":null},{"city":"b","zip":2}],"next":"n"}""", pageJson);

Console.WriteLine(failures == 0 ? "OK" : $"{failures} failure(s)");
return failures == 0 ? 0 : 1;

void Check(string what, bool ok, string detail)
{
    if (!ok)
    {
        failures++;
        Console.WriteLine($"FAILED {what}: {detail}");
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<Status>))]
internal enum Status
{
    Unknown,
    Active,
    Retired,
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial record Person(string Name, int Age)
{
    public string? Email { get; init; }

    public Status Status { get; init; }

    public DateTime Born { get; set; }

    public List<double>? Scores { get; set; }

    public Dictionary<string, string>? Tags { get; set; }

    public Guid Id { get; set; }

    public Address? Address { get; set; }

    public decimal Balance { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class Address
{
    public required string City { get; init; }

    public int? Zip { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class Page<T>
    where T : ISimdJsonSerializable<T>
{
    public required List<T> Items { get; init; }

    public string? Next { get; init; }
}
