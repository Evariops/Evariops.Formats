using System.Buffers;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// The one rule for a field of another wire type than the standard's: what only helps a reader is skipped and the file reads,
/// what it needs to read the values right makes the file malformed.
/// </summary>
public sealed class WireTypeTests
{
    [Fact]
    public void AHelpOfAnotherTypeIsSkipped()
    {
        ColumnChunkMetadata usual = Read(wrong: 0);
        Assert.Equal((true, 3L, 70L), (usual.Statistics.HasNullCount, usual.Statistics.NullCount, usual.BloomFilterOffset));

        // The null count inside the statistics, the statistics themselves, a Bloom filter's place.
        ColumnChunkMetadata count = Read(wrong: 3);
        Assert.Equal((true, false, 70L), (count.Statistics.IsPresent, count.Statistics.HasNullCount, count.BloomFilterOffset));
        Assert.Equal((false, 70L), (Read(wrong: 12).Statistics.IsPresent, Read(wrong: 12).BloomFilterOffset));
        Assert.Equal((true, -1L), (Read(wrong: 14).Statistics.HasNullCount, Read(wrong: 14).BloomFilterOffset));
        Assert.All(new[] { 3, 12, 14 }, wrong => Assert.Equal((100L, 50L, 9L), (Read(wrong).DataPageOffset, Read(wrong).DictionaryPageOffset, Read(wrong).ValueCount)));
    }

    /// <summary>The values' count, which the standard requires, and the dictionary's place, which it does not and which says how the values are read.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(11)]
    public void AFieldTheValuesDependOnMakesTheFileMalformed(int wrong) => Assert.Throws<ParquetFormatException>(() => Read(wrong));

    /// <summary>A chunk whose field <paramref name="wrong"/> is written in another type: 3 is the null count's in its statistics, 0 none.</summary>
    private static ColumnChunkMetadata Read(int wrong)
    {
        ArrayBufferWriter<byte> output = new();
        ThriftCompactWriter writer = new(output);
        short chunk = writer.BeginStruct();
        short metadata = writer.BeginStructField(3);
        writer.WriteI32Field(1, (int)PhysicalType.Int32);
        writer.WriteListField(2, ThriftType.I32, 1);
        writer.WriteI32Element((int)ParquetEncoding.Plain);
        writer.WriteListField(3, ThriftType.Binary, 1);
        writer.WriteStringElement("a");
        writer.WriteI32Field(4, 0);
        Long(ref writer, 5, 9);
        writer.WriteI64Field(6, 40);
        writer.WriteI64Field(7, 40);
        writer.WriteI64Field(9, 100);
        Long(ref writer, 11, 50);
        if (wrong == 12)
        {
            writer.WriteI32Field(12, 1);
        }
        else
        {
            short statistics = writer.BeginStructField(12);
            Long(ref writer, 3, 3);
            writer.EndStruct(statistics);
        }

        Long(ref writer, 14, 70);
        writer.EndStruct(metadata);
        writer.EndStruct(chunk);
        writer.Flush();
        return ColumnChunkMetadata.Read(output.WrittenMemory, 0);

        void Long(ref ThriftCompactWriter writer, short id, long value)
        {
            if (wrong == id)
            {
                writer.WriteStringField(id, "no number");
            }
            else
            {
                writer.WriteI64Field(id, value);
            }
        }
    }
}
