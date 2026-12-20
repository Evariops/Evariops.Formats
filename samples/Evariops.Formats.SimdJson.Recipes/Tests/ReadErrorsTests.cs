using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class ReadErrorsTests
{
    [Fact]
    public void A_mismatch_names_its_path_in_one_parse()
    {
        var parser = new SimdJsonParser();
        InvalidDataException error = Assert.Throws<InvalidDataException>(() =>
            ReadErrors.Read<Batch>(parser, """{"items":[{"id":1},{"tags":[1]}]}"""u8, "The response"));
        var inner = Assert.IsType<SimdJsonException>(error.InnerException);
        Assert.Equal(SimdJsonError.UnexpectedType, inner.Error);
        Assert.Equal("$.items[1].tags[0]", inner.Path);
        Assert.Contains("$.items[1].tags[0]", error.Message);
    }

    [Fact]
    public void A_null_root_says_so()
    {
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => ReadErrors.Read<Batch>(new SimdJsonParser(), "null"u8, "The response"));
        Assert.Contains("is null", error.Message);
    }

    [Fact]
    public void Trying_gives_the_code_without_an_exception()
    {
        var parser = new SimdJsonParser();
        Assert.False(ReadErrors.TryRead(parser, """{"items":{}}"""u8, out Batch? _, out SimdJsonError error));
        Assert.Equal(SimdJsonError.UnexpectedType, error);
        Assert.True(ReadErrors.TryRead(parser, """{"items":[]}"""u8, out Batch? batch, out error));
        Assert.Empty(batch!.Items!);
    }
}
