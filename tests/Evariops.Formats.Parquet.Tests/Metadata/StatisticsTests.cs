using System.Text;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>What chunks say of their values, as other writers wrote it, held to what the files document or to the values themselves.</summary>
public sealed class StatisticsTests
{
    /// <summary>The bounds and their exactness the files' README gives.</summary>
    [Theory]
    [InlineData("utf8_full_truncation", "Al", false, "Kf", false)]
    [InlineData("binary_full_truncation", "Al", false, "Kf", false)]
    [InlineData("utf8_partial_truncation", "Al", false, "\U0001F680Kevin Bacon", true)]
    [InlineData("utf8_no_truncation", "Al", true, "Ke", true)]
    [InlineData("binary_no_truncation", "Al", true, "Ke", true)]
    public void TruncatedBoundsSayTheyAre(string column, string min, bool minExact, string max, bool maxExact)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/binary_truncated_min_max.parquet"));
        ColumnStatistics statistics = file.Chunks.Chunk(0, file.Ordinal(column)).Statistics;
        Assert.True(statistics.IsPresent);
        ReadOnlySpan<byte> footer = file.Footer.Bytes;
        Assert.Equal((min, minExact), (Encoding.UTF8.GetString(statistics.MinValue.Of(footer)), statistics.IsMinValueExact));
        Assert.Equal((max, maxExact), (Encoding.UTF8.GetString(statistics.MaxValue.Of(footer)), statistics.IsMaxValueExact));
    }

    /// <summary>Row groups without a NaN, with some, and of NaN alone, in both orders a float column may declare.</summary>
    [Fact]
    public void NansAreCountedAsTheValuesHoldThem()
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/floating_orders_nan_count.parquet"));
        Assert.Equal(file.Leaves.Length, file.Footer.ColumnOrders.Length);
        Assert.Contains(ColumnOrderKind.Ieee754TotalOrder, file.Footer.ColumnOrders);
        Assert.Contains(ColumnOrderKind.TypeDefined, file.Footer.ColumnOrders);
        HashSet<bool> some = [];
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            for (int column = 0; column < file.Leaves.Length; column++)
            {
                ColumnStatistics statistics = file.Chunks.Chunk(group, column).Statistics;
                ColumnEntries entries = new();
                file.Read(group, column, entries);
                long nans = entries.Values.OfType<byte[]>().Count(value => file.Leaves[column].Type switch
                {
                    PhysicalType.Float => float.IsNaN(BitConverter.ToSingle(value)),
                    PhysicalType.Double => double.IsNaN(BitConverter.ToDouble(value)),
                    _ => Half.IsNaN(BitConverter.ToHalf(value)),
                });
                Assert.True(statistics.HasNanCount);
                Assert.Equal(nans, statistics.NanCount);
                some.Add(nans > 0);
            }
        }

        Assert.Equal(2, some.Count);
    }

    /// <summary>
    /// Every reference file's counts are its values': the distinct ones where given, the bounds of its integers in the field of
    /// this format or in the deprecated ones, the encodings its chunks list those its pages use.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferenceFileTests.Files), MemberType = typeof(ReferenceFileTests))]
    public void AChunksMetadataIsTrueToItsPages(string name)
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read(name));
        for (int group = 0; group < file.Footer.RowGroups.Length; group++)
        {
            for (int column = 0; column < file.Leaves.Length; column++)
            {
                ColumnChunkMetadata chunk = file.Chunks.Chunk(group, column);
                Assert.False(chunk.HasFilePath);
                Assert.Equal(file.Leaves[column].Path.Length, chunk.PathLength);
                ThriftCompactReader path = new(chunk.PathInSchema.Of(chunk.Source.Span));
                Assert.Equal(chunk.PathLength, path.ReadListHeader(out ThriftType element));
                Assert.Equal(ThriftType.Binary, element);
                foreach (string part in file.Leaves[column].Path)
                {
                    Assert.Equal(part, Encoding.UTF8.GetString(path.ReadBinary()));
                }

                Page[] data = [.. file.Pages(group, column).Where(page => page.Header.IsDataPage)];
                foreach (Page page in chunk.Encodings == 0 ? [] : data)
                {
                    Assert.True((chunk.Encodings & (1u << (int)page.Header.Encoding)) != 0, $"{page.Header.Encoding} is not among the chunk's encodings");
                }

                if (chunk.HasEncodingStats && data.Length > 0)
                {
                    Assert.Equal(data.All(page => page.Header.Encoding is ParquetEncoding.PlainDictionary or ParquetEncoding.RleDictionary), chunk.AllDataPagesDictionary);
                }

                ColumnStatistics statistics = chunk.Statistics;
                bool plain = file.Leaves[column].Type == PhysicalType.Int64 && statistics.IsPresent && file.Leaves[column].Path.Length == 1
                    && file.Footer.Schema.Single(e => e.HasType && e.Name == file.Leaves[column].Name).LogicalType.Kind == LogicalTypeKind.None;
                ByteRange min = statistics.MinValue.IsPresent ? statistics.MinValue : statistics.LegacyMin;
                ByteRange max = statistics.MaxValue.IsPresent ? statistics.MaxValue : statistics.LegacyMax;
                if (plain && min.Length == 8 && max.Length == 8)
                {
                    ColumnEntries entries = new();
                    file.Read(group, column, entries);
                    long[] values = [.. entries.Values.OfType<byte[]>().Select(value => BitConverter.ToInt64(value))];
                    Assert.Equal((values.Min(), values.Max()), (BitConverter.ToInt64(min.Of(file.Footer.Bytes)), BitConverter.ToInt64(max.Of(file.Footer.Bytes))));
                    if (statistics.HasDistinctCount)
                    {
                        Assert.Equal(values.Distinct().Count(), statistics.DistinctCount);
                    }
                }
            }
        }
    }

    /// <summary>A chunk's size statistics written and found again: its bytes' total and its levels' histograms, its pages' added up.</summary>
    [Fact]
    public void AChunksSizesAreItsPagesAddedUp()
    {
        ChunkSizes sizes = new([10, 0, 32], [3, 1, 4, 1], 2, [1, 2, 3, 4, 5, 6], 3);
        Assert.Equal((2, 3), (sizes.RepetitionLevels, sizes.DefinitionLevels));
        System.Buffers.ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        short saved = writer.BeginStruct();
        sizes.WriteChunk(ref writer);
        writer.EndStruct(saved);
        writer.Flush();

        ThriftCompactReader reader = new(output.WrittenSpan);
        reader.EnterStruct();
        Assert.True(reader.ReadFieldHeader(out ThriftType type, out short id));
        Assert.Equal((ThriftType.Struct, (short)16), (type, id));
        reader.EnterStruct();
        Assert.True(reader.ReadFieldHeader(out type, out id));
        Assert.Equal((ThriftType.I64, (short)1, 42L), (type, id, reader.ReadI64()));
        Assert.Equal([7L, 2L], List(ref reader, 2));
        Assert.Equal([5L, 7L, 9L], List(ref reader, 3));

        static long[] List(ref ThriftCompactReader reader, short field)
        {
            Assert.True(reader.ReadFieldHeader(out ThriftType type, out short id));
            Assert.Equal((ThriftType.List, field), (type, id));
            long[] values = new long[reader.ReadListHeader(out ThriftType element)];
            Assert.Equal(ThriftType.I64, element);
            for (int i = 0; i < values.Length; i++)
            {
                values[i] = reader.ReadI64();
            }

            return values;
        }
    }

    /// <summary>What a footer holds in memory counts its bytes, and grows with its chunks.</summary>
    [Fact]
    public void AFootersHeldBytesCoverItsOwn()
    {
        WholeFile file = WholeFile.Open(ReferenceFiles.Read("data/alltypes_plain.parquet"));
        ParquetFooter footer = file.Footer;
        Assert.True(file.Chunks.HeldBytes > footer.Bytes.Length + (footer.RowGroups[0].ColumnCount * sizeof(int)));
        Assert.All(footer.RowGroups, group => Assert.True(group.TotalByteSize > 0 && group.ColumnsStart > 0));
    }

    [Fact]
    public void KeyValuesAreRangesOfTheFooter()
    {
        ParquetFooter footer = WholeFile.Open(ReferenceFiles.Read("data/binary_truncated_min_max.parquet")).Footer;
        (ByteRange key, ByteRange value) = Assert.Single(footer.KeyValues);
        Assert.Equal("ARROW:schema", Encoding.UTF8.GetString(key.Of(footer.Bytes)));
        Assert.Equal(footer.Value("ARROW:schema"), Encoding.UTF8.GetString(value.Of(footer.Bytes)));
        Assert.Contains("parquet-rs version 55.1.0", Encoding.UTF8.GetString(footer.CreatedBy.Of(footer.Bytes)), StringComparison.Ordinal);
    }
}
