using System.Buffers.Binary;
using System.IO.Compression;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// Pages through every codec, both ways: read back as they were at every level and around the sizes where codecs change their
/// ways, by the runtime's own decoders too where it has them; and refused, never failing otherwise, when they are cut,
/// lengthened, altered or said to be of another length. The reference files hold the same codecs, other writers'.
/// </summary>
public sealed class PageCodecTests
{
    public static TheoryData<CompressionCodec> Codecs =>
        [CompressionCodec.Uncompressed, CompressionCodec.Snappy, CompressionCodec.Gzip, CompressionCodec.Brotli, CompressionCodec.Zstd, CompressionCodec.Lz4Raw];

    private static readonly int[] Lengths = [0, 1, 2, 7, 15, 16, 100, 1_000, 65_535, 65_536, 200_000, 1_100_000];

    [Theory]
    [MemberData(nameof(Codecs))]
    public void APageReadsBackAsItWas(CompressionCodec codec)
    {
        Random random = new(11);
        PageCompressor compressor = new(codec);
        PageDecompressor decompressor = new();
        foreach (int length in Lengths)
        {
            for (int shape = 0; shape < 4; shape++)
            {
                byte[] plain = Shaped(random, length, shape);
                byte[] page = Compressed(compressor, plain);
                Assert.True(plain.AsSpan().SequenceEqual(Read(decompressor, codec, page, length)), $"length {length}, shape {shape}");
            }
        }
    }

    [Theory]
    [InlineData(CompressionCodec.Gzip, 0, 9, 6)]
    [InlineData(CompressionCodec.Brotli, 0, 11, 4)]
    [InlineData(CompressionCodec.Zstd, -5, 22, 3)]
    public void EveryLevelReadsBack(CompressionCodec codec, int least, int most, int own)
    {
        byte[] plain = Shaped(new Random(12), 70_000, 1);
        PageDecompressor decompressor = new();
        for (int level = least; level <= most; level++)
        {
            byte[] page = Compressed(new PageCompressor(codec, level), plain);
            Assert.Equal(plain, Read(decompressor, codec, page, plain.Length));
            if (codec != CompressionCodec.Zstd)
            {
                Assert.Equal(plain, OfTheRuntime(codec, page));
            }
        }

        Assert.Equal(own, new PageCompressor(codec).Level);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PageCompressor(codec, most + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PageCompressor(codec, int.MinValue));
    }

    /// <summary>ZSTD's level 0 is its default's other name.</summary>
    [Fact]
    public void ALevelIsToldAsItIs()
    {
        Assert.Equal((3, 1, 0), (new PageCompressor(CompressionCodec.Zstd, 0).Level, new PageCompressor(CompressionCodec.Zstd, 1).Level, new PageCompressor(CompressionCodec.Snappy).Level));
        foreach (CompressionCodec codec in new[] { CompressionCodec.Uncompressed, CompressionCodec.Snappy, CompressionCodec.Lz4Raw })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new PageCompressor(codec, 1));
        }
    }

    /// <summary>The standard does not say how many frames or members a page holds: every one is read, an empty one among them.</summary>
    [Theory]
    [InlineData(CompressionCodec.Gzip)]
    [InlineData(CompressionCodec.Zstd)]
    public void FramesAreReadOneAfterTheOther(CompressionCodec codec)
    {
        Random random = new(13);
        byte[] first = Shaped(random, 70_000, 1);
        byte[] second = Shaped(random, 5_000, 2);
        PageCompressor compressor = new(codec);
        byte[] page = [.. Compressed(compressor, first), .. Compressed(compressor, []), .. Compressed(compressor, second)];
        PageDecompressor decompressor = new();
        Assert.Equal([.. first, .. second], Read(decompressor, codec, page, first.Length + second.Length));
        Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, page, first.Length));
        Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, [.. page, 0], first.Length + second.Length));
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void APageOfAnotherLengthIsRefused(CompressionCodec codec)
    {
        Random random = new(14);
        PageCompressor compressor = new(codec);
        PageDecompressor decompressor = new();
        for (int length = 1; length < 700; length += 1 + (length / 20))
        {
            byte[] plain = Shaped(random, length, 1);
            byte[] page = Compressed(compressor, plain);
            Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, page, length - 1));
            Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, page, length + 1));
            Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, page, 0));
            Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, page[..^1], length));
            Assert.Throws<ParquetFormatException>(() => Read(decompressor, codec, [], length));

            // What was refused leaves nothing behind it.
            Assert.Equal(plain, Read(decompressor, codec, page, length));
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void AnAlteredPageIsReadOrRefusedAndNothingElse(CompressionCodec codec)
    {
        Random random = new(15);
        PageCompressor compressor = new(codec);
        PageDecompressor decompressor = new();
        for (int trial = 0; trial < 2_000; trial++)
        {
            byte[] plain = Shaped(random, random.Next(1, 20_000), random.Next(4));
            byte[] page = Compressed(compressor, plain);
            for (int edits = random.Next(1, 4); edits > 0; edits--)
            {
                int at = random.Next(page.Length);
                page[at] = random.Next(3) == 0 ? (byte)random.Next(256) : (byte)(page[at] ^ (1 << random.Next(8)));
            }

            byte[] cut = random.Next(4) == 0 ? page[..random.Next(page.Length)] : page;
            int length = random.Next(3) == 0 ? random.Next(plain.Length + 100) : plain.Length;
            Refusals.ReadOrRefused<ParquetFormatException>(() => decompressor.Decompress(codec, cut, new byte[length]));
        }
    }

    [Theory]
    [InlineData(CompressionCodec.Lzo, "LZO")]
    [InlineData(CompressionCodec.Lz4, "LZ4")]
    [InlineData((CompressionCodec)8, "8")]
    [InlineData((CompressionCodec)(-1), "-1")]
    public void ACodecWithoutAFormatIsRefused(CompressionCodec codec, string name)
    {
        foreach (Action use in new Action[]
        {
            () => new PageDecompressor().Decompress(codec, new byte[4], new byte[4]),
            () => new PageCompressor(codec),
            () => PageCompressor.MaxCompressedLength(codec, 4),
        })
        {
            ParquetUnsupportedException refused = Assert.Throws<ParquetUnsupportedException>(use);
            Assert.Equal((name, ParquetComponentKind.Codec), (refused.ComponentId, refused.Kind));
        }
    }

    [Theory]
    [MemberData(nameof(Codecs))]
    public void ACompressionIsGivenRoomForItsLongest(CompressionCodec codec)
    {
        byte[] plain = Shaped(new Random(16), 5_000, 0);
        PageCompressor compressor = new(codec);
        int most = PageCompressor.MaxCompressedLength(codec, plain.Length);
        Assert.Throws<ArgumentException>(() => compressor.Compress(plain, new byte[most - 1]));
        Assert.InRange(compressor.Compress(plain, new byte[most]), 1, most);
        Assert.Throws<ArgumentOutOfRangeException>(() => PageCompressor.MaxCompressedLength(codec, -1));
    }

    private static byte[] Compressed(PageCompressor compressor, byte[] plain)
    {
        byte[] page = new byte[PageCompressor.MaxCompressedLength(compressor.Codec, plain.Length)];
        return page[..compressor.Compress(plain, page)];
    }

    private static byte[] Read(PageDecompressor decompressor, CompressionCodec codec, byte[] page, int length)
    {
        byte[] plain = new byte[length];
        decompressor.Decompress(codec, page, plain);
        return plain;
    }

    private static byte[] OfTheRuntime(CompressionCodec codec, byte[] page)
    {
        using MemoryStream compressed = new(page);
        using Stream stream = codec == CompressionCodec.Gzip ? new GZipStream(compressed, CompressionMode.Decompress) : new BrotliStream(compressed, CompressionMode.Decompress);
        using MemoryStream plain = new();
        stream.CopyTo(plain);
        return plain.ToArray();
    }

    /// <summary>Noise; text of few words; short periods, whose matches overlap what they write; doubles of few values, as a column's plain pages hold them.</summary>
    private static byte[] Shaped(Random random, int length, int shape)
    {
        byte[] data = new byte[length];
        ReadOnlySpan<byte> words = "the quick brown fox jumps over the lazy dog, Paris 2026 "u8;
        int period = random.Next(1, 20);
        switch (shape)
        {
            case 0:
                random.NextBytes(data);
                break;
            case 1:
                for (int i = 0; i < length; i++)
                {
                    data[i] = random.Next(12) == 0 ? (byte)random.Next(256) : words[(i * 7 / 3) % words.Length];
                }

                break;
            case 2:
                for (int i = 0; i < length; i++)
                {
                    data[i] = (byte)(i % period * 37);
                }

                break;
            default:
                for (int i = 0; i + 8 <= length; i += 8)
                {
                    BinaryPrimitives.WriteDoubleLittleEndian(data.AsSpan(i), random.Next(500) / 4.0);
                }

                break;
        }

        return data;
    }
}
