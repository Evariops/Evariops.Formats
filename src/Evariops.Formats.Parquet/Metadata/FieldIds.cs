namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// The field ids of the standard's Thrift structures, by the names <c>parquet.thrift</c> gives them: what a structure's reader
/// and its writer both go by.
/// </summary>
internal static class FieldIds
{
    internal static class FileMetaData
    {
        internal const short Version = 1;
        internal const short Schema = 2;
        internal const short NumRows = 3;
        internal const short RowGroups = 4;
        internal const short KeyValueMetadata = 5;
        internal const short CreatedBy = 6;
        internal const short ColumnOrders = 7;
        internal const short EncryptionAlgorithm = 8;
        internal const short FooterSigningKeyMetadata = 9;
    }

    internal static class RowGroup
    {
        internal const short Columns = 1;
        internal const short TotalByteSize = 2;
        internal const short NumRows = 3;
        internal const short SortingColumns = 4;
        internal const short FileOffset = 5;
        internal const short TotalCompressedSize = 6;
        internal const short Ordinal = 7;
    }

    internal static class SortingColumn
    {
        internal const short ColumnIdx = 1;
        internal const short Descending = 2;
        internal const short NullsFirst = 3;
    }

    internal static class KeyValue
    {
        internal const short Key = 1;
        internal const short Value = 2;
    }

    internal static class ColumnChunk
    {
        internal const short FilePath = 1;
        internal const short FileOffset = 2;
        internal const short MetaData = 3;
        internal const short OffsetIndexOffset = 4;
        internal const short OffsetIndexLength = 5;
        internal const short ColumnIndexOffset = 6;
        internal const short ColumnIndexLength = 7;
        internal const short CryptoMetadata = 8;
        internal const short EncryptedColumnMetadata = 9;
    }

    internal static class ColumnMetaData
    {
        internal const short Type = 1;
        internal const short Encodings = 2;
        internal const short PathInSchema = 3;
        internal const short Codec = 4;
        internal const short NumValues = 5;
        internal const short TotalUncompressedSize = 6;
        internal const short TotalCompressedSize = 7;
        internal const short DataPageOffset = 9;
        internal const short DictionaryPageOffset = 11;
        internal const short Statistics = 12;
        internal const short EncodingStats = 13;
        internal const short BloomFilterOffset = 14;
        internal const short BloomFilterLength = 15;
        internal const short SizeStatistics = 16;
        internal const short GeospatialStatistics = 17;
    }

    internal static class PageEncodingStats
    {
        internal const short PageType = 1;
        internal const short Encoding = 2;
        internal const short Count = 3;
    }

    internal static class Statistics
    {
        internal const short Max = 1;
        internal const short Min = 2;
        internal const short NullCount = 3;
        internal const short DistinctCount = 4;
        internal const short MaxValue = 5;
        internal const short MinValue = 6;
        internal const short IsMaxValueExact = 7;
        internal const short IsMinValueExact = 8;
        internal const short NanCount = 9;
    }

    internal static class SizeStatistics
    {
        internal const short UnencodedByteArrayDataBytes = 1;
        internal const short RepetitionLevelHistogram = 2;
        internal const short DefinitionLevelHistogram = 3;
    }

    internal static class GeospatialStatistics
    {
        internal const short Bbox = 1;
        internal const short GeospatialTypes = 2;
    }

    /// <summary>The box's bounds are fields 1 to 8: the least then the greatest of X, Y, Z and M.</summary>
    internal static class BoundingBox
    {
        internal const short XMin = 1;
        internal const short ZMin = 5;
        internal const short MMin = 7;
        internal const short MMax = 8;
    }

    internal static class SchemaElement
    {
        internal const short Type = 1;
        internal const short TypeLength = 2;
        internal const short RepetitionType = 3;
        internal const short Name = 4;
        internal const short NumChildren = 5;
        internal const short ConvertedType = 6;
        internal const short Scale = 7;
        internal const short Precision = 8;
        internal const short FieldId = 9;
        internal const short LogicalType = 10;
    }

    internal static class DecimalType
    {
        internal const short Scale = 1;
        internal const short Precision = 2;
    }

    /// <summary><c>TimeType</c> and <c>TimestampType</c>, of the same fields.</summary>
    internal static class TemporalType
    {
        internal const short IsAdjustedToUtc = 1;
        internal const short Unit = 2;
    }

    internal static class IntType
    {
        internal const short BitWidth = 1;
        internal const short IsSigned = 2;
    }

    internal static class VariantType
    {
        internal const short SpecificationVersion = 1;
    }

    /// <summary><c>GeometryType</c> and <c>GeographyType</c>, which alone has an algorithm.</summary>
    internal static class GeospatialType
    {
        internal const short Crs = 1;
        internal const short Algorithm = 2;
    }

    internal static class PageHeader
    {
        internal const short Type = 1;
        internal const short UncompressedPageSize = 2;
        internal const short CompressedPageSize = 3;
        internal const short Crc = 4;
        internal const short DataPageHeader = 5;
        internal const short DictionaryPageHeader = 7;
        internal const short DataPageHeaderV2 = 8;
    }

    internal static class DataPageHeader
    {
        internal const short NumValues = 1;
        internal const short Encoding = 2;
        internal const short DefinitionLevelEncoding = 3;
        internal const short RepetitionLevelEncoding = 4;
        internal const short Statistics = 5;
    }

    internal static class DictionaryPageHeader
    {
        internal const short NumValues = 1;
        internal const short Encoding = 2;
        internal const short IsSorted = 3;
    }

    internal static class DataPageHeaderV2
    {
        internal const short NumValues = 1;
        internal const short NumNulls = 2;
        internal const short NumRows = 3;
        internal const short Encoding = 4;
        internal const short DefinitionLevelsByteLength = 5;
        internal const short RepetitionLevelsByteLength = 6;
        internal const short IsCompressed = 7;
        internal const short Statistics = 8;
    }

    internal static class OffsetIndex
    {
        internal const short PageLocations = 1;
        internal const short UnencodedByteArrayDataBytes = 2;
    }

    internal static class PageLocation
    {
        internal const short Offset = 1;
        internal const short CompressedPageSize = 2;
        internal const short FirstRowIndex = 3;
    }

    internal static class ColumnIndex
    {
        internal const short NullPages = 1;
        internal const short MinValues = 2;
        internal const short MaxValues = 3;
        internal const short BoundaryOrder = 4;
        internal const short NullCounts = 5;
        internal const short RepetitionLevelHistograms = 6;
        internal const short DefinitionLevelHistograms = 7;
    }

    internal static class BloomFilterHeader
    {
        internal const short NumBytes = 1;
        internal const short Algorithm = 2;
        internal const short Hash = 3;
        internal const short Compression = 4;
    }

    internal static class FileCryptoMetaData
    {
        internal const short EncryptionAlgorithm = 1;
        internal const short KeyMetadata = 2;
    }

    /// <summary>The members of the <c>EncryptionAlgorithm</c> union.</summary>
    internal static class EncryptionAlgorithm
    {
        internal const short AesGcmV1 = 1;
        internal const short AesGcmCtrV1 = 2;
    }

    /// <summary><c>AesGcmV1</c> and <c>AesGcmCtrV1</c>, of the same fields.</summary>
    internal static class AesAlgorithm
    {
        internal const short AadPrefix = 1;
        internal const short AadFileUnique = 2;
        internal const short SupplyAadPrefix = 3;
    }

    /// <summary>The members of the <c>ColumnCryptoMetaData</c> union.</summary>
    internal static class ColumnCryptoMetaData
    {
        internal const short EncryptionWithFooterKey = 1;
        internal const short EncryptionWithColumnKey = 2;
    }

    internal static class EncryptionWithColumnKey
    {
        internal const short PathInSchema = 1;
        internal const short KeyMetadata = 2;
    }
}
