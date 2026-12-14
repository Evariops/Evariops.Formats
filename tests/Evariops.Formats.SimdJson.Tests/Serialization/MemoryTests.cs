using System.Buffers;
using System.Text;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>What typed writes ask of their output, and what the static methods keep per thread.</summary>
public class MemoryTests
{
    [Fact]
    public void Strings_reserve_their_length_rather_than_three_times_it()
    {
        // An output of 1024 bytes holds a string of 400 ASCII characters and one of 300 two-byte characters.
        var bounded = new BoundedBufferWriter(1024);
        var writer = new SimdJsonWriter(bounded);
        writer.WriteString(new string('a', 400));
        writer.WriteString(new string('é', 300));
        writer.Flush();
        Assert.Equal("\"" + new string('a', 400) + "\"\"" + new string('é', 300) + "\"", Encoding.UTF8.GetString(bounded.Written));

        // A large string asks for about its length, not three times it.
        var recording = new RecordingBufferWriter();
        writer = new SimdJsonWriter(recording);
        writer.WriteString(new string('a', 1_000_000));
        writer.Flush();
        Assert.InRange(recording.LargestRequest, 1_000_002, 1_000_002);
        Assert.Equal(1_000_002, recording.Output.WrittenCount);

        // Text beyond ASCII asks for its length first, then grows the output as it is transcoded, at most 1 MiB at a time.
        recording = new RecordingBufferWriter();
        writer = new SimdJsonWriter(recording);
        string mixed = string.Concat(Enumerable.Repeat("日本語 é \"q\" ", 200_000));
        writer.WriteString(mixed);
        writer.Flush();
        Assert.InRange(recording.LargestRequest, 1, mixed.Length + 2);
        Assert.Equal(mixed, System.Text.Json.JsonSerializer.Deserialize<string>(recording.Output.WrittenSpan));

        // A reused serializer keeps a buffer of the size it needed, give or take its doubling.
        var serializer = new SimdJsonSerializer();
        _ = serializer.Serialize(new StringHolder { Value = new string('a', 1_000_000) });
        Assert.InRange(serializer.BufferCapacity, 1_000_011, 2_100_000);
    }

    [Fact]
    public void The_static_methods_keep_a_parser_only_when_it_holds_little()
    {
        long small = 0, large = -1, afterSmall = 0;
        var thread = new Thread(() =>
        {
            _ = SimdJsonSerializer.Deserialize<StringHolder>("{\"Value\":\"a\"}"u8);
            small = SimdJsonSerializer.ThreadParserBytes;

            // 500 KB of input: about 2.5 MB of buffers, which the thread does not keep.
            byte[] big = Encoding.UTF8.GetBytes("{\"Value\":\"" + new string('a', 500_000) + "\"}");
            Assert.Equal(500_000, SimdJsonSerializer.Deserialize<StringHolder>(big)!.Value!.Length);
            large = SimdJsonSerializer.ThreadParserBytes;

            _ = SimdJsonSerializer.Deserialize<StringHolder>("{\"Value\":\"b\"}"u8);
            afterSmall = SimdJsonSerializer.ThreadParserBytes;
        });
        thread.Start();
        thread.Join();
        Assert.InRange(small, 1, 2 << 20);
        Assert.Equal(0, large);
        Assert.InRange(afterSmall, 1, 2 << 20);
    }

    /// <summary>An output of a fixed size, which refuses a request larger than what is left, as a bounded buffer does.</summary>
    private sealed class BoundedBufferWriter(int size) : IBufferWriter<byte>
    {
        private readonly byte[] _buffer = new byte[size];
        private int _written;

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _written);

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            if (sizeHint > _buffer.Length - _written)
            {
                throw new InvalidOperationException($"{sizeHint} bytes asked, {_buffer.Length - _written} left.");
            }
            return _buffer.AsSpan(_written);
        }
    }

    /// <summary>An output that records the largest request, and gives exactly what is asked.</summary>
    private sealed class RecordingBufferWriter : IBufferWriter<byte>
    {
        public ArrayBufferWriter<byte> Output { get; } = new();

        public int LargestRequest { get; private set; }

        public void Advance(int count) => Output.Advance(count);

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            LargestRequest = Math.Max(LargestRequest, sizeHint);
            return Output.GetSpan(sizeHint).Slice(0, Math.Max(sizeHint, 1));
        }
    }
}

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
