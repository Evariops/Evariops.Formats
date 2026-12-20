using System.Text.Json;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Kestrel;

// One model for both libraries: the attributes are System.Text.Json's, which SimdJson's generator reads too.

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Item
{
    public long Id { get; set; }

    public string? Name { get; set; }

    public List<string>? Tags { get; set; }

    public double Score { get; set; }

    public bool Active { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Batch
{
    public List<Item>? Items { get; set; }
}

/// <summary>System.Text.Json's source generator, as a trimmed or Native AOT application uses it.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Batch))]
internal sealed partial class BenchJsonContext : JsonSerializerContext;

internal static class Payloads
{
    /// <summary>The body sizes measured, in bytes: what a request of each size holds, roughly.</summary>
    public static readonly int[] Sizes = [200, 2_000, 200_000, 2_000_000];

    /// <summary>A batch whose JSON is about <paramref name="bytes"/> long (items of about 90 bytes).</summary>
    public static Batch Batch(int bytes)
    {
        var items = new List<Item>();
        int length = 11;
        for (int i = 0; length < bytes || items.Count == 0; i++)
        {
            var item = new Item { Id = 1_000_000 + i, Name = "item number " + i, Tags = ["alpha", "beta"], Score = i * 0.25, Active = i % 2 == 0 };
            items.Add(item);
            length += 90;
        }
        return new Batch { Items = items };
    }
}
