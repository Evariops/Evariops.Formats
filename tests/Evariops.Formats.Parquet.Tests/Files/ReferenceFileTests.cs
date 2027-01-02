using System.IO.Hashing;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// The reference files of apache/parquet-testing, other writers' all: every page of every column decoded, and held to what
/// the files say of themselves, expected values beside them, twin columns in another encoding, checksums, statistics, indexes.
/// </summary>
public sealed class ReferenceFileTests
{
    /// <summary>What a file needs that no reader of pages has: the deprecated LZ4, whose framing the standard does not give.</summary>
    private static readonly string[] Unsupported =
    [
        "data/hadoop_lz4_compressed.parquet",
        "data/hadoop_lz4_compressed_larger.parquet",
        "data/non_hadoop_lz4_compressed.parquet",
    ];

    /// <summary>A column of more than 2 GiB, which these tests, whole pages in memory, do not read.</summary>
    private const string Huge = "data/large_string_map.brotli.parquet";

    public static TheoryData<string> Files => [.. ReferenceFiles.Names("data", ".parquet").Except([.. Unsupported, Huge])];

    public static TheoryData<string> Refused => [.. Unsupported];

    [Theory]
    [MemberData(nameof(Files))]
    public void EveryPageDecodesToTheValuesItsChunkDeclares(string name)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        Assert.NotEmpty(file.Leaves);
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            RowGroupEntry entry = file.Footer.RowGroups[group];
            Assert.Equal(file.Leaves.Length, entry.ColumnCount);
            for (int column = 0; column < file.Leaves.Length; column++)
            {
                ColumnChunkMetadata chunk = file.Chunks.Chunk(group, column);
                Assert.Equal(file.Leaves[column].Type, chunk.Type);
                ColumnEntries entries = new();
                file.Read(group, column, entries);
                Assert.Equal(chunk.ValueCount, entries.Values.Count);
                Assert.Equal(entry.RowCount, file.Leaves[column].MaxRepetition == 0 ? entries.Values.Count : entries.Repetition.Count(level => level == 0));

                // In a list, writers count an empty one as a null or not: the standard left it open.
                if (chunk.Statistics.HasNullCount && file.Leaves[column].MaxRepetition == 0)
                {
                    Assert.Equal(chunk.Statistics.NullCount, entries.Values.Count(value => value is null));
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void AFileOfACodecTheStandardGivesNoFormatForStillHasItsFooterAndPages(string name)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        Assert.Equal(CompressionCodec.Lz4, file.Chunks.Chunk(0, 0).Codec);
        Assert.NotEmpty(file.Pages(0, 0));
        Assert.Throws<ParquetUnsupportedException>(() => file.Column(0));
    }

    /// <summary>DELTA_BINARY_PACKED of every width, DELTA_LENGTH_BYTE_ARRAY and DELTA_BYTE_ARRAY, against the values beside the files.</summary>
    [Theory]
    [InlineData("delta_binary_packed", ParquetEncoding.DeltaBinaryPacked)]
    [InlineData("delta_byte_array", ParquetEncoding.DeltaByteArray)]
    [InlineData("delta_encoding_required_column", ParquetEncoding.DeltaBinaryPacked)]
    [InlineData("delta_encoding_optional_column", ParquetEncoding.DeltaBinaryPacked)]
    public void DeltaFilesHoldTheirExpectedValues(string name, ParquetEncoding encoding)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read($"data/{name}.parquet"));
        Assert.Contains(file.Pages(0, 0), page => page.Header.Encoding == encoding);
        string[][] expected = [.. File.ReadLines(Path.Combine(ReferenceFiles.Root, $"data/{name}_expect.csv")).Skip(1).Select(Cells)];
        for (int column = 0; column < file.Leaves.Length; column++)
        {
            PhysicalType type = file.Leaves[column].Type;
            Assert.Equal(expected.Select(row => row[column]), file.Column(column).Values.Select(value => WholeFile.Text(type, value)));
        }

        // Quoted cells may hold a comma, none a quote.
        static string[] Cells(string line)
        {
            List<string> cells = [];
            bool quoted = false;
            int start = 0;
            for (int i = 0; i <= line.Length; i++)
            {
                if (i == line.Length || (line[i] == ',' && !quoted))
                {
                    cells.Add(line[start..i].Trim('"'));
                    start = i + 1;
                }
                else if (line[i] == '"')
                {
                    quoted = !quoted;
                }
            }

            return [.. cells];
        }
    }

    /// <summary>Seven pairs of columns, each PLAIN and BYTE_STREAM_SPLIT: widths of 2, 4, 5 and 8 bytes.</summary>
    [Fact]
    public void ByteStreamSplitColumnsEqualTheirPlainTwins()
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/byte_stream_split_extended.gzip.parquet"));
        Assert.Equal(14, file.Leaves.Length);
        for (int column = 0; column < file.Leaves.Length; column += 2)
        {
            Assert.EndsWith("_byte_stream_split", file.Leaves[column + 1].Name, StringComparison.Ordinal);
            Assert.Contains(file.Pages(0, column + 1), page => page.Header.Encoding == ParquetEncoding.ByteStreamSplit);
            Assert.Equal(file.Column(column).Values, file.Column(column + 1).Values);
        }
    }

    /// <summary>The same rows written by one writer with a dictionary and without, in pages of a few hundred rows.</summary>
    [Fact]
    public void ADictionaryHoldsTheValuesAPlainFileDoes()
    {
        WholeFile coded = WholeFile.Open(ReferenceFiles.Read("data/alltypes_tiny_pages.parquet"));
        WholeFile plain = WholeFile.Open(ReferenceFiles.Read("data/alltypes_tiny_pages_plain.parquet"));
        Assert.Contains(Enumerable.Range(0, coded.Leaves.Length), column => coded.Pages(0, column).First().Header.Type == PageType.DictionaryPage);
        Assert.DoesNotContain(Enumerable.Range(0, plain.Leaves.Length), column => plain.Pages(0, column).First().Header.Type == PageType.DictionaryPage);
        Assert.Equal(coded.Leaves.Select(l => l.Name), plain.Leaves.Select(l => l.Name));
        for (int column = 0; column < coded.Leaves.Length; column++)
        {
            Assert.Equal(coded.Column(column).Values, plain.Column(column).Values);
        }
    }

    /// <summary>A page's checksum is the CRC-32 of its bytes as they lie, which two of the files get wrong on purpose.</summary>
    [Theory]
    [InlineData("data/datapage_v1-uncompressed-checksum.parquet", 0)]
    [InlineData("data/datapage_v1-snappy-compressed-checksum.parquet", 0)]
    [InlineData("data/plain-dict-uncompressed-checksum.parquet", 0)]
    [InlineData("data/rle-dict-snappy-checksum.parquet", 0)]
    [InlineData("data/datapage_v1-corrupt-checksum.parquet", 2)]
    [InlineData("data/rle-dict-uncompressed-corrupt-checksum.parquet", 2)]
    public void ChecksumsAreThoseOfThePagesBytes(string name, int wrong)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        Page[] pages = [.. Enumerable.Range(0, file.Leaves.Length).SelectMany(column => file.Pages(0, column)).Where(page => page.Header.HasCrc)];
        Assert.NotEmpty(pages);
        Assert.Equal(wrong, pages.Count(page => Crc32.HashToUInt32(page.Body.Span) != (uint)page.Header.Crc));
    }

    /// <summary>Files whose column index says every page is null, and whose pages hold values: written by a test that gave its pages no statistics.</summary>
    private const string FalseNullPages = "data/datapage_v1-";

    public static TheoryData<string> Indexed => [.. ReferenceFiles.Names("data", ".parquet").Where(name =>
        name != Huge && !Unsupported.Contains(name) && !name.StartsWith(FalseNullPages, StringComparison.Ordinal) && WholeFile.Open(ReferenceFiles.Read(name)) is { } file && file.Footer.RowGroups.Length > 0 && file.Chunks.Chunk(0, 0).OffsetIndexOffset >= 0)];

    /// <summary>
    /// The page index read: each page where the offset index says, its first row where its pages before end, its nulls and its
    /// null page as the column index counts them.
    /// </summary>
    [Theory]
    [MemberData(nameof(Indexed))]
    public void ThePageIndexDescribesThePages(string name)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            for (int column = 0; column < file.Leaves.Length; column++)
            {
                ColumnChunkMetadata chunk = file.Chunks.Chunk(group, column);
                if (chunk.OffsetIndexOffset < 0)
                {
                    continue;
                }

                PageLocation[] locations = OffsetIndex.Read(file.Bytes.Span.Slice((int)chunk.OffsetIndexOffset, chunk.OffsetIndexLength), file.Footer.RowGroups[group].RowCount);
                Page[] pages = [.. file.Pages(group, column).Where(page => page.Header.IsDataPage)];
                Assert.Equal(pages.Select(page => (page.Offset, page.Size)), locations.Select(location => (location.Offset, location.Size)));
                if (chunk.ColumnIndexOffset < 0 || file.Leaves[column].MaxRepetition > 0)
                {
                    continue;
                }

                ColumnIndex index = ColumnIndex.Read(file.Bytes.Slice((int)chunk.ColumnIndexOffset, chunk.ColumnIndexLength), locations.Length);
                ColumnEntries entries = new();
                file.Read(group, column, entries);
                int row = 0;
                for (int page = 0; page < locations.Length; page++)
                {
                    Assert.Equal(row, locations[page].FirstRow);
                    byte[]?[] values = [.. entries.Values.Skip(row).Take(entries.Pages[page])];
                    Assert.Equal(values.All(value => value is null), index.NullPages[page]);
                    if (index.NullCounts is { } nulls)
                    {
                        Assert.Equal(values.Count(value => value is null), nulls[page]);
                    }

                    if (file.Leaves[column].Type == PhysicalType.Int32 && !index.NullPages[page] && file.Footer.Schema[column + 1].LogicalType.Kind == LogicalTypeKind.None)
                    {
                        int[] present = [.. values.OfType<byte[]>().Select(value => BitConverter.ToInt32(value))];
                        Assert.Equal((present.Min(), present.Max()), (BitConverter.ToInt32(index.Min(page)), BitConverter.ToInt32(index.Max(page))));
                    }

                    row += entries.Pages[page];
                }
            }
        }
    }

    /// <summary>A Bloom filter's header where the metadata places it, its bitset the length the metadata adds up to.</summary>
    [Theory]
    [InlineData("data/data_index_bloom_encoding_stats.parquet", false)]
    [InlineData("data/data_index_bloom_encoding_with_length.parquet", true)]
    public void ABloomFiltersHeaderIsRead(string name, bool length)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        ColumnChunkMetadata chunk = file.Chunks.Chunk(0, 0);
        Assert.True(chunk.BloomFilterOffset > 0);
        Assert.True(BloomFilterHeader.TryRead(file.Bytes.Span[(int)chunk.BloomFilterOffset..], out int header, out int bits));
        Assert.Equal(0, bits % 32);
        if (length)
        {
            Assert.Equal(chunk.BloomFilterLength, header + bits);
        }
    }

    [Fact]
    public void SortingColumnsAndKeyValuesAreRead()
    {
        ParquetFooter sorted = WholeFile.Open(ReferenceFiles.Read("data/sort_columns.parquet")).Footer;
        Assert.All(Enumerable.Range(0, sorted.RowGroups.Length), group => Assert.Equal([new SortingColumn(0, true, true), new SortingColumn(1, false, false)], sorted.SortingColumns(group)));
        ParquetFooter crs = WholeFile.Open(ReferenceFiles.Read("data/geospatial/crs-projjson.parquet")).Footer;
        Assert.StartsWith("{", crs.Value("projjson_epsg_5070"), StringComparison.Ordinal);
        Assert.Null(crs.Value("no such key"));
    }

    /// <summary>The boxes and types other writers gave their chunks are those of the values in them.</summary>
    [Fact]
    public void GeospatialStatisticsAreThoseOfTheValues()
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/geospatial/geospatial.parquet"));
        int column = file.Ordinal("geometry") is >= 0 and int named ? named : file.Leaves.Length - 1;
        int compared = 0;
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            ByteRange range = file.Chunks.Chunk(group, column).GeospatialStatistics;
            if (!range.IsPresent)
            {
                continue;
            }

            GeospatialStatistics declared = GeospatialStatistics.Read(range.Of(file.Footer.Bytes));
            ColumnEntries entries = new();
            file.Read(group, column, entries);
            WkbBounds bounds = new();
            foreach (byte[] value in entries.Values.OfType<byte[]>())
            {
                bounds.Add(value);
            }

            GeospatialStatistics gathered = bounds.Close(geography: false)!;
            Assert.Equal(declared.Types!.Order(), gathered.Types!.Order());
            if (declared.HasBox)
            {
                Assert.Equal((declared.XMin, declared.XMax, declared.YMin, declared.YMax), (gathered.XMin, gathered.XMax, gathered.YMin, gathered.YMax));
                Assert.Equal((declared.HasZ, declared.HasM), (gathered.HasZ, gathered.HasM));
            }

            compared++;
        }

        Assert.True(compared > 0);
    }

    public static TheoryData<string> Malformed => [.. ReferenceFiles.Names("bad_data", ".parquet")];

    /// <summary>Files broken on purpose, by what once crashed a reader: read, or refused as a format, and nothing else.</summary>
    [Theory]
    [MemberData(nameof(Malformed))]
    public void AMalformedFileIsReadOrRefused(string name) =>
        Refusals.ReadOrRefused<ParquetException>(() => ReadWhole(ReferenceFiles.Read(name)));

    /// <summary>Those whose defect lies in what this library reads, and not in values or rows across columns.</summary>
    [Theory]
    [InlineData("bad_data/ARROW-RS-GH-6229-DICTHEADER.parquet")]
    [InlineData("bad_data/ARROW-RS-GH-6229-LEVELS.parquet")]
    [InlineData("bad_data/ARROW-GH-41321.parquet")]
    public void AFileWhoseLevelsOrHeadersAreBrokenIsRefused(string name) =>
        Assert.ThrowsAny<ParquetException>(() => ReadWhole(ReferenceFiles.Read(name)));

    /// <summary>
    /// Mutations that keep a file's structure and move one of its counts, sizes or offsets to an edge, among others: what comes
    /// out is the values or a refusal, whatever the encoding, the codec or the page's version.
    /// </summary>
    [Theory]
    [InlineData("data/alltypes_dictionary.parquet")]
    [InlineData("data/alltypes_plain.snappy.parquet")]
    [InlineData("data/byte_stream_split_extended.gzip.parquet")]
    [InlineData("data/datapage_v2.snappy.parquet")]
    [InlineData("data/delta_length_byte_array.parquet")]
    [InlineData("data/delta_encoding_optional_column.parquet")]
    [InlineData("data/fixed_length_byte_array.parquet")]
    [InlineData("data/geospatial/geospatial-with-nan.parquet")]
    [InlineData("data/nested_maps.snappy.parquet")]
    [InlineData("data/nonnullable.impala.parquet")]
    [InlineData("data/rle_boolean_encoding.parquet")]
    public void AMutatedFileIsReadOrRefused(string name)
    {
        byte[] original = ReferenceFiles.Read(name);
        Random random = new(name.Length);
        for (int trial = 0; trial < 400; trial++)
        {
            (byte[] bytes, string what) = ParquetMutator.Apply(original, random, trial % ParquetMutator.Kinds);
            Exception? thrown = Record.Exception(() => ReadWhole(bytes));
            Assert.True(thrown is null or ParquetException, $"trial {trial}, {what}: {thrown}");
        }
    }

    /// <summary>A dictionary's offset of 0 is where the magic lies, and says there is none.</summary>
    [Fact]
    public void ADictionaryOffsetOfZeroPlacesNone()
    {
        ColumnChunkMetadata chunk = WholeFile.Open(ReferenceFiles.Read("data/dict-page-offset-zero.parquet")).Chunks.Chunk(0, 0);
        Assert.Equal(0, chunk.DictionaryPageOffset);
        Assert.False(chunk.HasDictionaryPage);
        Assert.Equal(chunk.DataPageOffset, chunk.Start);
    }

    private static void ReadWhole(byte[] bytes)
    {
        WholeFile file = WholeFile.Open(bytes);
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            for (int column = 0; column < Math.Min(file.Leaves.Length, file.Footer.RowGroups[group].ColumnCount); column++)
            {
                file.Read(group, column, new ColumnEntries());
            }

            file.Footer.SortingColumns(group);
        }
    }
}
