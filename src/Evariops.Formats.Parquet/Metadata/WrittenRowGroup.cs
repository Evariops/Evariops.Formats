using System.Collections.Generic;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A row group to write in a footer.</summary>
public sealed class WrittenRowGroup
{
    /// <summary>The column chunks, one a leaf, in the schema's order.</summary>
    public required IReadOnlyList<WrittenChunk> Chunks { get; init; }

    /// <summary>The rows.</summary>
    public required long RowCount { get; init; }

    /// <summary>The row group's ordinal in the file, which its modules' AAD names.</summary>
    public required int Ordinal { get; init; }

    /// <summary>The columns its rows are sorted by, the first of most precedence; empty for none.</summary>
    public SortingColumn[] SortingColumns { get; init; } = [];

    internal void Write(ref ThriftCompactWriter writer, bool isFooterPlaintext)
    {
        long uncompressed = 0;
        long compressed = 0;
        foreach (WrittenChunk chunk in Chunks)
        {
            uncompressed += chunk.TotalUncompressedSize;
            compressed += chunk.TotalCompressedSize;
        }

        short saved = writer.BeginStruct();
        writer.WriteListField(Ids.RowGroup.Columns, ThriftType.Struct, Chunks.Count);
        foreach (WrittenChunk chunk in Chunks)
        {
            chunk.Write(ref writer, isFooterPlaintext);
        }

        writer.WriteI64Field(Ids.RowGroup.TotalByteSize, uncompressed);
        writer.WriteI64Field(Ids.RowGroup.NumRows, RowCount);
        if (SortingColumns.Length > 0)
        {
            writer.WriteListField(Ids.RowGroup.SortingColumns, ThriftType.Struct, SortingColumns.Length);
            foreach (SortingColumn column in SortingColumns)
            {
                column.Write(ref writer);
            }
        }

        if (Chunks.Count > 0)
        {
            writer.WriteI64Field(Ids.RowGroup.FileOffset, Chunks[0].Start);
        }

        writer.WriteI64Field(Ids.RowGroup.TotalCompressedSize, compressed);

        // An i16: a file of more row groups gives the rest none, which the field allows.
        if (Ordinal <= short.MaxValue)
        {
            writer.WriteI16Field(Ids.RowGroup.Ordinal, (short)Ordinal);
        }

        writer.EndStruct(saved);
    }
}
