using System;
using System.Collections.Generic;
using System.Numerics;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A column chunk to write in a footer: what <see cref="ColumnChunkMetadata"/> reads back. What lies in the file after its
/// pages, its Bloom filter and its indexes, is placed as it is written.
/// </summary>
/// <remarks>
/// A chunk encrypted with its column's key, or any encrypted one under a plaintext footer, has its metadata encrypted too: a
/// writer encrypts what <see cref="WriteMetadata"/> writes, once all of it is known, and gives the module as
/// <see cref="EncryptedMetadata"/>. A plaintext footer then keeps a copy for readers older than encryption, without the
/// statistics, which would say what the column holds.
/// </remarks>
public sealed class WrittenChunk
{
    /// <summary>The column's path, its names from the root's child down.</summary>
    public required string[] Path { get; init; }

    /// <summary>The column's physical type.</summary>
    public required PhysicalType Type { get; init; }

    /// <summary>What compresses the chunk's pages.</summary>
    public required CompressionCodec Codec { get; init; }

    /// <summary>The encodings its pages and levels use, one bit per <see cref="ParquetEncoding"/>.</summary>
    public required uint Encodings { get; init; }

    /// <summary>The values the chunk holds, nulls among them.</summary>
    public required long ValueCount { get; init; }

    /// <summary>The bytes the chunk takes once decompressed, its page headers among them.</summary>
    public required long TotalUncompressedSize { get; init; }

    /// <summary>The bytes the chunk takes in the file, its page headers among them.</summary>
    public required long TotalCompressedSize { get; init; }

    /// <summary>Where the first data page starts in the file.</summary>
    public required long DataPageOffset { get; init; }

    /// <summary>Where the dictionary page starts, or -1 for none.</summary>
    public long DictionaryPageOffset { get; init; } = -1;

    /// <summary>The chunk's statistics, or null to give none.</summary>
    public WrittenStatistics? Statistics { get; init; }

    /// <summary>The chunk's pages by kind and encoding; empty to count none.</summary>
    public IReadOnlyList<PageEncodingStats> EncodingStats { get; init; } = [];

    /// <summary>The chunk's size statistics, or null.</summary>
    public ChunkSizes? Sizes { get; init; }

    /// <summary>The box and types of a GEOMETRY's or a GEOGRAPHY's values, or null.</summary>
    public GeospatialStatistics? Geospatial { get; init; }

    /// <summary>Where the Bloom filter starts, or -1 for none.</summary>
    public long BloomFilterOffset { get; set; } = -1;

    /// <summary>The bytes of the Bloom filter, its header among them.</summary>
    public int BloomFilterLength { get; set; }

    /// <summary>Where the offset index starts, or -1 for none.</summary>
    public long OffsetIndexOffset { get; set; } = -1;

    /// <summary>The bytes of the offset index.</summary>
    public int OffsetIndexLength { get; set; }

    /// <summary>Where the column index starts, or -1 for none.</summary>
    public long ColumnIndexOffset { get; set; } = -1;

    /// <summary>The bytes of the column index.</summary>
    public int ColumnIndexLength { get; set; }

    /// <summary>How the chunk is encrypted.</summary>
    public ChunkCrypto Crypto { get; init; }

    /// <summary>The metadata that names the column's key, of a chunk encrypted with one; empty for none.</summary>
    public byte[] KeyMetadata { get; init; } = [];

    /// <summary>The module of the chunk's encrypted metadata; null where the footer, encrypted with the same key or in plaintext as the chunk is, holds it itself.</summary>
    public ReadOnlyMemory<byte>? EncryptedMetadata { get; set; }

    /// <summary>Where the chunk's first page starts in the file.</summary>
    internal long Start => DictionaryPageOffset > 0 && DictionaryPageOffset < DataPageOffset ? DictionaryPageOffset : DataPageOffset;

    /// <summary>Writes the chunk's <c>ColumnMetaData</c> whole: what a writer encrypts as <see cref="EncryptedMetadata"/>.</summary>
    public void WriteMetadata(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        WriteMetadataFields(ref writer, hasStatistics: true);
        writer.EndStruct(saved);
    }

    /// <exception cref="InvalidOperationException">The chunk needs its metadata encrypted, and has none.</exception>
    internal void Write(ref ThriftCompactWriter writer, bool isFooterPlaintext)
    {
        bool isApart = Crypto == ChunkCrypto.ColumnKey || (Crypto == ChunkCrypto.FooterKey && isFooterPlaintext);
        if (isApart != EncryptedMetadata is not null)
        {
            throw new InvalidOperationException(isApart
                ? $"The metadata of the encrypted column '{string.Join('.', Path)}' is not: the footer would give its statistics in plaintext."
                : $"The metadata of the column '{string.Join('.', Path)}' is encrypted apart from a footer that protects it already, or the column is in plaintext.");
        }

        short saved = writer.BeginStruct();

        // Required by the structure and deprecated by the standard: 0, no metadata outside the footer.
        writer.WriteI64Field(Ids.ColumnChunk.FileOffset, 0);
        if (!isApart || isFooterPlaintext)
        {
            short metadata = writer.BeginStructField(Ids.ColumnChunk.MetaData);
            WriteMetadataFields(ref writer, hasStatistics: !isApart);
            writer.EndStruct(metadata);
        }

        if (OffsetIndexOffset >= 0)
        {
            writer.WriteI64Field(Ids.ColumnChunk.OffsetIndexOffset, OffsetIndexOffset);
            writer.WriteI32Field(Ids.ColumnChunk.OffsetIndexLength, OffsetIndexLength);
        }

        if (ColumnIndexOffset >= 0)
        {
            writer.WriteI64Field(Ids.ColumnChunk.ColumnIndexOffset, ColumnIndexOffset);
            writer.WriteI32Field(Ids.ColumnChunk.ColumnIndexLength, ColumnIndexLength);
        }

        WriteCrypto(ref writer);
        if (EncryptedMetadata is { } module)
        {
            writer.WriteBinaryField(Ids.ColumnChunk.EncryptedColumnMetadata, module.Span);
        }

        writer.EndStruct(saved);
    }

    private void WriteCrypto(ref ThriftCompactWriter writer)
    {
        if (Crypto == ChunkCrypto.None)
        {
            return;
        }

        short union = writer.BeginStructField(Ids.ColumnChunk.CryptoMetadata);
        if (Crypto == ChunkCrypto.FooterKey)
        {
            short empty = writer.BeginStructField(Ids.ColumnCryptoMetaData.EncryptionWithFooterKey);
            writer.EndStruct(empty);
        }
        else
        {
            short member = writer.BeginStructField(Ids.ColumnCryptoMetaData.EncryptionWithColumnKey);
            WritePath(ref writer, Ids.EncryptionWithColumnKey.PathInSchema);
            if (KeyMetadata.Length > 0)
            {
                writer.WriteBinaryField(Ids.EncryptionWithColumnKey.KeyMetadata, KeyMetadata);
            }

            writer.EndStruct(member);
        }

        writer.EndStruct(union);
    }

    private void WritePath(ref ThriftCompactWriter writer, short id)
    {
        writer.WriteListField(id, ThriftType.Binary, Path.Length);
        foreach (string name in Path)
        {
            writer.WriteStringElement(name);
        }
    }

    private void WriteMetadataFields(ref ThriftCompactWriter writer, bool hasStatistics)
    {
        writer.WriteI32Field(Ids.ColumnMetaData.Type, (int)Type);
        writer.WriteListField(Ids.ColumnMetaData.Encodings, ThriftType.I32, BitOperations.PopCount(Encodings));
        for (uint left = Encodings; left != 0; left &= left - 1)
        {
            writer.WriteI32Element(BitOperations.TrailingZeroCount(left));
        }

        WritePath(ref writer, Ids.ColumnMetaData.PathInSchema);
        writer.WriteI32Field(Ids.ColumnMetaData.Codec, (int)Codec);
        writer.WriteI64Field(Ids.ColumnMetaData.NumValues, ValueCount);
        writer.WriteI64Field(Ids.ColumnMetaData.TotalUncompressedSize, TotalUncompressedSize);
        writer.WriteI64Field(Ids.ColumnMetaData.TotalCompressedSize, TotalCompressedSize);
        writer.WriteI64Field(Ids.ColumnMetaData.DataPageOffset, DataPageOffset);
        if (DictionaryPageOffset >= 0)
        {
            writer.WriteI64Field(Ids.ColumnMetaData.DictionaryPageOffset, DictionaryPageOffset);
        }

        if (hasStatistics)
        {
            Statistics?.Write(ref writer);
        }

        if (EncodingStats.Count > 0)
        {
            writer.WriteListField(Ids.ColumnMetaData.EncodingStats, ThriftType.Struct, EncodingStats.Count);
            foreach (PageEncodingStats stats in EncodingStats)
            {
                stats.Write(ref writer);
            }
        }

        if (BloomFilterOffset >= 0)
        {
            writer.WriteI64Field(Ids.ColumnMetaData.BloomFilterOffset, BloomFilterOffset);
            writer.WriteI32Field(Ids.ColumnMetaData.BloomFilterLength, BloomFilterLength);
        }

        if (hasStatistics)
        {
            Sizes?.WriteChunk(ref writer);
            Geospatial?.Write(ref writer, Ids.ColumnMetaData.GeospatialStatistics);
        }
    }
}
