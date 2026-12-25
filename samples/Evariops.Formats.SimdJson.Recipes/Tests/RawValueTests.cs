using System.Text;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes.Tests;

public class RawValueTests
{
    [Fact]
    public void A_raw_value_is_kept_and_written_back()
    {
        var parser = new SimdJsonParser();
        Envelope envelope = parser.Deserialize<Envelope>("""{"type":"item","payload":{"id":7,"name":"seven","tags":["x"],"score":2.5}}"""u8)!;
        Assert.Equal("""{"id":7,"name":"seven","tags":["x"],"score":2.5}""", Encoding.UTF8.GetString(envelope.Payload!.Utf8));
        Assert.Equal("seven", envelope.Payload.As<Item>(parser)!.Name);
        Assert.Equal("""{"type":"item","payload":{"id":7,"name":"seven","tags":["x"],"score":2.5}}""",
            Encoding.UTF8.GetString(new SimdJsonSerializer().Serialize(envelope)));
    }

    [Fact]
    public void Numbers_and_whitespace_come_back_as_they_were()
    {
        Envelope envelope = new SimdJsonParser().Deserialize<Envelope>("""{"payload": [ 0.10, 1e2, 12345678901234567890123 ]}"""u8)!;
        Assert.Equal("[ 0.10, 1e2, 12345678901234567890123 ]", Encoding.UTF8.GetString(envelope.Payload!.Utf8));
    }
}
