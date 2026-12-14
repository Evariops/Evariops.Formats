using System.Text;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>Writes through interfaces and root sequences, without boxing their enumerators.</summary>
public class InterfaceCollectionTests
{
    [Fact]
    public void Members_declared_as_interfaces_and_root_sequences_write_without_allocation()
    {
        var value = new Collections
        {
            Points = new List<Point> { new() { X = 1 }, new() { Y = 2 } },
            Enumerable = new[] { 1, 2, 3 },
            ReadOnly = new List<int?> { 4, null },
            Colors = new List<Color> { Color.Green },
            Shades = new[] { Shade.Dark },
            Strings = new Dictionary<string, string?> { ["a"] = "x" },
            PointsByName = new Dictionary<string, Point> { ["p"] = new() { Z = 3 } },
        };
        var serializer = new SimdJsonSerializer();
        string json = Encoding.UTF8.GetString(serializer.Serialize(value));
        Assert.Contains("\"Points\":[{\"X\":1,\"Y\":0,\"Z\":0},{\"X\":0,\"Y\":2,\"Z\":0}],\"Enumerable\":[1,2,3],\"ReadOnly\":[4,null]", json, StringComparison.Ordinal);
        Collections back = new SimdJsonParser().Deserialize<Collections>(Encoding.UTF8.GetBytes(json))!;
        Assert.Equal(3.0, back.PointsByName!["p"].Z);
        Assert.Equal("x", back.Strings!["a"]);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int length = 0;
        for (int i = 0; i < 100; i++)
        {
            length += serializer.Serialize(value).Length;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        IEnumerable<Point> list = new List<Point> { new() { X = 1 }, new() { X = 2 } };
        IEnumerable<Point> array = new Point[] { new() { X = 1 }, new() { X = 2 } };
        Assert.Equal(serializer.Serialize(list).ToArray(), serializer.Serialize(array).ToArray());
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            length += serializer.Serialize(list).Length + serializer.Serialize(array).Length;
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.True(length > 0);

        // Other sequences still work, through their enumerator.
        Assert.Equal(serializer.Serialize(list).ToArray(), serializer.Serialize(list.Select(p => p)).ToArray());
        value.Enumerable = new HashSet<int> { 7 };
        Assert.Contains("\"Enumerable\":[7]", Encoding.UTF8.GetString(serializer.Serialize(value)), StringComparison.Ordinal);
    }

    [Fact]
    public void DeserializeList_reads_into_the_list()
    {
        var parser = new SimdJsonParser();
        List<Point>? points = parser.DeserializeList<Point>("[{\"X\":1},{\"Y\":2}]"u8);
        Assert.Equal(2, points!.Count);
        Assert.Equal(2, points.Capacity);
        Assert.Equal(2.0, points[1].Y);
        Assert.Null(parser.DeserializeList<Point>("null"u8));
        Assert.Equal(SimdJsonError.InvalidValue, Assert.Throws<SimdJsonException>(() => parser.DeserializeList<ReturnsEarly>("[{\"a\":1},{\"b\":2}]"u8)).Error);
    }
}
