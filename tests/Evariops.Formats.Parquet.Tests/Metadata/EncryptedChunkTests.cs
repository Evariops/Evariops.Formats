using System.Buffers;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>A chunk whose metadata is encrypted, beside the copy a plaintext footer keeps of it for older readers.</summary>
public sealed class EncryptedChunkTests
{
    private sealed class Given(byte[]? plaintext) : IChunkMetadataDecryptor
    {
        public byte[]? Decrypt(ParquetFooter footer, int rowGroup, int column, in ColumnChunkMetadata chunk) => plaintext;
    }

    /// <summary>
    /// The copy says more than the metadata itself: a dictionary, an encoding and a Bloom filter. Once decrypted, the chunk is
    /// what its own metadata says, and its indexes lie where the footer, which alone places them, does.
    /// </summary>
    [Fact]
    public void NothingOfThePlaintextCopyIsLeftOnceDecrypted()
    {
        byte[] own = Struct((ref ThriftCompactWriter writer) => Metadata(ref writer, ParquetEncoding.DeltaBinaryPacked, copy: false));
        ParquetFooter footer = ParquetFooter.Read(Footer());
        Assert.Equal((50, 50, 1u << (int)ParquetEncoding.Plain, 70), Said(new ChunkDirectory(footer).Chunk(0, 0)));

        ColumnChunkMetadata chunk = new ChunkDirectory(footer, new Given(own)).Chunk(0, 0);
        Assert.Equal((-1, 100, 1u << (int)ParquetEncoding.DeltaBinaryPacked, -1), Said(chunk));
        Assert.False(chunk.HasDictionaryPage || chunk.Statistics.IsPresent || chunk.Hidden);
        Assert.Equal((ChunkCrypto.FooterKey, 300L, 30, 400L, 40), (chunk.Crypto, chunk.OffsetIndexOffset, chunk.OffsetIndexLength, chunk.ColumnIndexOffset, chunk.ColumnIndexLength));
        Assert.Equal([1, 2, 3], chunk.EncryptedMetadata.Of(footer.Bytes).ToArray());

        // A decryptor without its key leaves what the copy says.
        Assert.Equal((50, 50, 1u << (int)ParquetEncoding.Plain, 70), Said(new ChunkDirectory(footer, new Given(null)).Chunk(0, 0)));

        static (long Dictionary, long Start, uint Encodings, long Bloom) Said(ColumnChunkMetadata chunk) =>
            (chunk.DictionaryPageOffset, chunk.Start, chunk.Encodings, chunk.BloomFilterOffset);
    }

    private delegate void Writing(ref ThriftCompactWriter writer);

    private static byte[] Struct(Writing fields)
    {
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        short saved = writer.BeginStruct();
        fields(ref writer);
        writer.EndStruct(saved);
        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    private static void Metadata(ref ThriftCompactWriter writer, ParquetEncoding encoding, bool copy)
    {
        writer.WriteI32Field(1, (int)PhysicalType.Int32);
        writer.WriteListField(2, ThriftType.I32, 1);
        writer.WriteI32Element((int)encoding);
        writer.WriteListField(3, ThriftType.Binary, 1);
        writer.WriteStringElement("a");
        writer.WriteI32Field(4, 0);
        writer.WriteI64Field(5, 1);
        writer.WriteI64Field(6, 9);
        writer.WriteI64Field(7, 9);
        writer.WriteI64Field(9, 100);
        if (copy)
        {
            writer.WriteI64Field(11, 50);
            writer.WriteI64Field(14, 70);
        }
    }

    private static byte[] Footer() => Struct((ref ThriftCompactWriter writer) =>
    {
        writer.WriteI32Field(1, 1);
        writer.WriteListField(2, ThriftType.Struct, 2);
        new SchemaElement { Name = "root", ChildCount = 1, TypeLength = -1, ConvertedType = -1, Scale = -1, Precision = -1 }.Write(ref writer);
        new SchemaElement { Name = "a", HasType = true, Type = PhysicalType.Int32, HasRepetition = true, ChildCount = -1, TypeLength = -1, ConvertedType = -1, Scale = -1, Precision = -1 }.Write(ref writer);
        writer.WriteI64Field(3, 1);
        writer.WriteListField(4, ThriftType.Struct, 1);
        short group = writer.BeginStruct();
        writer.WriteListField(1, ThriftType.Struct, 1);
        short chunk = writer.BeginStruct();
        writer.WriteI64Field(2, 0);
        short metadata = writer.BeginStructField(3);
        Metadata(ref writer, ParquetEncoding.Plain, copy: true);
        writer.EndStruct(metadata);
        writer.WriteI64Field(4, 300);
        writer.WriteI32Field(5, 30);
        writer.WriteI64Field(6, 400);
        writer.WriteI32Field(7, 40);
        short crypto = writer.BeginStructField(8);
        short footerKey = writer.BeginStructField(1);
        writer.EndStruct(footerKey);
        writer.EndStruct(crypto);
        writer.WriteBinaryField(9, [1, 2, 3]);
        writer.EndStruct(chunk);
        writer.WriteI64Field(2, 9);
        writer.WriteI64Field(3, 1);
        writer.EndStruct(group);
    });
}
