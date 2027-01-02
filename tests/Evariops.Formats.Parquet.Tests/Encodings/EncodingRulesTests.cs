namespace Evariops.Formats.Parquet.Tests;

/// <summary>The standard's table of encodings by physical type, row by row; that other writers keep to it is what the reference files' reader checks at each page.</summary>
public sealed class EncodingRulesTests
{
    [Theory]
    [InlineData(ParquetEncoding.Plain, "BOOLEAN INT32 INT64 INT96 FLOAT DOUBLE BYTE_ARRAY FIXED_LEN_BYTE_ARRAY")]
    [InlineData(ParquetEncoding.RleDictionary, "BOOLEAN INT32 INT64 INT96 FLOAT DOUBLE BYTE_ARRAY FIXED_LEN_BYTE_ARRAY")]
    [InlineData(ParquetEncoding.PlainDictionary, "BOOLEAN INT32 INT64 INT96 FLOAT DOUBLE BYTE_ARRAY FIXED_LEN_BYTE_ARRAY")]
    [InlineData(ParquetEncoding.Rle, "BOOLEAN")]
    [InlineData(ParquetEncoding.BitPacked, "")]
    [InlineData(ParquetEncoding.DeltaBinaryPacked, "INT32 INT64")]
    [InlineData(ParquetEncoding.DeltaLengthByteArray, "BYTE_ARRAY")]
    [InlineData(ParquetEncoding.DeltaByteArray, "BYTE_ARRAY FIXED_LEN_BYTE_ARRAY")]
    [InlineData(ParquetEncoding.ByteStreamSplit, "INT32 INT64 FLOAT DOUBLE FIXED_LEN_BYTE_ARRAY")]
    [InlineData(ParquetEncoding.Alp, "FLOAT DOUBLE")]
    [InlineData((ParquetEncoding)1, "")]
    [InlineData((ParquetEncoding)11, "")]
    public void AnEncodingIsTakenByTheTypesTheStandardGivesIt(ParquetEncoding encoding, string types) =>
        Assert.Equal(types, string.Join(' ', Enum.GetValues<PhysicalType>().Where(type => EncodingRules.Takes(type, encoding)).Select(StandardNames.Of)));

    [Fact]
    public void ATypeTheStandardDoesNotListTakesNone() =>
        Assert.DoesNotContain(Enum.GetValues<ParquetEncoding>(), encoding => EncodingRules.Takes((PhysicalType)8, encoding) || EncodingRules.Takes((PhysicalType)(-1), encoding));
}
