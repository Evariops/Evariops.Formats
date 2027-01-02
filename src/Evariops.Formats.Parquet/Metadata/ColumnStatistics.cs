using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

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
                case Ids.Statistics.Max when type == ThriftType.Binary:
                    statistics.LegacyMax = reader.ReadBinaryRange(type, origin);
                    break;
                case Ids.Statistics.Min when type == ThriftType.Binary:
                    statistics.LegacyMin = reader.ReadBinaryRange(type, origin);
                    break;
                case Ids.Statistics.NullCount when type == ThriftType.I64:
                    statistics.NullCount = reader.ReadI64();
                    statistics.HasNullCount = statistics.NullCount >= 0;
                    break;
                case Ids.Statistics.DistinctCount when type == ThriftType.I64:
                    statistics.DistinctCount = reader.ReadI64();
                    statistics.HasDistinctCount = statistics.DistinctCount >= 0;
                    break;
                case Ids.Statistics.MaxValue when type == ThriftType.Binary:
                    statistics.MaxValue = reader.ReadBinaryRange(type, origin);
                    break;
                case Ids.Statistics.MinValue when type == ThriftType.Binary:
                    statistics.MinValue = reader.ReadBinaryRange(type, origin);
                    break;
                case Ids.Statistics.IsMaxValueExact when ThriftCompactReader.IsBoolean(type):
                    statistics.IsMaxValueExact = ThriftCompactReader.BooleanField(type);
                    break;
                case Ids.Statistics.IsMinValueExact when ThriftCompactReader.IsBoolean(type):
                    statistics.IsMinValueExact = ThriftCompactReader.BooleanField(type);
                    break;
                case Ids.Statistics.NanCount when type == ThriftType.I64:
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
}
