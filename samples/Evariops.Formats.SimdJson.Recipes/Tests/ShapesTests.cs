using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class ShapesTests
{
    [Fact]
    public void Each_shape_reads_as_its_kind_wherever_the_kind_comes()
    {
        Drawing drawing = new SimdJsonParser().Deserialize<Drawing>(
            """{"shapes":[{"kind":"circle","radius":2},{"width":3,"height":4,"kind":"rectangle"},null]}"""u8)!;
        Assert.Equal(2, Assert.IsType<Circle>(drawing.Shapes![0]).Radius);
        Assert.Equal(4, Assert.IsType<Rectangle>(drawing.Shapes[1]).Height);
        Assert.Null(drawing.Shapes[2]);
    }

    [Fact]
    public void Each_shape_writes_its_kind_first()
    {
        var drawing = new Drawing { Shapes = [new Circle { Radius = 1.5 }, new Rectangle { Width = 2, Height = 3 }] };
        string json = Encoding.UTF8.GetString(new SimdJsonSerializer().Serialize(drawing));
        Assert.Equal("""{"shapes":[{"kind":"circle","radius":1.5},{"kind":"rectangle","width":2,"height":3}]}""", json);
    }

    [Theory]
    [InlineData("""{"shapes":[{"radius":2}]}""", SimdJsonError.MissingRequiredProperty)]
    [InlineData("""{"shapes":[{"kind":"star"}]}""", SimdJsonError.InvalidValue)]
    [InlineData("""{"shapes":[{"kind":"circle","radius":"2"}]}""", SimdJsonError.UnexpectedType)]
    public void An_unknown_or_wrong_shape_is_an_error_with_its_path(string json, SimdJsonError expected)
    {
        SimdJsonException error = Assert.Throws<SimdJsonException>(() => new SimdJsonParser().Deserialize<Drawing>(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(expected, error.Error);
        Assert.StartsWith("$.shapes[0]", error.Path);
    }
}
