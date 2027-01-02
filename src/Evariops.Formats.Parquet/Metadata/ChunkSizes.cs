using System;
using System.Runtime.CompilerServices;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A closed chunk's size statistics, its pages' one after another.</summary>
/// <param name="Bytes">Per page, its byte arrays' bytes; null but for a byte array column.</param>
/// <param name="Repetition">Per page, a count per repetition level; null where the histogram says nothing.</param>
/// <param name="RepetitionLevels">The repetition levels a page counts.</param>
/// <param name="Definition">Per page, a count per definition level; null where the histogram says nothing.</param>
/// <param name="DefinitionLevels">The definition levels a page counts.</param>
[SkipLocalsInit]
public sealed record ChunkSizes(long[]? Bytes, long[]? Repetition, int RepetitionLevels, long[]? Definition, int DefinitionLevels)
{
    /// <summary>The chunk's <c>SizeStatistics</c>, field 16 of its metadata.</summary>
    public void WriteChunk(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStructField(Ids.ColumnMetaData.SizeStatistics);
        if (Bytes is not null)
        {
            long total = 0;
            foreach (long bytes in Bytes)
            {
                total += bytes;
            }

            writer.WriteI64Field(Ids.SizeStatistics.UnencodedByteArrayDataBytes, total);
        }

        WriteTotals(ref writer, Ids.SizeStatistics.RepetitionLevelHistogram, Repetition, RepetitionLevels);
        WriteTotals(ref writer, Ids.SizeStatistics.DefinitionLevelHistogram, Definition, DefinitionLevels);
        writer.EndStruct(saved);
    }

    /// <summary>The pages' histograms, fields 6 and 7 of the column index, where the column has them.</summary>
    internal void WriteColumnIndex(ref ThriftCompactWriter writer)
    {
        WriteAll(ref writer, Ids.ColumnIndex.RepetitionLevelHistograms, Repetition);
        WriteAll(ref writer, Ids.ColumnIndex.DefinitionLevelHistograms, Definition);
    }

    /// <summary>The pages' byte array bytes, field 2 of the offset index, where the column has them.</summary>
    internal void WriteOffsetIndex(ref ThriftCompactWriter writer) => WriteAll(ref writer, Ids.OffsetIndex.UnencodedByteArrayDataBytes, Bytes);

    private static void WriteTotals(ref ThriftCompactWriter writer, short id, long[]? pages, int levels)
    {
        if (pages is null)
        {
            return;
        }

        Span<long> totals = stackalloc long[levels];
        totals.Clear();
        for (int i = 0; i < pages.Length; i++)
        {
            totals[i % levels] += pages[i];
        }

        writer.WriteListField(id, ThriftType.I64, levels);
        foreach (long total in totals)
        {
            writer.WriteI64Element(total);
        }
    }

    private static void WriteAll(ref ThriftCompactWriter writer, short id, long[]? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteListField(id, ThriftType.I64, values.Length);
        foreach (long value in values)
        {
            writer.WriteI64Element(value);
        }
    }
}
