using System;
using Evariops.Formats.Parquet.Thrift;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A range of the footer's bytes: where a structure, a binary or a list lies in it.</summary>
public readonly record struct ByteRange(int Start, int Length)
{
    /// <summary>The range of an absent field.</summary>
    public static readonly ByteRange None = new(-1, 0);

    /// <summary>Whether there is a field here at all.</summary>
    public bool IsPresent => Start >= 0;

    /// <summary>The bytes of the range in <paramref name="footer"/>; none when the field is absent.</summary>
    public ReadOnlySpan<byte> Of(ReadOnlySpan<byte> footer) => IsPresent ? footer.Slice(Start, Length) : default;
}

/// <summary>
/// A column chunk's <c>Statistics</c>, its bounds left as ranges of the footer's bytes: they are
/// plain-encoded values whose meaning depends on the column's type and order, read when a plan
/// needs them.
/// </summary>
public struct ColumnStatistics
{
    /// <summary>Whether there are statistics at all.</summary>
    public bool IsPresent;

    /// <summary>The deprecated maximum, whose order no writer agreed on for every type.</summary>
    public ByteRange LegacyMax;

    /// <summary>The deprecated minimum.</summary>
    public ByteRange LegacyMin;

    /// <summary>Whether the nulls are counted.</summary>
    public bool HasNullCount;

    /// <summary>The nulls, where <see cref="HasNullCount"/>.</summary>
    public long NullCount;

    /// <summary>Whether the distinct values are counted.</summary>
    public bool HasDistinctCount;

    /// <summary>The distinct values, where <see cref="HasDistinctCount"/>.</summary>
    public long DistinctCount;

    /// <summary>The upper bound, in PLAIN form.</summary>
    public ByteRange MaxValue;

    /// <summary>The lower bound, in PLAIN form.</summary>
    public ByteRange MinValue;

    /// <summary>Whether <see cref="MaxValue"/> is a value of the column, not only a bound.</summary>
    public bool IsMaxValueExact;

    /// <summary>Whether <see cref="MinValue"/> is a value of the column, not only a bound.</summary>
    public bool IsMinValueExact;

    /// <summary>Whether the NaN are counted.</summary>
    public bool HasNanCount;

    /// <summary>The NaN, where <see cref="HasNanCount"/>.</summary>
    public long NanCount;

    /// <summary>Reads a <c>Statistics</c> whose struct starts at <paramref name="origin"/> in the footer.</summary>
    public static ColumnStatistics Read(ref ThriftCompactReader reader, int origin)
    {
        ColumnStatistics statistics = default;
        statistics.IsPresent = true;
        statistics.LegacyMax = ByteRange.None;
        statistics.LegacyMin = ByteRange.None;
        statistics.MaxValue = ByteRange.None;
        statistics.MinValue = ByteRange.None;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case 1:
                    statistics.LegacyMax = ReadRange(ref reader, type, origin);
                    break;
                case 2:
                    statistics.LegacyMin = ReadRange(ref reader, type, origin);
                    break;
                case 3:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    statistics.NullCount = reader.ReadI64();
                    statistics.HasNullCount = statistics.NullCount >= 0;
                    break;
                case 4:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    statistics.DistinctCount = reader.ReadI64();
                    statistics.HasDistinctCount = statistics.DistinctCount >= 0;
                    break;
                case 5:
                    statistics.MaxValue = ReadRange(ref reader, type, origin);
                    break;
                case 6:
                    statistics.MinValue = ReadRange(ref reader, type, origin);
                    break;
                case 7:
                    statistics.IsMaxValueExact = ThriftCompactReader.BooleanField(type);
                    break;
                case 8:
                    statistics.IsMinValueExact = ThriftCompactReader.BooleanField(type);
                    break;
                case 9:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    statistics.NanCount = reader.ReadI64();
                    statistics.HasNanCount = statistics.NanCount >= 0;
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        return statistics;
    }

    private static ByteRange ReadRange(ref ThriftCompactReader reader, ThriftType type, int origin)
    {
        ThriftCompactReader.Expect(type, ThriftType.Binary);
        int length = reader.ReadBinary().Length;
        return new ByteRange(origin + reader.Position - length, length);
    }
}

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

    /// <summary>Whether the chunk's metadata is encrypted and was not decrypted: its key was not given.</summary>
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
                case 1 when type == ThriftType.Binary:
                    chunk.HasFilePath = reader.ReadBinary().Length > 0;
                    break;
                case 3:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadColumnMetaData(ref reader, ref chunk, origin);
                    hasMetadata = true;
                    break;
                case 4 when type == ThriftType.I64:
                    chunk.OffsetIndexOffset = reader.ReadI64();
                    break;
                case 5 when type == ThriftType.I32:
                    chunk.OffsetIndexLength = reader.ReadI32();
                    break;
                case 6 when type == ThriftType.I64:
                    chunk.ColumnIndexOffset = reader.ReadI64();
                    break;
                case 7 when type == ThriftType.I32:
                    chunk.ColumnIndexLength = reader.ReadI32();
                    break;
                case 8 when type == ThriftType.Struct:
                    ReadCrypto(ref reader, ref chunk, origin);
                    break;
                case 9 when type == ThriftType.Binary:
                    int length = reader.ReadBinary().Length;
                    chunk.EncryptedMetadata = new ByteRange(origin + reader.Position - length, length);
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
                case 1 when type == ThriftType.Struct:
                    chunk.Crypto = ChunkCrypto.FooterKey;
                    reader.Skip(type);
                    break;
                case 2 when type == ThriftType.Struct:
                    chunk.Crypto = ChunkCrypto.ColumnKey;
                    short inner = reader.EnterStruct();
                    while (reader.ReadFieldHeader(out ThriftType memberType, out short member))
                    {
                        if (member == 2 && memberType == ThriftType.Binary)
                        {
                            int length = reader.ReadBinary().Length;
                            chunk.KeyMetadata = new ByteRange(origin + reader.Position - length, length);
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
            throw new ParquetUnsupportedException("crypto_metadata", ParquetComponentKind.Encryption,
                "A column chunk is encrypted by a means the standard does not define.");
        }
    }

    private static void ReadColumnMetaData(ref ThriftCompactReader reader, ref ColumnChunkMetadata chunk, int origin)
    {
        int found = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case 1:
                    ThriftCompactReader.Expect(type, ThriftType.I32);
                    chunk.Type = (PhysicalType)reader.ReadI32();
                    found |= 1;
                    break;
                case 2:
                    ThriftCompactReader.Expect(type, ThriftType.List);
                    ReadEncodings(ref reader, ref chunk);
                    found |= 2;
                    break;
                case 3:
                    ThriftCompactReader.Expect(type, ThriftType.List);
                    int start = reader.Position;
                    int count = reader.ReadListHeader(out ThriftType element);
                    ThriftCompactReader.Expect(element, ThriftType.Binary);
                    for (int i = 0; i < count; i++)
                    {
                        reader.ReadBinary();
                    }

                    chunk.PathInSchema = new ByteRange(origin + start, reader.Position - start);
                    chunk.PathLength = count;
                    found |= 4;
                    break;
                case 4:
                    ThriftCompactReader.Expect(type, ThriftType.I32);
                    chunk.Codec = (CompressionCodec)reader.ReadI32();
                    found |= 8;
                    break;
                case 5:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    chunk.ValueCount = reader.ReadI64();
                    found |= 16;
                    break;
                case 6:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    chunk.TotalUncompressedSize = reader.ReadI64();
                    found |= 32;
                    break;
                case 7:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    chunk.TotalCompressedSize = reader.ReadI64();
                    found |= 64;
                    break;
                case 9:
                    ThriftCompactReader.Expect(type, ThriftType.I64);
                    chunk.DataPageOffset = reader.ReadI64();
                    found |= 128;
                    break;
                case 11 when type == ThriftType.I64:
                    chunk.DictionaryPageOffset = reader.ReadI64();
                    break;
                case 12 when type == ThriftType.Struct:
                    chunk.Statistics = ColumnStatistics.Read(ref reader, origin);
                    break;
                case 13 when type == ThriftType.List:
                    ReadEncodingStats(ref reader, ref chunk);
                    break;
                case 14 when type == ThriftType.I64:
                    chunk.BloomFilterOffset = reader.ReadI64();
                    break;
                case 15 when type == ThriftType.I32:
                    chunk.BloomFilterLength = reader.ReadI32();
                    break;
                case 16 when type == ThriftType.Struct:
                    int sizeStart = reader.Position;
                    reader.Skip(type);
                    chunk.SizeStatistics = new ByteRange(origin + sizeStart, reader.Position - sizeStart);
                    break;
                case 17 when type == ThriftType.Struct:
                    int geospatialStart = reader.Position;
                    reader.Skip(type);
                    chunk.GeospatialStatistics = new ByteRange(origin + geospatialStart, reader.Position - geospatialStart);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        if (found != 255)
        {
            ParquetThrow.Format("A column chunk's metadata lacks one of its required fields.");
        }

        if (chunk.ValueCount < 0 || chunk.TotalCompressedSize < 0 || chunk.TotalUncompressedSize < 0 || chunk.DataPageOffset < 0)
        {
            ParquetThrow.Format("A column chunk's metadata declares a negative count, size or offset.");
        }
    }

    private static void ReadEncodings(ref ThriftCompactReader reader, ref ColumnChunkMetadata chunk)
    {
        int count = reader.ReadListHeader(out ThriftType element);
        ThriftCompactReader.Expect(element, ThriftType.I32);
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

    private static void ReadEncodingStats(ref ThriftCompactReader reader, ref ColumnChunkMetadata chunk)
    {
        int count = reader.ReadListHeader(out ThriftType element);
        ThriftCompactReader.Expect(element, ThriftType.Struct);
        bool allDictionary = true;
        for (int i = 0; i < count; i++)
        {
            int pageType = -1, encoding = -1, pages = 0;
            short saved = reader.EnterStruct();
            while (reader.ReadFieldHeader(out ThriftType type, out short id))
            {
                switch (id)
                {
                    case 1:
                        ThriftCompactReader.Expect(type, ThriftType.I32);
                        pageType = reader.ReadI32();
                        break;
                    case 2:
                        ThriftCompactReader.Expect(type, ThriftType.I32);
                        encoding = reader.ReadI32();
                        break;
                    case 3:
                        ThriftCompactReader.Expect(type, ThriftType.I32);
                        pages = reader.ReadI32();
                        break;
                    default:
                        reader.Skip(type);
                        break;
                }
            }

            reader.ExitStruct(saved);
            bool dataPage = pageType is (int)PageType.DataPage or (int)PageType.DataPageV2;
            if (dataPage && pages > 0 && encoding is not ((int)ParquetEncoding.RleDictionary or (int)ParquetEncoding.PlainDictionary))
            {
                allDictionary = false;
            }
        }

        chunk.HasEncodingStats = true;
        chunk.AllDataPagesDictionary = allDictionary;
    }
}
