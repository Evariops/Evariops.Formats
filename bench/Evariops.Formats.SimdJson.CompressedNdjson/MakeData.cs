using System.Buffers;
using System.Globalization;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace Evariops.Formats.SimdJson.CompressedNdjson;

/// <summary>
/// The data of D. Lemire's "Parsing compressed JSON at 40 GB/s" (2026-10-01), as make_data.cpp in
/// https://github.com/simdjson/simdjson_compressed_demo writes it: the same records from the same std::mt19937_64
/// sequence (seed 1234), cut into the same frames. ManagedCompressions writes libzstd's and lz4's bytes, so the .zst
/// and .lz4 files are the demo's own. The .gz file is written by ManagedCompressions.Zlib at level 6, as the demo's
/// gzopen("wb6"): the same JSON, though not the same bytes as zlib's.
/// </summary>
/// <remarks>
/// <c>make-data out.{ndjson,gz,zst,lz4} [records] [frame bytes]</c>: 1,000,000 records and frames of 256 KiB by
/// default. A frame (or gzip write) holds whole lines: the first line that brings it to the frame size ends it.
/// </remarks>
internal static class MakeData
{
    public static int Run(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("usage: make-data out.{ndjson,gz,zst,lz4} [records] [frame bytes]");
            return 2;
        }
        string path = args[0];
        long n = args.Length > 1 ? long.Parse(args[1], CultureInfo.InvariantCulture) : 1_000_000;
        int frameBytes = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 1 << 18;

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using FileStream file = File.Create(path);
        Action<ReadOnlySpan<byte>> write;
        Stream? gzip = null;
        if (path.EndsWith(".zst", StringComparison.Ordinal))
        {
            var zstd = new ZstdCompressor(new ZstdCompressionOptions { Level = 3, AppendChecksum = true });
            byte[] frame = [];
            write = chunk =>
            {
                int bound = ZstdCompressor.GetMaxCompressedLength(chunk.Length);
                if (frame.Length < bound)
                {
                    frame = new byte[bound];
                }
                if (zstd.Compress(chunk, frame, out _, out int written) != OperationStatus.Done)
                {
                    throw new InvalidOperationException("zstd compression failed");
                }
                file.Write(frame, 0, written);
            };
        }
        else if (path.EndsWith(".lz4", StringComparison.Ordinal))
        {
            // LZ4F_compressFrame with the demo's preferences: the content size, 4 MiB independent blocks, a content
            // checksum, level 0 (the fast compressor).
            var options = new Lz4FrameCompressionOptions
            {
                BlockSize = Lz4BlockSize.Max4MB,
                IndependentBlocks = true,
                ContentChecksum = true,
                WriteContentSize = true,
            };
            var lz4 = new Lz4FrameCompressor(options);
            byte[] frame = [];
            write = chunk =>
            {
                long bound = lz4.GetMaxCompressedLength(chunk.Length);
                if (frame.Length < bound)
                {
                    frame = new byte[bound];
                }
                if (!lz4.TryCompress(chunk, frame, out int written))
                {
                    throw new InvalidOperationException("lz4 compression failed");
                }
                file.Write(frame, 0, written);
            };
        }
        else if (path.EndsWith(".gz", StringComparison.Ordinal))
        {
            gzip = new ZlibCompressionStream(file, new ZlibCompressionOptions { Level = 6 }, ZlibFormat.Gzip, leaveOpen: true);
            write = chunk => gzip.Write(chunk);
            frameBytes = 1 << 20;   // only the size of the writes, as in the demo
        }
        else
        {
            write = chunk => file.Write(chunk);
        }

        var rng = new Mt19937x64(1234);
        var expected = new QueryResult();
        var chunk = new ArrayBufferWriter<byte>(frameBytes + 1024);
        long raw = 0;
        for (long i = 0; i < n; i++)
        {
            AppendRecord(chunk, i, rng, ref expected);
            Append(chunk, "\n"u8);
            if (chunk.WrittenCount >= frameBytes)
            {
                write(chunk.WrittenSpan);
                raw += chunk.WrittenCount;
                chunk.ResetWrittenCount();
            }
        }
        if (chunk.WrittenCount > 0)
        {
            write(chunk.WrittenSpan);
            raw += chunk.WrittenCount;
        }
        gzip?.Dispose();
        file.Flush();

        Console.WriteLine($"wrote {n} records ({raw / 1e6:F1} MB uncompressed, {file.Length:N0} bytes) to {path}");
        Console.WriteLine($"expected: {expected}");
        return 0;
    }

    /// <summary>One record of the demo's records.h (append_record), with the same draws in the same order.</summary>
    public static void AppendRecord(ArrayBufferWriter<byte> output, long id, Mt19937x64 rng, ref QueryResult expected)
    {
        bool active = rng.Next() % 3 != 0;
        bool admin = rng.Next() % 5 == 0;
        long score = (long)(rng.Next() % 20001) - 10000;
        int noteLength = (int)(rng.Next() % 64);
        Append(output, "{\"id\":"u8);
        AppendInteger(output, id);
        Append(output, ",\"active\":"u8);
        Append(output, active ? "true"u8 : "false"u8);
        Append(output, ",\"user\":{\"name\":\"user_"u8);
        AppendInteger(output, id);
        Append(output, "\",\"tags\":["u8);
        Append(output, admin ? "\"staff\",\"admin\""u8 : "\"guest\""u8);
        Append(output, "]},\"score\":"u8);
        AppendInteger(output, score);
        Append(output, ",\"note\":\"tricky },{ \\\"quoted\\\" ]\\n{\\n "u8);
        output.GetSpan(noteLength)[..noteLength].Fill((byte)'x');
        output.Advance(noteLength);
        Append(output, "\"}"u8);
        expected.Count++;
        if (active)
        {
            expected.Active++;
            if (admin)
            {
                expected.AdminScoreSum += score;
            }
        }
    }

    private static void Append(ArrayBufferWriter<byte> output, ReadOnlySpan<byte> bytes) => output.Write(bytes);

    private static void AppendInteger(ArrayBufferWriter<byte> output, long value)
    {
        value.TryFormat(output.GetSpan(20), out int written, default, CultureInfo.InvariantCulture);
        output.Advance(written);
    }
}

/// <summary>std::mt19937_64: the 64-bit Mersenne Twister, with the standard's parameters and seeding.</summary>
internal sealed class Mt19937x64
{
    private const int N = 312;
    private const int M = 156;
    private const ulong MatrixA = 0xB5026F5AA96619E9UL;
    private const ulong UpperMask = 0xFFFFFFFF80000000UL;
    private const ulong LowerMask = 0x7FFFFFFFUL;

    private readonly ulong[] _state = new ulong[N];
    private int _index;

    public Mt19937x64(ulong seed)
    {
        _state[0] = seed;
        for (int i = 1; i < N; i++)
        {
            _state[i] = 6364136223846793005UL * (_state[i - 1] ^ (_state[i - 1] >> 62)) + (ulong)i;
        }
        _index = N;
    }

    public ulong Next()
    {
        if (_index >= N)
        {
            for (int i = 0; i < N; i++)
            {
                ulong x = (_state[i] & UpperMask) | (_state[(i + 1) % N] & LowerMask);
                _state[i] = _state[(i + M) % N] ^ (x >> 1) ^ ((x & 1) != 0 ? MatrixA : 0);
            }
            _index = 0;
        }
        ulong y = _state[_index++];
        y ^= (y >> 29) & 0x5555555555555555UL;
        y ^= (y << 17) & 0x71D67FFFEDA60000UL;
        y ^= (y << 37) & 0xFFF7EEE000000000UL;
        y ^= y >> 43;
        return y;
    }
}
