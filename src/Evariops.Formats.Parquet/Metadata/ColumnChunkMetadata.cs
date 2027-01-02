using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>How a column chunk is encrypted, as its <c>crypto_metadata</c> says.</summary>
public enum ChunkCrypto : byte
{
    /// <summary>In plaintext.</summary>
    None,

    /// <summary>With the footer's key.</summary>
    FooterKey,

    /// <summary>With a key of its own, which its key metadata names.</summary>
    ColumnKey,
}

/// <summary>
/// A column chunk's <c>ColumnChunk</c> and <c>ColumnMetaData</c> flattened: where its pages and
/// indexes lie, how it is compressed, and where its statistics lie: in <see cref="Source"/>, the
/// footer, or the plaintext of its encrypted metadata.
/// </summary>
public struct ColumnChunkMetadata
{
    /// <summary>The bytes the chunk's ranges point into.</summary>
    public ReadOnlyMemory<byte> Source;

    /// <summary>How the chunk is encrypted.</summary>
    public ChunkCrypto Crypto;

    /// <summary>The metadata naming a column key, in the footer.</summary>
    public ByteRange KeyMetadata;

    /// <summary>The chunk's <c>ColumnMetaData</c> encrypted with its column's key, in the footer.</summary>
    public ByteRange EncryptedMetadata;

    /// <summary>Whether nothing is known of the chunk but where its indexes lie: its metadata is encrypted, the footer has no copy of it in plaintext, and its key was not given.</summary>
    public bool Hidden;

    /// <summary>The column's physical type.</summary>
    public PhysicalType Type;

    /// <summary>The encodings the chunk declares, a bit per <see cref="ParquetEncoding"/> number.</summary>
    public uint Encodings;

    /// <summary>Whether the chunk declares an encoding number above 31, which no bit holds.</summary>
    public bool HasUnknownEncoding;

    /// <summary>The column's path, a Thrift list of names.</summary>
    public ByteRange PathInSchema;

    /// <summary>The names of <see cref="PathInSchema"/>.</summary>
    public int PathLength;

    /// <summary>What compresses the chunk's pages.</summary>
    public CompressionCodec Codec;

    /// <summary>The values the chunk holds, nulls among them.</summary>
    public long ValueCount;

    /// <summary>The bytes the chunk takes once decompressed, its page headers among them.</summary>
    public long TotalUncompressedSize;

    /// <summary>The bytes the chunk takes in the file, its page headers among them.</summary>
    public long TotalCompressedSize;

    /// <summary>Where the first data page starts in the file.</summary>
    public long DataPageOffset;

    /// <summary>The dictionary page's offset, or -1.</summary>
    public long DictionaryPageOffset;

    /// <summary>The chunk's statistics.</summary>
    public ColumnStatistics Statistics;

    /// <summary>Whether <c>encoding_stats</c> shows every data page dictionary-encoded; false when absent.</summary>
    public bool AllDataPagesDictionary;

    /// <summary>Whether the chunk carries <c>encoding_stats</c>.</summary>
    public bool HasEncodingStats;

    /// <summary>The Bloom filter's offset, or -1.</summary>
    public long BloomFilterOffset;

    /// <summary>The Bloom filter's length, header included, or -1.</summary>
    public int BloomFilterLength;

    /// <summary>The chunk's <c>SizeStatistics</c>.</summary>
    public ByteRange SizeStatistics;

    /// <summary>The <c>GeospatialStatistics</c> of a GEOMETRY or GEOGRAPHY chunk, field 17, where it has them.</summary>
    public ByteRange GeospatialStatistics;

    /// <summary>The offset index's offset, or -1.</summary>
    public long OffsetIndexOffset;

    /// <summary>The bytes of the offset index.</summary>
    public int OffsetIndexLength;

    /// <summary>The column index's offset, or -1.</summary>
    public long ColumnIndexOffset;

    /// <summary>The bytes of the column index.</summary>
    public int ColumnIndexLength;

    /// <summary>Whether the chunk names a file of its own, which the standard does not ask a reader to follow.</summary>
    public bool HasFilePath;

    /// <summary>Whether the chunk is encrypted.</summary>
    public readonly bool IsEncrypted => Crypto != ChunkCrypto.None;

    /// <summary>
    /// Whether the metadata places a dictionary page, ahead of the data pages. Some writers give an offset of 0, where the file's
    /// magic lies, to a chunk that has none.
    /// </summary>
    public readonly bool HasDictionaryPage => DictionaryPageOffset > 0 && DictionaryPageOffset < DataPageOffset;

    /// <summary>Where the chunk's first page starts in the file: its dictionary's, or its first data page.</summary>
    public readonly long Start => HasDictionaryPage ? DictionaryPageOffset : DataPageOffset;

    /// <summary>Reads a <c>ColumnChunk</c> whose struct starts at <paramref name="origin"/> in the footer.</summary>
    public static ColumnChunkMetadata Read(ReadOnlyMemory<byte> source, int origin)
    {
        ThriftCompactReader reader = new(source.Span.Slice(origin));
        ColumnChunkMetadata chunk = Empty(source);
        bool hasMetadata = false;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case Ids.ColumnChunk.FilePath:
                    chunk.HasFilePath = reader.ReadBinary(type).Length > 0;
                    break;
                case Ids.ColumnChunk.MetaData:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadColumnMetaData(ref reader, ref chunk, origin);
                    hasMetadata = true;
                    break;
                case Ids.ColumnChunk.OffsetIndexOffset when type == ThriftType.I64:
                    chunk.OffsetIndexOffset = reader.ReadI64();
                    break;
                case Ids.ColumnChunk.OffsetIndexLength when type == ThriftType.I32:
                    chunk.OffsetIndexLength = reader.ReadI32();
                    break;
                case Ids.ColumnChunk.ColumnIndexOffset when type == ThriftType.I64:
                    chunk.ColumnIndexOffset = reader.ReadI64();
                    break;
                case Ids.ColumnChunk.ColumnIndexLength when type == ThriftType.I32:
                    chunk.ColumnIndexLength = reader.ReadI32();
                    break;
                case Ids.ColumnChunk.CryptoMetadata:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadCrypto(ref reader, ref chunk, origin);
                    break;
                case Ids.ColumnChunk.EncryptedColumnMetadata:
                    chunk.EncryptedMetadata = reader.ReadBinaryRange(type, origin);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        if (!hasMetadata && !chunk.EncryptedMetadata.IsPresent)
        {
            ParquetThrow.Format("A column chunk carries no metadata.");
        }

        if (chunk.EncryptedMetadata.IsPresent && chunk.Crypto == ChunkCrypto.None)
        {
            ParquetThrow.Format("A column chunk's metadata is encrypted, and its crypto metadata does not say with what key.");
        }

        chunk.Hidden = !hasMetadata;
        return chunk;
    }

    /// <summary>A chunk of which nothing is known: every field the standard lets a writer leave out is absent.</summary>
    private static ColumnChunkMetadata Empty(ReadOnlyMemory<byte> source) => new()
    {
        Source = source,
        KeyMetadata = ByteRange.None,
        EncryptedMetadata = ByteRange.None,
        DictionaryPageOffset = -1,
        BloomFilterOffset = -1,
        BloomFilterLength = -1,
        OffsetIndexOffset = -1,
        ColumnIndexOffset = -1,
        SizeStatistics = ByteRange.None,
        GeospatialStatistics = ByteRange.None,
        PathInSchema = ByteRange.None,
    };

    /// <summary>
    /// This chunk with the <c>ColumnMetaData</c> that <paramref name="plaintext"/> holds, its encrypted metadata decrypted, the
    /// ranges of it pointing there. What the footer said of it in plaintext, a copy for readers older than encryption, gives
    /// way whole; what lies beside the metadata, its key and its indexes' places, is the footer's still.
    /// </summary>
    internal readonly ColumnChunkMetadata Decrypted(ReadOnlyMemory<byte> plaintext)
    {
        ThriftCompactReader reader = new(plaintext.Span);
        ColumnChunkMetadata chunk = Empty(plaintext);
        chunk.Crypto = Crypto;
        chunk.KeyMetadata = KeyMetadata;
        chunk.EncryptedMetadata = EncryptedMetadata;
        chunk.HasFilePath = HasFilePath;
        chunk.OffsetIndexOffset = OffsetIndexOffset;
        chunk.OffsetIndexLength = OffsetIndexLength;
        chunk.ColumnIndexOffset = ColumnIndexOffset;
        chunk.ColumnIndexLength = ColumnIndexLength;
        ReadColumnMetaData(ref reader, ref chunk, 0);
        return chunk;
    }

    /// <summary>Reads a <c>ColumnCryptoMetaData</c> union: the footer's key, or a column's with the metadata that names it.</summary>
    private static void ReadCrypto(ref ThriftCompactReader reader, ref ColumnChunkMetadata chunk, int origin)
    {
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case Ids.ColumnCryptoMetaData.EncryptionWithFooterKey when type == ThriftType.Struct:
                    chunk.Crypto = ChunkCrypto.FooterKey;
                    reader.Skip(type);
                    break;
                case Ids.ColumnCryptoMetaData.EncryptionWithColumnKey when type == ThriftType.Struct:
                    chunk.Crypto = ChunkCrypto.ColumnKey;
                    short inner = reader.EnterStruct();
                    while (reader.ReadFieldHeader(out ThriftType memberType, out short member))
                    {
                        if (member == Ids.EncryptionWithColumnKey.KeyMetadata)
                        {
                            chunk.KeyMetadata = reader.ReadBinaryRange(memberType, origin);
                        }
                        else
                        {
                            reader.Skip(memberType);
                        }
                    }

                    reader.ExitStruct(inner);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        if (chunk.Crypto == ChunkCrypto.None)
        {
            ParquetThrow.Unsupported("crypto_metadata", ParquetComponentKind.Encryption,
                "A column chunk is encrypted by a means the standard does not define.");
        }
    }

    private static void ReadColumnMetaData(ref ThriftCompactReader reader, ref ColumnChunkMetadata chunk, int origin)
    {
        const uint Required = (1u << Ids.ColumnMetaData.Type) | (1u << Ids.ColumnMetaData.Encodings) | (1u << Ids.ColumnMetaData.PathInSchema) | (1u << Ids.ColumnMetaData.Codec)
            | (1u << Ids.ColumnMetaData.NumValues) | (1u << Ids.ColumnMetaData.TotalUncompressedSize) | (1u << Ids.ColumnMetaData.TotalCompressedSize) | (1u << Ids.ColumnMetaData.DataPageOffset);
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.ColumnMetaData.Type:
                    chunk.Type = (PhysicalType)reader.ReadI32(type);
                    break;
                case Ids.ColumnMetaData.Encodings:
                    ReadEncodings(ref reader, type, ref chunk);
                    break;
                case Ids.ColumnMetaData.PathInSchema:
                    int start = reader.Position;
                    chunk.PathLength = reader.ReadListHeader(type, ThriftType.Binary);
                    for (int i = 0; i < chunk.PathLength; i++)
                    {
                        reader.ReadBinary();
                    }

                    chunk.PathInSchema = new ByteRange(origin + start, reader.Position - start);
                    break;
                case Ids.ColumnMetaData.Codec:
                    chunk.Codec = (CompressionCodec)reader.ReadI32(type);
                    break;
                case Ids.ColumnMetaData.NumValues:
                    chunk.ValueCount = reader.ReadI64(type);
                    break;
                case Ids.ColumnMetaData.TotalUncompressedSize:
                    chunk.TotalUncompressedSize = reader.ReadI64(type);
                    break;
                case Ids.ColumnMetaData.TotalCompressedSize:
                    chunk.TotalCompressedSize = reader.ReadI64(type);
                    break;
                case Ids.ColumnMetaData.DataPageOffset:
                    chunk.DataPageOffset = reader.ReadI64(type);
                    break;
                case Ids.ColumnMetaData.DictionaryPageOffset:
                    chunk.DictionaryPageOffset = reader.ReadI64(type);
                    break;
                case Ids.ColumnMetaData.Statistics when type == ThriftType.Struct:
                    chunk.Statistics = ColumnStatistics.Read(ref reader, origin);
                    break;
                case Ids.ColumnMetaData.EncodingStats when type == ThriftType.List:
                    ReadEncodingStats(ref reader, type, ref chunk);
                    break;
                case Ids.ColumnMetaData.BloomFilterOffset when type == ThriftType.I64:
                    chunk.BloomFilterOffset = reader.ReadI64();
                    break;
                case Ids.ColumnMetaData.BloomFilterLength when type == ThriftType.I32:
                    chunk.BloomFilterLength = reader.ReadI32();
                    break;
                case Ids.ColumnMetaData.SizeStatistics when type == ThriftType.Struct:
                    chunk.SizeStatistics = reader.SkipRange(type, origin);
                    break;
                case Ids.ColumnMetaData.GeospatialStatistics when type == ThriftType.Struct:
                    chunk.GeospatialStatistics = reader.SkipRange(type, origin);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A column chunk's metadata lacks one of its required fields.");
        if (chunk.ValueCount < 0 || chunk.TotalCompressedSize < 0 || chunk.TotalUncompressedSize < 0 || chunk.DataPageOffset < 0)
        {
            ParquetThrow.Format("A column chunk's metadata declares a negative count, size or offset.");
        }
    }

    private static void ReadEncodings(ref ThriftCompactReader reader, ThriftType type, ref ColumnChunkMetadata chunk)
    {
        int count = reader.ReadListHeader(type, ThriftType.I32);
        for (int i = 0; i < count; i++)
        {
            int encoding = reader.ReadI32();
            if ((uint)encoding < 32)
            {
                chunk.Encodings |= 1u << encoding;
            }
            else
            {
                chunk.HasUnknownEncoding = true;
            }
        }
    }

    private static void ReadEncodingStats(ref ThriftCompactReader reader, ThriftType list, ref ColumnChunkMetadata chunk)
    {
        int count = reader.ReadListHeader(list, ThriftType.Struct);
        bool allDictionary = true;
        for (int i = 0; i < count; i++)
        {
            PageEncodingStats stats = PageEncodingStats.Read(ref reader);
            allDictionary &= stats.Type is not (PageType.DataPage or PageType.DataPageV2) || stats.Count <= 0
                || stats.Encoding is ParquetEncoding.RleDictionary or ParquetEncoding.PlainDictionary;
        }

        chunk.HasEncodingStats = true;
        chunk.AllDataPagesDictionary = allDictionary;
    }
}
