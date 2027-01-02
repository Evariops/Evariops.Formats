namespace Evariops.Formats.Parquet.Metadata;

/// <summary>The physical types of <c>parquet.thrift</c>'s <c>Type</c>, with its numbers.</summary>
public enum PhysicalType
{
    /// <summary>A bit.</summary>
    Boolean = 0,

    /// <summary>A signed integer of 32 bits.</summary>
    Int32 = 1,

    /// <summary>A signed integer of 64 bits.</summary>
    Int64 = 2,

    /// <summary>The deprecated timestamp of 12 bytes.</summary>
    Int96 = 3,

    /// <summary>A single-precision float.</summary>
    Float = 4,

    /// <summary>A double-precision float.</summary>
    Double = 5,

    /// <summary>Bytes of any length.</summary>
    ByteArray = 6,

    /// <summary>Bytes of one length.</summary>
    FixedLenByteArray = 7,
}

/// <summary>The deprecated annotations of <c>parquet.thrift</c>'s <c>ConvertedType</c>, with their numbers.</summary>
public enum ConvertedType
{
    /// <summary>Text, UTF-8.</summary>
    Utf8 = 0,

    /// <summary>A map.</summary>
    Map = 1,

    /// <summary>A map's pairs, as old writers annotate them.</summary>
    MapKeyValue = 2,

    /// <summary>A list.</summary>
    List = 3,

    /// <summary>An enumeration's name, UTF-8.</summary>
    Enum = 4,

    /// <summary>A decimal of a precision and a scale.</summary>
    Decimal = 5,

    /// <summary>Days since the Unix epoch.</summary>
    Date = 6,

    /// <summary>Milliseconds since midnight.</summary>
    TimeMillis = 7,

    /// <summary>Microseconds since midnight.</summary>
    TimeMicros = 8,

    /// <summary>Milliseconds since the Unix epoch.</summary>
    TimestampMillis = 9,

    /// <summary>Microseconds since the Unix epoch.</summary>
    TimestampMicros = 10,

    /// <summary>An unsigned integer of 8 bits.</summary>
    UInt8 = 11,

    /// <summary>An unsigned integer of 16 bits.</summary>
    UInt16 = 12,

    /// <summary>An unsigned integer of 32 bits.</summary>
    UInt32 = 13,

    /// <summary>An unsigned integer of 64 bits.</summary>
    UInt64 = 14,

    /// <summary>A signed integer of 8 bits.</summary>
    Int8 = 15,

    /// <summary>A signed integer of 16 bits.</summary>
    Int16 = 16,

    /// <summary>A signed integer of 32 bits.</summary>
    Int32 = 17,

    /// <summary>A signed integer of 64 bits.</summary>
    Int64 = 18,

    /// <summary>JSON, UTF-8.</summary>
    Json = 19,

    /// <summary>BSON.</summary>
    Bson = 20,

    /// <summary>Months, days and milliseconds.</summary>
    Interval = 21,
}

/// <summary><c>FieldRepetitionType</c>.</summary>
public enum FieldRepetition
{
    /// <summary>Once, never null.</summary>
    Required = 0,

    /// <summary>Once or null.</summary>
    Optional = 1,

    /// <summary>Any number of times.</summary>
    Repeated = 2,
}

/// <summary>The page encodings of <c>parquet.thrift</c>'s <c>Encoding</c>, with their numbers; 1 was never used.</summary>
public enum ParquetEncoding
{
    /// <summary>Values one after another.</summary>
    Plain = 0,

    /// <summary>A dictionary, or codes into it, as old writers name them.</summary>
    PlainDictionary = 2,

    /// <summary>Runs and bit-packed groups.</summary>
    Rle = 3,

    /// <summary>The deprecated packing of levels, most significant bit first.</summary>
    BitPacked = 4,

    /// <summary>Integers' differences, bit-packed in miniblocks.</summary>
    DeltaBinaryPacked = 5,

    /// <summary>Byte arrays, their lengths apart from their bytes.</summary>
    DeltaLengthByteArray = 6,

    /// <summary>Byte arrays without the prefix each shares with the one before.</summary>
    DeltaByteArray = 7,

    /// <summary>Codes into a dictionary, in runs and bit-packed groups.</summary>
    RleDictionary = 8,

    /// <summary>Values' bytes, those of one place together.</summary>
    ByteStreamSplit = 9,

    /// <summary>Decimal floats as integers, with exceptions.</summary>
    Alp = 10,
}

/// <summary><c>CompressionCodec</c>, with its numbers.</summary>
public enum CompressionCodec
{
    /// <summary>No compression.</summary>
    Uncompressed = 0,

    /// <summary>Snappy's raw format.</summary>
    Snappy = 1,

    /// <summary>GZIP, RFC 1952.</summary>
    Gzip = 2,

    /// <summary>LZO, which the standard gives no format for.</summary>
    Lzo = 3,

    /// <summary>Brotli.</summary>
    Brotli = 4,

    /// <summary>The deprecated LZ4, whose framing the standard does not document.</summary>
    Lz4 = 5,

    /// <summary>Zstandard, RFC 8478.</summary>
    Zstd = 6,

    /// <summary>LZ4's block format.</summary>
    Lz4Raw = 7,
}

/// <summary><c>PageType</c>, with its numbers.</summary>
public enum PageType
{
    /// <summary>A data page of the first version, its levels compressed with its values.</summary>
    DataPage = 0,

    /// <summary>An index page, which the standard never defined.</summary>
    IndexPage = 1,

    /// <summary>A chunk's dictionary.</summary>
    DictionaryPage = 2,

    /// <summary>A data page of the second version, its levels apart and never compressed.</summary>
    DataPageV2 = 3,
}

/// <summary><c>BoundaryOrder</c> of a column index.</summary>
public enum BoundaryOrder
{
    /// <summary>The pages' bounds follow no order.</summary>
    Unordered = 0,

    /// <summary>The pages' bounds never go down.</summary>
    Ascending = 1,

    /// <summary>The pages' bounds never go up.</summary>
    Descending = 2,
}

/// <summary>The members of the <c>LogicalType</c> union, by their field ids; 9 is reserved for an interval.</summary>
public enum LogicalTypeKind : byte
{
    /// <summary>No logical type.</summary>
    None = 0,

    /// <summary>Text, UTF-8.</summary>
    String = 1,

    /// <summary>A map.</summary>
    Map = 2,

    /// <summary>A list.</summary>
    List = 3,

    /// <summary>An enumeration's name.</summary>
    Enum = 4,

    /// <summary>A decimal of a precision and a scale.</summary>
    Decimal = 5,

    /// <summary>Days since the Unix epoch.</summary>
    Date = 6,

    /// <summary>A time of day.</summary>
    Time = 7,

    /// <summary>An instant, or a local date and time.</summary>
    Timestamp = 8,

    /// <summary>An integer of a width and a sign.</summary>
    Integer = 10,

    /// <summary>A column of nulls, of no known type.</summary>
    Unknown = 11,

    /// <summary>JSON.</summary>
    Json = 12,

    /// <summary>BSON.</summary>
    Bson = 13,

    /// <summary>A UUID.</summary>
    Uuid = 14,

    /// <summary>A half-precision float.</summary>
    Float16 = 15,

    /// <summary>A semi-structured value.</summary>
    Variant = 16,

    /// <summary>A geometry, WKB.</summary>
    Geometry = 17,

    /// <summary>A geography, WKB.</summary>
    Geography = 18,

    /// <summary>A reference to a file, or its bytes.</summary>
    File = 19,

    /// <summary>A member this build does not know, or one on a physical type it does not allow: ignored with the column's order.</summary>
    Unrecognized = 255,
}

/// <summary>The unit of a <c>TIME</c> or <c>TIMESTAMP</c>, the members of the Thrift <c>TimeUnit</c> union.</summary>
public enum ParquetTimeUnit : byte
{
    /// <summary>Milliseconds.</summary>
    Millis = 1,

    /// <summary>Microseconds.</summary>
    Micros = 2,

    /// <summary>Nanoseconds.</summary>
    Nanos = 3,
}

/// <summary>The members of the <c>ColumnOrder</c> union, by their field ids.</summary>
public enum ColumnOrderKind : byte
{
    /// <summary>The footer carries no column orders: <c>min_value</c> and <c>max_value</c> mean nothing.</summary>
    Undefined = 0,

    /// <summary>The order the column's type defines.</summary>
    TypeDefined = 1,

    /// <summary>Floats in the total order of IEEE 754.</summary>
    Ieee754TotalOrder = 2,

    /// <summary>INT96 as the timestamp it holds.</summary>
    Int96Timestamp = 3,

    /// <summary>A member this build does not know: the column's statistics are ignored.</summary>
    Unrecognized = 255,
}
