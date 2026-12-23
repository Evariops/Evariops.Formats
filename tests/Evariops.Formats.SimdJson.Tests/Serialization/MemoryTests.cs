using System.Buffers;
using System.Text;
using System.Text.Json;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

[SimdJsonSerializable]
public sealed partial class LargeOutput
{
    public List<LargeOutputItem>? Items { get; set; }
}

[SimdJsonSerializable]
public sealed partial class LargeOutputItem
{
    public string? Text { get; set; }

    public double Number { get; set; }
}

/// <summary>What typed writes ask of their output, and what the static methods keep between calls.</summary>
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
        Assert.Equal(mixed, JsonSerializer.Deserialize<string>(recording.Output.WrittenSpan));

        // A reused serializer keeps a buffer of the size it needed, give or take its doubling.
        var serializer = new SimdJsonSerializer();
        _ = serializer.Serialize(new StringHolder { Value = new string('a', 1_000_000) });
        Assert.InRange(serializer.BufferCapacity, 1_000_011, 2_100_000);
    }

    [Fact]
    public void Large_outputs_of_the_static_methods_do_not_allocate_their_buffers_again()
    {
        // Sizes on both sides of what a serializer keeps (1 MiB) and of each doubling, large and small ones in turn, with a
        // failure in between: what was written to a rented buffer must never show in a later output.
        var warm = new LargeOutput { Items = [.. Enumerable.Repeat(new LargeOutputItem { Text = new string('w', 1000) }, 5000)] };
        _ = SimdJsonSerializer.SerializeToUtf8Bytes(warm);
        foreach (int count in (int[])[1, 1040, 10, 1050, 2100, 1, 5000, 100, 4200])
        {
            var value = new LargeOutput { Items = [.. Enumerable.Range(0, count).Select(i => new LargeOutputItem { Text = new string((char)('a' + (i % 26)), 1000) })] };
            byte[] expected = JsonSerializer.SerializeToUtf8Bytes(value);
            Assert.True(expected.AsSpan().SequenceEqual(SimdJsonSerializer.SerializeToUtf8Bytes(value)));
            Assert.Equal(Encoding.UTF8.GetString(expected), SimdJsonSerializer.SerializeToString(value));

            var failing = new LargeOutput { Items = [.. value.Items!, new LargeOutputItem { Text = "x", Number = double.NaN }] };
            Assert.Throws<ArgumentException>(() => SimdJsonSerializer.SerializeToUtf8Bytes(failing));
        }

        // The result, and nothing else. The best of a few calls: the array pool gives memory up when the other tests make
        // the GC run.
        long least = long.MaxValue, length = 0;
        for (int i = 0; i < 10; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            length = SimdJsonSerializer.SerializeToUtf8Bytes(warm).Length;
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.InRange(least, length, length + 10_000);
    }

    [Fact]
    public void Large_parsers_are_kept_within_a_budget_for_all_of_them()
    {
        static SimdJsonParser Used(LargeParsers pool, int bytes)
        {
            SimdJsonParser parser = pool.Take() ?? new SimdJsonParser();
            parser.Parse(Encoding.ASCII.GetBytes("\"" + new string('a', bytes - 2) + "\""));
            return parser;
        }

        long each = Used(new LargeParsers(0), 100_000).RetainedBytes;
        var pool = new LargeParsers(2 * each);
        SimdJsonParser[] parsers = [Used(pool, 100_000), Used(pool, 100_000), Used(pool, 100_000)];
        foreach (SimdJsonParser parser in parsers)
        {
            pool.Put(parser);
        }
        Assert.Equal(2 * each, pool.RetainedBytes);   // the third one does not fit
        Assert.Same(parsers[1], pool.Take());         // the last one kept is the first one taken
        Assert.Same(parsers[0], pool.Take());
        Assert.Null(pool.Take());
        Assert.Equal(0, pool.RetainedBytes);
    }

    [Fact]
    public void Shared_slots_give_an_instance_to_one_caller_at_a_time()
    {
        var slots = new SharedSlots<int[]>(4);
        Assert.Null(slots.Take(out int home));
        int[][] kept = [[0], [0], [0], [0], [0]];
        foreach (int[] instance in kept)
        {
            slots.Put(instance, home);   // the fifth finds no slot
        }
        var taken = new HashSet<int[]>(ReferenceEqualityComparer.Instance);
        while (slots.Take(out home) is int[] instance)
        {
            Assert.True(taken.Add(instance));
        }
        Assert.Equal(4, taken.Count);

        foreach (int[] instance in taken)
        {
            slots.Put(instance, home);
        }
        Parallel.For(0, 100_000, _ =>
        {
            int[] instance = slots.Take(out int start) ?? [0];
            Assert.Equal(1, Interlocked.Increment(ref instance[0]));   // nobody else has it
            Interlocked.Decrement(ref instance[0]);
            slots.Put(instance, start);
        });
    }

    [Fact]
    public async Task The_static_methods_reuse_their_parsers_whatever_the_thread()
    {
        // 500 KB of input: 1 MB for the string it gives, and about 2.5 MB more for a new parser. The other tests share the
        // pool, so one call that finds a parser is enough: a call that builds one each time would never pass.
        byte[] large = Encoding.UTF8.GetBytes("{\"Value\":\"" + new string('a', 500_000) + "\"}");
        long least = long.MaxValue;
        for (int i = 0; i < 50; i++)
        {
            least = Math.Min(least, await Task.Run(() =>
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(500_000, SimdJsonSerializer.Deserialize<StringHolder>(large)!.Value!.Length);
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }, TestContext.Current.CancellationToken));
        }
        Assert.InRange(least, 1_000_000, 1_100_000);
    }

    [Fact]
    public void A_parser_of_small_documents_holds_little()
    {
        // The static methods do not count the parsers of documents up to 16 KB: whatever these hold, it is at most 20 times that.
        const int Size = 16 << 10;
        var parser = new SimdJsonParser();
        for (int length = 1000; length < Size; length += 500)
        {
            parser.Parse(Encoding.ASCII.GetBytes("[" + string.Concat(Enumerable.Repeat("0,", (length - 3) / 2)) + "0]"));
            parser.Parse(Encoding.ASCII.GetBytes("\"" + new string('a', length - 2) + "\""));
            parser.Parse(Encoding.ASCII.GetBytes("[" + string.Concat(Enumerable.Repeat("[],", (length - 4) / 3)) + "[]]"));
        }
        Assert.InRange(parser.RetainedBytes, Size, 20 * Size);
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
