using System;
using Evariops.Formats.Parquet.Metadata;

namespace Evariops.Formats.Parquet.Encodings;

/// <summary>Which encodings the standard gives the values of each physical type: the table of its <c>Encodings.md</c>.</summary>
public static class EncodingRules
{
    /// <summary>Whether a page's values of <paramref name="type"/> may be in <paramref name="encoding"/>.</summary>
    /// <remarks>
    /// Levels are not values: they are in <see cref="ParquetEncoding.Rle"/>, or in the deprecated
    /// <see cref="ParquetEncoding.BitPacked"/>, whatever the column's type.
    /// </remarks>
    public static bool Takes(PhysicalType type, ParquetEncoding encoding) => encoding switch
    {
        ParquetEncoding.Plain or ParquetEncoding.RleDictionary or ParquetEncoding.PlainDictionary => type is >= PhysicalType.Boolean and <= PhysicalType.FixedLenByteArray,
        _ => Of(type).Contains(encoding),
    };

    /// <summary>The encodings of <paramref name="type"/>'s values besides PLAIN and a dictionary, which every type takes.</summary>
    public static ReadOnlySpan<ParquetEncoding> Of(PhysicalType type) => type switch
    {
        PhysicalType.Boolean => [ParquetEncoding.Rle],
        PhysicalType.Int32 or PhysicalType.Int64 => [ParquetEncoding.DeltaBinaryPacked, ParquetEncoding.ByteStreamSplit],
        PhysicalType.Float or PhysicalType.Double => [ParquetEncoding.ByteStreamSplit, ParquetEncoding.Alp],
        PhysicalType.ByteArray => [ParquetEncoding.DeltaLengthByteArray, ParquetEncoding.DeltaByteArray],
        PhysicalType.FixedLenByteArray => [ParquetEncoding.DeltaByteArray, ParquetEncoding.ByteStreamSplit],
        _ => [],
    };
}
