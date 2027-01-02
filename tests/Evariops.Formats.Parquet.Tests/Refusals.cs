namespace Evariops.Formats.Parquet.Tests;

/// <summary>What a test of hostile or mutated input asks of a reader: that it reads, or refuses as it says it does, and nothing else.</summary>
internal static class Refusals
{
    /// <summary>
    /// Runs <paramref name="read"/>, which may read its input or refuse it with <typeparamref name="TRefusal"/>; anything else
    /// it throws fails the test. True when it read.
    /// </summary>
    internal static bool ReadOrRefused<TRefusal>(Action read)
        where TRefusal : Exception
    {
        Exception? thrown = Record.Exception(read);
        Assert.True(thrown is null or TRefusal, $"Only a {typeof(TRefusal).Name} may come out, and this came: {thrown}");
        return thrown is null;
    }
}
