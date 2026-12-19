using System.Buffers;
using System.Text;
using System.Text.Json;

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
        Assert.Equal(mixed, JsonSerializer.Deserialize<string>(recording.Output.WrittenSpan));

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
