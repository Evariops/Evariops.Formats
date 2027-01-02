using System.Buffers.Binary;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>The README's examples, as they are written there.</summary>
public sealed class ReadmeTests
{
    [Fact]
    public void ReadingAPage()
    {
        string customers = Path.Combine(ReferenceFiles.Root, "data/delta_encoding_required_column.parquet");

        byte[] file = File.ReadAllBytes(customers);
        int length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
        ParquetFooter footer = ParquetFooter.Read(file.AsMemory(file.Length - 8 - length, length));

        // The second column of the first row group: INT32, required, uncompressed, in one page.
        ColumnChunkMetadata chunk = new ChunkDirectory(footer).Chunk(rowGroup: 0, column: 1);
        ReadOnlySpan<byte> bytes = file.AsSpan((int)chunk.Start);
        PageHeader page = PageHeader.Read(bytes);

        int[] values = new int[page.ValueCount];
        DeltaBinaryPacked.Decode32(bytes.Slice(page.HeaderLength, page.CompressedPageSize), values);

        Assert.Equal((100, 949_850, 1_090_695), (values.Length, values[0], values[1]));
    }

    [Fact]
    public void DecompressingAPage()
    {
        byte[] file = ReferenceFiles.Read("data/alltypes_plain.snappy.parquet");
        int length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
        ColumnChunkMetadata chunk = new ChunkDirectory(ParquetFooter.Read(file.AsMemory(file.Length - 8 - length, length))).Chunk(rowGroup: 0, column: 0);
        ReadOnlySpan<byte> bytes = file.AsSpan((int)chunk.Start);
        PageHeader page = PageHeader.Read(bytes);

        PageDecompressor pages = new();
        byte[] plain = new byte[page.UncompressedPageSize];
        pages.Decompress(chunk.Codec, bytes.Slice(page.HeaderLength, page.CompressedPageSize), plain);

        // The ids of two rows, the dictionary of the column.
        Assert.Equal((CompressionCodec.Snappy, 6, 7), (chunk.Codec, BinaryPrimitives.ReadInt32LittleEndian(plain), BinaryPrimitives.ReadInt32LittleEndian(plain.AsSpan(4))));
    }
}
