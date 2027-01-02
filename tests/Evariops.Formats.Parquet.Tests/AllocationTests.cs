namespace Evariops.Formats.Parquet.Tests;

/// <summary>What the hot paths allocate once warm: nothing. The caller gives every destination and every working buffer.</summary>
public sealed class AllocationTests
{
    [Fact]
    public void DecodingAPageAllocatesNothing()
    {
        int[] ints = [.. Enumerable.Range(0, 5_000).Select(i => i * 7 % 1_000)];
        long[] longs = [.. ints.Select(i => (long)i << 20)];
        uint[] codes = [.. ints.Select(i => (uint)i)];
        byte[] delta32 = new byte[DeltaBinaryPacked.MaxSize32(ints.Length)];
        byte[] delta64 = new byte[DeltaBinaryPacked.MaxSize64(longs.Length)];
        byte[] runs = new byte[RleHybridEncoder.MaxSize(codes.Length, 10)];
        int written32 = DeltaBinaryPacked.Encode32(ints, delta32);
        int written64 = DeltaBinaryPacked.Encode64(longs, delta64);
        int writtenRuns = RleHybridEncoder.Encode(codes, 10, runs);
        byte[] plain = [.. longs.SelectMany(BitConverter.GetBytes)];
        byte[] split = new byte[plain.Length];
        byte[] snappy = new byte[Snappy.MaxCompressedLength(plain.Length)];
        int writtenSnappy = Snappy.Compress(plain, snappy);
        byte[] gzip = Gzipped(plain);
        uint[] tables = new uint[Inflate.TableEntries];

        Nothing("DELTA_BINARY_PACKED, 32 bits", () => DeltaBinaryPacked.Decode32(delta32.AsSpan(0, written32), ints));
        Nothing("DELTA_BINARY_PACKED, 64 bits", () => DeltaBinaryPacked.Decode64(delta64.AsSpan(0, written64), longs));
        Nothing("runs and bit-packed groups", () => new RleHybridDecoder(10).Read(runs.AsSpan(0, writtenRuns), codes));
        Nothing("BYTE_STREAM_SPLIT", () => ByteStreamSplit.Encode(plain, 8, split));
        Nothing("Snappy", () => Snappy.Decompress(snappy.AsSpan(0, writtenSnappy), plain));
        Nothing("GZIP", () => Gzip.Decompress(gzip, plain, tables));
    }

    /// <summary>
    /// Counter mode allocates what the runtime's AES does for the same blocks, which is something on .NET 10 and nothing since:
    /// 64 bytes a call there, each call 4 KiB of keystream.
    /// </summary>
    [Fact]
    public void CounterModeAllocatesWhatTheRuntimesAesDoes()
    {
        byte[] plain = new byte[40_000];
        byte[] key = new byte[16];
        using ModuleCipher cipher = new(key, counterMode: true);
        using System.Security.Cryptography.Aes aes = System.Security.Cryptography.Aes.Create();
        aes.Key = key;
        byte[] module = new byte[plain.Length + ModuleCipher.CtrOverhead];
        cipher.Encrypt(ModuleType.DataPage, plain, [], module);
        byte[] blocks = new byte[4_096];
        byte[] stream = new byte[4_096];
        long runtime = Allocated(() =>
        {
            for (int at = 0; at < plain.Length; at += blocks.Length)
            {
                aes.EncryptEcb(blocks, stream, System.Security.Cryptography.PaddingMode.None);
            }
        });
        Assert.Equal(runtime, Allocated(() => cipher.Decrypt(ModuleType.DataPage, module, [], plain)));
    }

    private static byte[] Gzipped(byte[] bytes)
    {
        using MemoryStream stream = new();
        using (System.IO.Compression.GZipStream gzip = new(stream, System.IO.Compression.CompressionLevel.Optimal))
        {
            gzip.Write(bytes);
        }

        return stream.ToArray();
    }

    private static void Nothing(string what, Action decode)
    {
        long bytes = Allocated(decode);
        Assert.True(bytes == 0, $"{what} allocates {bytes} bytes.");
    }

    private static long Allocated(Action decode)
    {
        decode();
        decode();
        long before = GC.GetAllocatedBytesForCurrentThread();
        decode();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
