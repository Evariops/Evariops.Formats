using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A column chunk's statistics to write: what <see cref="ColumnStatistics"/> reads back. The deprecated bounds, whose order no
/// writer agreed on, are not written.
/// </summary>
public sealed class WrittenStatistics
{
    /// <summary>The nulls.</summary>
    public required long NullCount { get; init; }

    /// <summary>The distinct values, or null where they are not counted.</summary>
    public long? DistinctCount { get; init; }

    /// <summary>The NaN of a column of floats, or null where they are not counted.</summary>
    public long? NanCount { get; init; }

    /// <summary>The bounds, or null where the chunk has none: no value, or a type of no order.</summary>
    public WrittenBounds? Bounds { get; init; }

    internal void Write(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStructField(Ids.ColumnMetaData.Statistics);
        writer.WriteI64Field(Ids.Statistics.NullCount, NullCount);
        if (DistinctCount is { } distinct)
        {
            writer.WriteI64Field(Ids.Statistics.DistinctCount, distinct);
        }

        if (Bounds is { } bounds)
        {
            writer.WriteBinaryField(Ids.Statistics.MaxValue, bounds.Max.Span);
            writer.WriteBinaryField(Ids.Statistics.MinValue, bounds.Min.Span);
            writer.WriteBooleanField(Ids.Statistics.IsMaxValueExact, bounds.IsMaxExact);
            writer.WriteBooleanField(Ids.Statistics.IsMinValueExact, bounds.IsMinExact);
        }

        if (NanCount is { } nans)
        {
            writer.WriteI64Field(Ids.Statistics.NanCount, nans);
        }

        writer.EndStruct(saved);
    }
}

/// <summary>The bounds of a chunk's values, in PLAIN form, a byte array's without its length.</summary>
/// <param name="Min">The lower bound.</param>
/// <param name="Max">The upper bound.</param>
/// <param name="IsMinExact">Whether <paramref name="Min"/> is a value of the chunk, not one cut short.</param>
/// <param name="IsMaxExact">Whether <paramref name="Max"/> is a value of the chunk, not one cut short and raised.</param>
public readonly record struct WrittenBounds(ReadOnlyMemory<byte> Min, ReadOnlyMemory<byte> Max, bool IsMinExact, bool IsMaxExact);
