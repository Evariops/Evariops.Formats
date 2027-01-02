using System.Buffers;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// The structures this library both reads and writes: each read back as written, and those of the reference files, other writers'
/// all, written and read again to the same fields.
/// </summary>
public sealed class MetadataRoundTripTests
{
    private delegate void Writing(ref ThriftCompactWriter writer);

    private static byte[] Written(Writing write)
    {
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        write(ref writer);
        writer.Flush();
        return output.WrittenSpan.ToArray();
    }

    public static TheoryData<string> Files => [.. ReferenceFiles.Names("data", ".parquet")];

    [Theory]
    [MemberData(nameof(Files))]
    public void ASchemasElementsReadBack(string name)
    {
        foreach (SchemaElement element in WholeFile.Open(ReferenceFiles.Read(name)).Footer.Schema)
        {
            if (element.LogicalType.Kind == LogicalTypeKind.Unrecognized)
            {
                continue;
            }

            ReadsBack(element);
        }
    }

    public static TheoryData<LogicalTypeKind> LogicalTypes => [.. Enum.GetValues<LogicalTypeKind>().Where(kind => kind is not (LogicalTypeKind.None or LogicalTypeKind.Unrecognized))];

    /// <summary>Every logical type of the standard, with what it holds at its edges.</summary>
    [Theory]
    [MemberData(nameof(LogicalTypes))]
    public void EveryLogicalTypeReadsBack(LogicalTypeKind kind)
    {
        LogicalTypeInfo info = new() { Kind = kind, VariantVersion = -1, EdgeAlgorithm = -1 };
        if (kind is LogicalTypeKind.Time or LogicalTypeKind.Timestamp)
        {
            info.Unit = ParquetTimeUnit.Nanos;
        }

        switch (kind)
        {
            case LogicalTypeKind.Decimal:
                ReadsBack(Annotated(info with { Precision = 38, Scale = 0 }));
                ReadsBack(Annotated(info with { Precision = 76, Scale = 76 }));
                break;
            case LogicalTypeKind.Time or LogicalTypeKind.Timestamp:
                foreach (ParquetTimeUnit unit in new[] { ParquetTimeUnit.Millis, ParquetTimeUnit.Micros, ParquetTimeUnit.Nanos })
                {
                    ReadsBack(Annotated(info with { Unit = unit, IsAdjustedToUtc = true }));
                    ReadsBack(Annotated(info with { Unit = unit, IsAdjustedToUtc = false }));
                }

                break;
            case LogicalTypeKind.Integer:
                foreach (byte width in new byte[] { 8, 16, 32, 64 })
                {
                    ReadsBack(Annotated(info with { BitWidth = width, IsSigned = true }));
                    ReadsBack(Annotated(info with { BitWidth = width, IsSigned = false }));
                }

                break;
            case LogicalTypeKind.Variant:
                ReadsBack(Annotated(info with { VariantVersion = 1 }));
                break;
            case LogicalTypeKind.Geometry:
                ReadsBack(Annotated(info with { Crs = "srid:5070" }));
                break;
            case LogicalTypeKind.Geography:
                ReadsBack(Annotated(info with { Crs = "OGC:CRS84", EdgeAlgorithm = 2 }));
                break;
        }

        ReadsBack(Annotated(kind == LogicalTypeKind.Integer ? info with { BitWidth = 8 } : kind == LogicalTypeKind.Decimal ? info with { Precision = 1 } : info));

        static SchemaElement Annotated(LogicalTypeInfo info) => new()
        {
            Name = "annotated",
            HasType = true,
            Type = PhysicalType.FixedLenByteArray,
            TypeLength = 16,
            HasRepetition = true,
            Repetition = FieldRepetition.Optional,
            ChildCount = -1,
            ConvertedType = -1,
            Scale = -1,
            Precision = -1,
            HasFieldId = true,
            FieldId = -7,
            LogicalType = info,
        };
    }

    private static void ReadsBack(SchemaElement element)
    {
        ThriftCompactReader reader = new(Written((ref ThriftCompactWriter writer) => element.Write(ref writer)));
        SchemaElement read = SchemaElement.Read(ref reader);
        Assert.Equal(0, reader.Remaining);
        Assert.Equal(Fields(element), Fields(read));

        // The structs are of fields: each by its name and its value, so that a difference says where it is.
        static IEnumerable<string> Fields(object value) => value.GetType().GetFields()
            .Where(field => !field.IsStatic)
            .SelectMany(field => field.FieldType == typeof(LogicalTypeInfo) ? Fields(field.GetValue(value)!) : [$"{field.Name} = {field.GetValue(value)}"]);
    }

    [Theory]
    [InlineData(PageType.DataPage)]
    [InlineData(PageType.DataPageV2)]
    [InlineData(PageType.DictionaryPage)]
    public void APageHeaderReadsBack(PageType type)
    {
        PageHeader header = new()
        {
            Type = type,
            UncompressedPageSize = 70_000,
            CompressedPageSize = 300,
            HasCrc = true,
            Crc = unchecked((int)0xDEADBEEF),
            ValueCount = 1_234,
            Encoding = ParquetEncoding.DeltaByteArray,
            DefinitionLevelEncoding = ParquetEncoding.Rle,
            RepetitionLevelEncoding = ParquetEncoding.Rle,
            NullCount = 34,
            RowCount = 1_000,
            DefinitionLevelsLength = 21,
            RepetitionLevelsLength = 13,
            IsCompressed = false,
            IsSorted = true,
        };
        byte[] bytes = Written((ref ThriftCompactWriter writer) => header.Write(ref writer, "extension"u8));
        PageHeader read = PageHeader.Read([.. bytes, 1, 2, 3]);
        Assert.Equal(bytes.Length, read.HeaderLength);
        Assert.Equal(
            (type, header.UncompressedPageSize, header.CompressedPageSize, true, header.Crc, header.ValueCount, header.Encoding),
            (read.Type, read.UncompressedPageSize, read.CompressedPageSize, read.HasCrc, read.Crc, read.ValueCount, read.Encoding));
        switch (type)
        {
            case PageType.DataPageV2:
                Assert.Equal((34, 1_000, 21, 13, false), (read.NullCount, read.RowCount, read.DefinitionLevelsLength, read.RepetitionLevelsLength, read.IsCompressed));
                break;
            case PageType.DataPage:
                Assert.Equal((ParquetEncoding.Rle, ParquetEncoding.Rle), (read.DefinitionLevelEncoding, read.RepetitionLevelEncoding));
                break;
            default:
                Assert.True(read.IsSorted);
                break;
        }

        for (int cut = 0; cut < bytes.Length; cut++)
        {
            Assert.ThrowsAny<ParquetException>(() => PageHeader.Read(bytes.AsSpan(0, cut)));
        }
    }

    [Fact]
    public void APageIndexReadsBackWithItsSizes()
    {
        byte[] bounds = [1, 2, 3, 4, 5, 6];
        PageStatistics[] pages = [new(false, 2, bounds, 0, 2, 1), new(true, 9, [], 0, 0, 0), new(false, 0, bounds, 3, 1, 2)];
        ChunkSizes sizes = new([10, 0, 30], null, 0, [1, 2, 9, 0, 0, 5], 2);
        ColumnIndex index = ColumnIndex.Read(Written((ref ThriftCompactWriter writer) => ColumnIndex.Write(ref writer, pages, BoundaryOrder.Ascending, sizes)), 3);
        Assert.Equal([false, true, false], index.NullPages);
        Assert.Equal([2L, 9L, 0L], index.NullCounts!);
        Assert.Equal(BoundaryOrder.Ascending, index.Order);
        Assert.Equal([1, 2], index.Min(0).ToArray());
        Assert.Equal([3], index.Max(0).ToArray());
        Assert.Equal([4], index.Min(2).ToArray());
        Assert.Equal([5, 6], index.Max(2).ToArray());
        Assert.True(index.Min(1).IsEmpty && index.Max(1).IsEmpty);

        PageLocation[] locations = [new(4, 100, 0), new(104, 50, 11), new(154, 60, 20)];
        Assert.Equal(locations, OffsetIndex.Read(Written((ref ThriftCompactWriter writer) => OffsetIndex.Write(ref writer, locations, sizes)), 25));
        Assert.Throws<ParquetFormatException>(() => ColumnIndex.Read(Written((ref ThriftCompactWriter writer) => ColumnIndex.Write(ref writer, pages, BoundaryOrder.Ascending)), 2));
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(1 << 20, true)]
    [InlineData(128 << 20, true)]
    [InlineData(48, false)]
    [InlineData(16, false)]
    [InlineData(-32, false)]
    public void ABloomFiltersHeaderReadsBackWhereItsSizeIsOne(int bytes, bool read)
    {
        byte[] header = Written((ref ThriftCompactWriter writer) => BloomFilterHeader.Write(ref writer, bytes));
        Assert.Equal(read, BloomFilterHeader.TryRead([.. header, .. new byte[32]], out int length, out int bits));
        Assert.Equal((header.Length, bytes), (length, bits));
    }

    /// <summary>Row groups and chunks are indexed rather than read: asked from many threads, every one is the same.</summary>
    [Fact]
    public void AFooterIsReadFromManyThreadsAtOnce()
    {
        byte[] bytes = ReferenceFiles.Read("data/alltypes_tiny_pages.parquet");
        ChunkDirectory expected = WholeFile.Open(bytes).Chunks;
        int columns = expected.Footer.RowGroups[0].ColumnCount;
        for (int round = 0; round < 50; round++)
        {
            ChunkDirectory chunks = WholeFile.Open(bytes).Chunks;
            Parallel.For(0, 8 * columns, i =>
            {
                ColumnChunkMetadata chunk = chunks.Chunk(0, i % columns);
                ColumnChunkMetadata one = expected.Chunk(0, i % columns);
                Assert.Equal((one.DataPageOffset, one.TotalCompressedSize, one.Codec, one.ValueCount), (chunk.DataPageOffset, chunk.TotalCompressedSize, chunk.Codec, chunk.ValueCount));
            });
        }
    }

    /// <summary>A file built by hand, a v1 page of the deprecated levels and a v2 one beside it, read whole.</summary>
    [Fact]
    public void AHandBuiltFileReadsBack()
    {
        HandBuiltFile built = new(2) { Rows = 4 };
        built.Leaf("old", FieldRepetition.Optional, PhysicalType.Int64).Leaf("new", FieldRepetition.Optional, PhysicalType.Int32);
        built.Chunk(PhysicalType.Int64, "old").V1(null, 0, [1, 0, 1, 1], 1, HandBuiltFile.Longs(5, 6, 7), bitPacked: true);
        built.Chunk(PhysicalType.Int32, "new").V2(null, 0, [0, 1], 1, 2, HandBuiltFile.Ints(8)).V2(null, 0, [1, 0], 1, 2, HandBuiltFile.Ints(9));
        WholeFile file = WholeFile.Open(built.ToBytes());
        Assert.Equal(["5", "", "6", "7"], file.Column(0).Values.Select(value => WholeFile.Text(PhysicalType.Int64, value)));
        Assert.Equal(["", "8", "9", ""], file.Column(1).Values.Select(value => WholeFile.Text(PhysicalType.Int32, value)));
    }
}
