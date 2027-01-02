namespace Evariops.Formats.Parquet.Tests;

/// <summary>
/// BYTE_STREAM_SPLIT against its definition, the k-th byte of value n at place k·N + n, at every width the kernels tell apart
/// and every count around their blocks, nothing written past the end.
/// </summary>
public sealed class ByteStreamSplitTests
{
    public static TheoryData<int> Widths => [1, 2, 3, 4, 5, 7, 8, 12, 15, 16, 17, 24, 31, 32, 33];

    [Theory]
    [MemberData(nameof(Widths))]
    public void SplitsAndGathersAsItsDefinitionSays(int width)
    {
        Random random = new(width);
        foreach (int count in new[] { 0, 1, 2, 7, 8, 15, 16, 17, 31, 32, 33, 47, 63, 64, 65, 100, 127, 128, 129, 1_000 })
        {
            byte[] values = new byte[count * width];
            random.NextBytes(values);
            byte[] expected = new byte[values.Length];
            for (int n = 0; n < count; n++)
            {
                for (int k = 0; k < width; k++)
                {
                    expected[(k * count) + n] = values[(n * width) + k];
                }
            }

            byte[] split = Guarded(values.Length);
            ByteStreamSplit.Encode(values, width, split.AsSpan(0, values.Length));
            Assert.True(expected.AsSpan().SequenceEqual(split.AsSpan(0, values.Length)), $"{count} values split");
            Assert.False(split.AsSpan(values.Length).ContainsAnyExcept(Guard), $"{count} values split past their end");

            byte[] gathered = Guarded(values.Length);
            ByteStreamSplit.Decode(expected, width, gathered.AsSpan(0, values.Length));
            Assert.True(values.AsSpan().SequenceEqual(gathered.AsSpan(0, values.Length)), $"{count} values gathered");
            Assert.False(gathered.AsSpan(values.Length).ContainsAnyExcept(Guard), $"{count} values gathered past their end");
        }
    }

    [Theory]
    [InlineData(4, 7, 8)]
    [InlineData(4, 8, 7)]
    [InlineData(0, 8, 8)]
    [InlineData(-1, 8, 8)]
    public void BytesThatAreNotWholeValuesAreRefused(int width, int source, int destination) =>
        Assert.Throws<ParquetFormatException>(() => ByteStreamSplit.Decode(new byte[source], width, new byte[destination]));

    private const byte Guard = 0xA5;

    private static byte[] Guarded(int length)
    {
        byte[] bytes = new byte[length + 64];
        bytes.AsSpan().Fill(Guard);
        return bytes;
    }
}
