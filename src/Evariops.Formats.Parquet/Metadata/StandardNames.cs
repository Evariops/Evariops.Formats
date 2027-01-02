using System.Globalization;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>What <c>parquet.thrift</c> names each value of its enumerations, for messages and listings that other tools' readers know; a value it does not list is its number.</summary>
public static class StandardNames
{
    /// <summary>The name of a physical type: <c>INT32</c>, <c>BYTE_ARRAY</c>.</summary>
    public static string Of(PhysicalType type) => type switch
    {
        PhysicalType.Boolean => "BOOLEAN",
        PhysicalType.Int32 => "INT32",
        PhysicalType.Int64 => "INT64",
        PhysicalType.Int96 => "INT96",
        PhysicalType.Float => "FLOAT",
        PhysicalType.Double => "DOUBLE",
        PhysicalType.ByteArray => "BYTE_ARRAY",
        PhysicalType.FixedLenByteArray => "FIXED_LEN_BYTE_ARRAY",
        _ => Number((int)type),
    };

    /// <summary>The name of an encoding: <c>PLAIN</c>, <c>RLE_DICTIONARY</c>.</summary>
    public static string Of(ParquetEncoding encoding) => encoding switch
    {
        ParquetEncoding.Plain => "PLAIN",
        ParquetEncoding.PlainDictionary => "PLAIN_DICTIONARY",
        ParquetEncoding.Rle => "RLE",
        ParquetEncoding.BitPacked => "BIT_PACKED",
        ParquetEncoding.DeltaBinaryPacked => "DELTA_BINARY_PACKED",
        ParquetEncoding.DeltaLengthByteArray => "DELTA_LENGTH_BYTE_ARRAY",
        ParquetEncoding.DeltaByteArray => "DELTA_BYTE_ARRAY",
        ParquetEncoding.RleDictionary => "RLE_DICTIONARY",
        ParquetEncoding.ByteStreamSplit => "BYTE_STREAM_SPLIT",
        ParquetEncoding.Alp => "ALP",
        _ => Number((int)encoding),
    };

    /// <summary>The name of a codec: <c>SNAPPY</c>, <c>LZ4_RAW</c>.</summary>
    public static string Of(CompressionCodec codec) => codec switch
    {
        CompressionCodec.Uncompressed => "UNCOMPRESSED",
        CompressionCodec.Snappy => "SNAPPY",
        CompressionCodec.Gzip => "GZIP",
        CompressionCodec.Lzo => "LZO",
        CompressionCodec.Brotli => "BROTLI",
        CompressionCodec.Lz4 => "LZ4",
        CompressionCodec.Zstd => "ZSTD",
        CompressionCodec.Lz4Raw => "LZ4_RAW",
        _ => Number((int)codec),
    };

    /// <summary>The name of a logical type, without its parameters: <c>DECIMAL</c>, <c>TIMESTAMP</c>.</summary>
    public static string Of(LogicalTypeKind kind) => kind switch
    {
        LogicalTypeKind.String => "STRING",
        LogicalTypeKind.Map => "MAP",
        LogicalTypeKind.List => "LIST",
        LogicalTypeKind.Enum => "ENUM",
        LogicalTypeKind.Decimal => "DECIMAL",
        LogicalTypeKind.Date => "DATE",
        LogicalTypeKind.Time => "TIME",
        LogicalTypeKind.Timestamp => "TIMESTAMP",
        LogicalTypeKind.Integer => "INTEGER",
        LogicalTypeKind.Unknown => "UNKNOWN",
        LogicalTypeKind.Json => "JSON",
        LogicalTypeKind.Bson => "BSON",
        LogicalTypeKind.Uuid => "UUID",
        LogicalTypeKind.Float16 => "FLOAT16",
        LogicalTypeKind.Variant => "VARIANT",
        LogicalTypeKind.Geometry => "GEOMETRY",
        LogicalTypeKind.Geography => "GEOGRAPHY",
        LogicalTypeKind.File => "FILE",
        _ => Number((int)kind),
    };

    /// <summary>The name of a unit of time: <c>MILLIS</c>, <c>MICROS</c>, <c>NANOS</c>.</summary>
    public static string Of(ParquetTimeUnit unit) => unit switch
    {
        ParquetTimeUnit.Millis => "MILLIS",
        ParquetTimeUnit.Micros => "MICROS",
        ParquetTimeUnit.Nanos => "NANOS",
        _ => Number((int)unit),
    };

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
}
