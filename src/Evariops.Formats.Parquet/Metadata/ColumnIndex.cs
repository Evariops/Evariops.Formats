using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A column chunk's <c>ColumnIndex</c>: each data page's bounds, PLAIN as statistics hold them,
/// whether it holds no value, and its null count; and how the bounds run across the pages. With
/// the offset index, what lets a reader skip the pages a filter rules out.
/// </summary>
public sealed class ColumnIndex
{
    private readonly ReadOnlyMemory<byte> _bytes;
    private readonly ByteRange[] _mins;
    private readonly ByteRange[] _maxes;

    private ColumnIndex(ReadOnlyMemory<byte> bytes, bool[] nullPages, ByteRange[] mins, ByteRange[] maxes, BoundaryOrder order, long[]? nullCounts)
    {
        _bytes = bytes;
        NullPages = nullPages;
        _mins = mins;
        _maxes = maxes;
        Order = order;
        NullCounts = nullCounts;
    }

    /// <summary>Per page, whether it holds no value: its bounds are then empty and mean nothing.</summary>
    public bool[] NullPages { get; }

    /// <summary>The order the pages' bounds follow.</summary>
    public BoundaryOrder Order { get; }

    /// <summary>Per page, its null count; null when the index carries none.</summary>
    public long[]? NullCounts { get; }

    /// <summary>Page <paramref name="page"/>'s lower bound.</summary>
    public ReadOnlySpan<byte> Min(int page) => _mins[page].Of(_bytes.Span);

    /// <summary>Page <paramref name="page"/>'s upper bound.</summary>
    public ReadOnlySpan<byte> Max(int page) => _maxes[page].Of(_bytes.Span);

    /// <summary>Reads a column index of <paramref name="pages"/> pages, each list of it checked to hold one entry a page.</summary>
    public static ColumnIndex Read(ReadOnlyMemory<byte> bytes, int pages)
    {
        const uint Required = (1u << Ids.ColumnIndex.NullPages) | (1u << Ids.ColumnIndex.MinValues) | (1u << Ids.ColumnIndex.MaxValues) | (1u << Ids.ColumnIndex.BoundaryOrder);
        ThriftCompactReader reader = new(bytes.Span);
        bool[] nullPages = [];
        ByteRange[] mins = [];
        ByteRange[] maxes = [];
        long[]? nullCounts = null;
        BoundaryOrder order = BoundaryOrder.Unordered;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.ColumnIndex.NullPages:
                    RequirePages(reader.ReadListHeader(type, ThriftType.BooleanTrue), pages);
                    nullPages = new bool[pages];
                    for (int i = 0; i < pages; i++)
                    {
                        nullPages[i] = reader.ReadBooleanElement();
                    }

                    break;
                case Ids.ColumnIndex.MinValues:
                    mins = ReadBounds(ref reader, type, pages);
                    break;
                case Ids.ColumnIndex.MaxValues:
                    maxes = ReadBounds(ref reader, type, pages);
                    break;
                case Ids.ColumnIndex.BoundaryOrder:
                    int value = reader.ReadI32(type);
                    order = value is >= 0 and <= 2 ? (BoundaryOrder)value : BoundaryOrder.Unordered;
                    break;
                case Ids.ColumnIndex.NullCounts when type == ThriftType.List:
                    RequirePages(reader.ReadListHeader(type, ThriftType.I64), pages);
                    nullCounts = new long[pages];
                    for (int i = 0; i < pages; i++)
                    {
                        nullCounts[i] = reader.ReadI64();
                    }

                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A column index lacks a field the standard requires of it.");
        return new ColumnIndex(bytes, nullPages, mins, maxes, order, nullCounts);
    }

    private static ByteRange[] ReadBounds(ref ThriftCompactReader reader, ThriftType type, int pages)
    {
        RequirePages(reader.ReadListHeader(type, ThriftType.Binary), pages);
        ByteRange[] bounds = new ByteRange[pages];
        for (int i = 0; i < pages; i++)
        {
            bounds[i] = reader.ReadBinaryRange(ThriftType.Binary);
        }

        return bounds;
    }

    private static void RequirePages(int count, int pages)
    {
        if (count != pages)
        {
            ParquetThrow.Format($"A column index lists {count} pages where its offset index has {pages}.");
        }
    }

    /// <summary>Writes a column index of <paramref name="pages"/>, their bounds run in <paramref name="order"/>.</summary>
    public static void Write(ref ThriftCompactWriter writer, ReadOnlySpan<PageStatistics> pages, BoundaryOrder order, ChunkSizes? sizes = null)
    {
        short saved = writer.BeginStruct();
        writer.WriteListField(Ids.ColumnIndex.NullPages, ThriftType.BooleanTrue, pages.Length);
        foreach (PageStatistics page in pages)
        {
            writer.WriteBooleanElement(page.NullPage);
        }

        writer.WriteListField(Ids.ColumnIndex.MinValues, ThriftType.Binary, pages.Length);
        foreach (PageStatistics page in pages)
        {
            writer.WriteBinaryElement(page.Min);
        }

        writer.WriteListField(Ids.ColumnIndex.MaxValues, ThriftType.Binary, pages.Length);
        foreach (PageStatistics page in pages)
        {
            writer.WriteBinaryElement(page.Max);
        }

        writer.WriteI32Field(Ids.ColumnIndex.BoundaryOrder, (int)order);
        writer.WriteListField(Ids.ColumnIndex.NullCounts, ThriftType.I64, pages.Length);
        foreach (PageStatistics page in pages)
        {
            writer.WriteI64Element(page.Nulls);
        }

        sizes?.WriteColumnIndex(ref writer);
        writer.EndStruct(saved);
    }
}
