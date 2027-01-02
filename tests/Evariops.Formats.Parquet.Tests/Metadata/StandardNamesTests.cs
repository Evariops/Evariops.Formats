using System.Text.RegularExpressions;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>The names of <c>parquet.thrift</c> are this library's own in capitals, a word from the next by an underscore: a value added to one is missed in the other.</summary>
public sealed partial class StandardNamesTests
{
    [Fact]
    public void EveryValueHasItsName()
    {
        Assert.All(Enum.GetValues<PhysicalType>(), type => Assert.Equal(Capitals(type), StandardNames.Of(type)));
        Assert.All(Enum.GetValues<ParquetEncoding>(), encoding => Assert.Equal(Capitals(encoding), StandardNames.Of(encoding)));
        Assert.All(Enum.GetValues<CompressionCodec>(), codec => Assert.Equal(Capitals(codec), StandardNames.Of(codec)));
        Assert.All(Enum.GetValues<ParquetTimeUnit>(), unit => Assert.Equal(Capitals(unit), StandardNames.Of(unit)));
        Assert.All(Enum.GetValues<LogicalTypeKind>().Except([LogicalTypeKind.None, LogicalTypeKind.Unrecognized]), kind => Assert.Equal(Capitals(kind), StandardNames.Of(kind)));
    }

    [Fact]
    public void AValueTheStandardDoesNotListIsItsNumber() =>
        Assert.Equal(("99", "1", "-1"), (StandardNames.Of((PhysicalType)99), StandardNames.Of((ParquetEncoding)1), StandardNames.Of((CompressionCodec)(-1))));

    private static string Capitals<T>(T value)
        where T : struct, Enum => Words().Replace(value.ToString(), "_").ToUpperInvariant();

    [GeneratedRegex("(?<=[a-z0-9])(?=[A-Z])")]
    private static partial Regex Words();
}
