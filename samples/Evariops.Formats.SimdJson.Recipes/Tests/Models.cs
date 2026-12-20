using System.Text;
using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Item
{
    public long Id { get; set; }

    public string? Name { get; set; }

    public List<string>? Tags { get; set; }

    public double Score { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Batch
{
    public List<Item>? Items { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Envelope
{
    public string? Type { get; set; }

    public RawValue? Payload { get; set; }
}

internal static class Data
{
    public static Item Item(int i) => new() { Id = i, Name = "item " + i, Tags = ["a", "b"], Score = i * 0.5 };

    /// <summary>A batch whose JSON is at least <paramref name="bytes"/> long.</summary>
    public static byte[] BatchJson(int bytes, out int count)
    {
        var json = new StringBuilder("""{"items":[""");
        count = 0;
        while (json.Length < bytes)
        {
            if (count != 0)
            {
                json.Append(',');
            }
            json.Append(FormattableString.Invariant($$"""{"id":{{count}},"name":"item {{count}}","tags":["a","b"],"score":{{count * 0.5}}}"""));
            count++;
        }
        return Encoding.UTF8.GetBytes(json.Append("]}").ToString());
    }
}
