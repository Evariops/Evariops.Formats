using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// A footer written beside how it is read: every reference file's, other writers' all, written again from what was read of it and
/// read back the same; and an encrypted file's, which never gives a protected column's statistics away.
/// </summary>
public sealed class FooterWriteTests
{
    [Theory]
    [MemberData(nameof(MetadataRoundTripTests.Files), MemberType = typeof(MetadataRoundTripTests))]
    public void AReferenceFilesFooterReadsBackAsItWasRead(string name)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        ChunkDirectory read = new(ParquetFooter.Read(Written(Footer(file))));
        Assert.Equal(Said(file.Chunks), Said(read));
        Assert.Equal(read.Footer.Bytes.Length, read.Footer.StructLength);
    }

    /// <summary>
    /// A file put together with this footer reads whole: the pages of a reference file, its footer written anew, each page's
    /// place unchanged.
    /// </summary>
    [Theory]
    [InlineData("data/alltypes_tiny_pages.parquet")]
    [InlineData("data/nested_maps.snappy.parquet")]
    [InlineData("data/byte_stream_split_extended.gzip.parquet")]
    public void AFileOfAWrittenFooterReadsItsColumns(string name)
    {
        byte[] bytes = ReferenceFiles.Read(name);
        WholeFile file = WholeFile.Open(bytes);
        byte[] footer = Written(Footer(file));
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, footer.Length);
        WholeFile rewritten = WholeFile.Open([.. bytes.AsSpan(0, bytes.Length - 8 - file.Footer.Bytes.Length), .. footer, .. length, .. "PAR1"u8]);
        for (int column = 0; column < file.Leaves.Length; column++)
        {
            Assert.Equal(file.Leaves[column].Name, rewritten.Leaves[column].Name);
            Assert.Equal(file.Column(column).Values, rewritten.Column(column).Values);
        }
    }

    /// <summary>
    /// An encrypted column under a plaintext footer: its statistics lie in its own module alone, and the copy beside it has none.
    /// Under an encrypted footer and a key of its own, the footer holds the module and nothing else of it.
    /// </summary>
    [Theory]
    [InlineData(ChunkCrypto.FooterKey, true)]
    [InlineData(ChunkCrypto.ColumnKey, true)]
    [InlineData(ChunkCrypto.ColumnKey, false)]
    public void AnEncryptedColumnsStatisticsAreNotInTheFooter(ChunkCrypto crypto, bool isFooterPlaintext)
    {
        WrittenChunk chunk = Secret(crypto);
        ArrayBufferWriter<byte> metadata = new();
        ThriftCompactWriter writer = new(metadata);
        chunk.WriteMetadata(ref writer);
        writer.Flush();
        Assert.True(metadata.WrittenSpan.IndexOf("secret"u8) >= 0);

        // The module stands for the encryption: what matters is where the plaintext goes.
        chunk.EncryptedMetadata = new byte[] { 1, 2, 3 };
        byte[] footer = Written(FooterOf(chunk, isFooterPlaintext));
        Assert.True(footer.AsSpan().IndexOf("secret"u8) < 0);

        ColumnChunkMetadata hidden = new ChunkDirectory(ParquetFooter.Read(footer)).Chunk(0, 0);
        Assert.Equal((crypto, !isFooterPlaintext, false), (hidden.Crypto, hidden.Hidden, hidden.Statistics.IsPresent));
        Assert.Equal(crypto == ChunkCrypto.ColumnKey ? "key" : "", Encoding.ASCII.GetString(hidden.KeyMetadata.Of(footer)));
        Assert.Equal([1, 2, 3], hidden.EncryptedMetadata.Of(footer).ToArray());
        ColumnChunkMetadata whole = new ChunkDirectory(ParquetFooter.Read(footer), new Given(metadata.WrittenMemory)).Chunk(0, 0);
        Assert.Equal("secret", Encoding.ASCII.GetString(whole.Statistics.MaxValue.Of(whole.Source.Span)));
    }

    /// <summary>A writer that forgets to encrypt a column's metadata is stopped, rather than leave its bounds for anyone to read.</summary>
    [Theory]
    [InlineData(ChunkCrypto.FooterKey, true)]
    [InlineData(ChunkCrypto.ColumnKey, true)]
    [InlineData(ChunkCrypto.ColumnKey, false)]
    public void AnEncryptedColumnWithoutItsModuleIsNotWritten(ChunkCrypto crypto, bool isFooterPlaintext) =>
        Assert.Throws<InvalidOperationException>(() => Written(FooterOf(Secret(crypto), isFooterPlaintext)));

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, "prefix", false)]
    [InlineData(false, null, true)]
    public void AFilesCryptoMetadataReadsBack(bool ctr, string? prefix, bool supply)
    {
        FileCrypto crypto = new() { Ctr = ctr, AadPrefix = prefix is null ? null : Encoding.ASCII.GetBytes(prefix), AadFileUnique = [7, 8], SupplyAadPrefix = supply, KeyMetadata = [1, 2] };
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        crypto.WriteFileCryptoMetaData(ref writer);
        writer.Flush();
        FileCrypto read = FileCrypto.ReadFileCryptoMetaData([.. output.WrittenSpan, 9, 9], out int length);
        Assert.Equal(output.WrittenCount, length);
        Assert.Equal((crypto.Ctr, crypto.SupplyAadPrefix), (read.Ctr, read.SupplyAadPrefix));
        Assert.Equal(crypto.AadPrefix, read.AadPrefix);
        Assert.Equal(crypto.AadFileUnique, read.AadFileUnique);
        Assert.Equal(crypto.KeyMetadata, read.KeyMetadata);
    }

    private sealed class Given(ReadOnlyMemory<byte> plaintext) : IChunkMetadataDecryptor
    {
        public ReadOnlyMemory<byte>? Decrypt(ParquetFooter footer, int rowGroup, int column, in ColumnChunkMetadata chunk) => plaintext;
    }

    private static WrittenChunk Secret(ChunkCrypto crypto) => new()
    {
        Path = ["a"],
        Type = PhysicalType.ByteArray,
        Codec = CompressionCodec.Uncompressed,
        Encodings = 1,
        ValueCount = 1,
        TotalUncompressedSize = 40,
        TotalCompressedSize = 40,
        DataPageOffset = 4,
        Statistics = new WrittenStatistics { NullCount = 0, Bounds = new WrittenBounds("secret"u8.ToArray(), "secret"u8.ToArray(), true, true) },
        Crypto = crypto,
        KeyMetadata = crypto == ChunkCrypto.ColumnKey ? "key"u8.ToArray() : [],
    };

    private static WrittenFooter FooterOf(WrittenChunk chunk, bool isFooterPlaintext) => new()
    {
        Schema = [new SchemaElement { Name = "root", ChildCount = 1, TypeLength = -1, ConvertedType = -1, Scale = -1, Precision = -1 }, new SchemaElement { Name = "a", HasType = true, Type = PhysicalType.ByteArray, ChildCount = -1, TypeLength = -1, ConvertedType = -1, Scale = -1, Precision = -1 }],
        RowGroups = [new WrittenRowGroup { Chunks = [chunk], RowCount = 1, Ordinal = 0 }],
        Algorithm = isFooterPlaintext ? new FileCrypto { AadFileUnique = [1] } : null,
    };

    private static byte[] Written(WrittenFooter footer)
    {
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        footer.Write(ref writer);
        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    /// <summary>What was read of a file's footer, to write: the deprecated bounds and an annotation this library does not know left out, as they are not written.</summary>
    private static WrittenFooter Footer(WholeFile file)
    {
        ParquetFooter footer = file.Footer;
        return new WrittenFooter
        {
            Version = footer.Version,
            Schema = footer.Schema,
            RowGroups = [.. Enumerable.Range(0, footer.RowGroups.Length).Select(group => new WrittenRowGroup
            {
                Chunks = [.. Enumerable.Range(0, footer.RowGroups[group].ColumnCount).Select(column => Chunk(file, group, column))],
                RowCount = footer.RowGroups[group].RowCount,
                Ordinal = group,
                SortingColumns = footer.SortingColumns(group),
            })],
            KeyValues = [.. footer.KeyValues.Select(pair => KeyValuePair.Create(Text(pair.Key)!, Text(pair.Value)))],
            CreatedBy = Text(footer.CreatedBy),
            ColumnOrders = footer.ColumnOrders,
        };

        string? Text(ByteRange range) => range.IsPresent ? Encoding.UTF8.GetString(range.Of(footer.Bytes)) : null;
    }

    private static WrittenChunk Chunk(WholeFile file, int group, int column)
    {
        ColumnChunkMetadata chunk = file.Chunks.Chunk(group, column);
        ReadOnlySpan<byte> bytes = chunk.Source.Span;
        ColumnStatistics statistics = chunk.Statistics;
        return new WrittenChunk
        {
            Path = file.Leaves[column].Path,
            Type = chunk.Type,
            Codec = chunk.Codec,
            Encodings = chunk.Encodings,
            ValueCount = chunk.ValueCount,
            TotalUncompressedSize = chunk.TotalUncompressedSize,
            TotalCompressedSize = chunk.TotalCompressedSize,
            DataPageOffset = chunk.DataPageOffset,
            DictionaryPageOffset = chunk.DictionaryPageOffset,
            Statistics = !statistics.IsPresent || !statistics.HasNullCount ? null : new WrittenStatistics
            {
                NullCount = statistics.NullCount,
                DistinctCount = statistics.HasDistinctCount ? statistics.DistinctCount : null,
                NanCount = statistics.HasNanCount ? statistics.NanCount : null,
                Bounds = statistics.MinValue.IsPresent && statistics.MaxValue.IsPresent
                    ? new WrittenBounds(statistics.MinValue.Of(bytes).ToArray(), statistics.MaxValue.Of(bytes).ToArray(), statistics.IsMinValueExact, statistics.IsMaxValueExact)
                    : null,
            },
            EncodingStats = chunk.HasEncodingStats ? [new PageEncodingStats(PageType.DataPageV2, chunk.AllDataPagesDictionary ? ParquetEncoding.RleDictionary : ParquetEncoding.Plain, 1)] : [],
            Geospatial = chunk.GeospatialStatistics.IsPresent ? GeospatialStatistics.Read(chunk.GeospatialStatistics.Of(bytes)) : null,
            BloomFilterOffset = chunk.BloomFilterOffset,
            BloomFilterLength = chunk.BloomFilterLength,
            OffsetIndexOffset = chunk.OffsetIndexOffset,
            OffsetIndexLength = chunk.OffsetIndexLength,
            ColumnIndexOffset = chunk.ColumnIndexOffset,
            ColumnIndexLength = chunk.ColumnIndexLength,
        };
    }

    /// <summary>A footer and its chunks as lines, so that a difference says where it is.</summary>
    private static List<string> Said(ChunkDirectory chunks)
    {
        ParquetFooter footer = chunks.Footer;
        List<string> lines =
        [
            $"version {footer.Version}, {footer.RowCount} rows, by {Encoding.UTF8.GetString(footer.CreatedBy.Of(footer.Bytes))}",
            $"orders {string.Join(", ", footer.ColumnOrders)}",
            .. footer.Schema.Select(e => $"{e.Name}: {(e.HasType ? e.Type : null)} {e.TypeLength} {(e.HasRepetition ? e.Repetition : null)} {e.ChildCount} {e.ConvertedType} {e.Scale} {e.Precision} {(e.HasFieldId ? e.FieldId : null)} {(e.LogicalType.Kind == LogicalTypeKind.Unrecognized ? LogicalTypeKind.None : e.LogicalType.Kind)}"),
        ];
        foreach ((ByteRange key, ByteRange value) in footer.KeyValues)
        {
            lines.Add($"{Encoding.UTF8.GetString(key.Of(footer.Bytes))} = {(value.IsPresent ? Encoding.UTF8.GetString(value.Of(footer.Bytes)) : "nothing")}");
        }

        for (int group = 0; group < footer.RowGroups.Length; group++)
        {
            lines.Add($"group {group}: {footer.RowGroups[group].RowCount} rows from {footer.RowGroups[group].FirstRow}, sorted by {string.Join(", ", footer.SortingColumns(group))}");
            for (int column = 0; column < footer.RowGroups[group].ColumnCount; column++)
            {
                ColumnChunkMetadata chunk = chunks.Chunk(group, column);
                ColumnStatistics s = chunk.Statistics;
                ReadOnlySpan<byte> bytes = chunk.Source.Span;
                string bounds = s.HasNullCount
                    ? $"{s.NullCount} nulls, {(s.HasDistinctCount ? s.DistinctCount : null)} distinct, {(s.HasNanCount ? s.NanCount : null)} NaN"
                        + (s.MinValue.IsPresent && s.MaxValue.IsPresent ? $", {Convert.ToHexString(s.MinValue.Of(bytes))} {s.IsMinValueExact} to {Convert.ToHexString(s.MaxValue.Of(bytes))} {s.IsMaxValueExact}" : "")
                    : "no statistics";
                lines.Add($"{chunk.Type} {chunk.Codec} 0x{chunk.Encodings:X} {chunk.ValueCount} {chunk.TotalUncompressedSize} {chunk.TotalCompressedSize} at {chunk.DataPageOffset}, {chunk.DictionaryPageOffset}, path of {chunk.PathLength}: {bounds}");
                lines.Add($"codes alone {chunk.HasEncodingStats} {chunk.AllDataPagesDictionary}, filter {chunk.BloomFilterOffset}, indexes {chunk.OffsetIndexOffset} {chunk.OffsetIndexLength} {chunk.ColumnIndexOffset} {chunk.ColumnIndexLength}");
                if (chunk.GeospatialStatistics.IsPresent)
                {
                    GeospatialStatistics box = GeospatialStatistics.Read(chunk.GeospatialStatistics.Of(bytes));
                    lines.Add($"{box.HasBox} {box.XMin} {box.XMax} {box.YMin} {box.YMax} {box.HasZ} {box.HasM}: {string.Join(", ", box.Types ?? [])}");
                }
            }
        }

        return lines;
    }
}
