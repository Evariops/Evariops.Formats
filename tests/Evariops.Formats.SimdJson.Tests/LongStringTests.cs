using System.Text;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// Strings of 32 MiB or more do not fit the length field of a tape word: their length is stored in the string
/// buffer instead (see TapeType). These tests cover that path in every position a string can take.
/// </summary>
public class LongStringTests
{
    private const int Length = (1 << 25) + 3; // 32 MiB + 3 bytes

    private static byte[] Document(string prefix, string suffix)
    {
        byte[] start = Encoding.ASCII.GetBytes(prefix);
        byte[] end = Encoding.ASCII.GetBytes(suffix);
        byte[] json = new byte[start.Length + Length + end.Length];
        start.CopyTo(json, 0);
        json.AsSpan(start.Length, Length).Fill((byte)'a');
        end.CopyTo(json, start.Length + Length);
        return json;
    }

    private static void AssertLong(ReadOnlySpan<byte> value)
    {
        Assert.Equal(Length, value.Length);
        Assert.True(value.IndexOfAnyExcept((byte)'a') < 0);
    }

    [Fact]
    public void Array_values_and_property_names_of_32_MiB_and_more()
    {
        var parser = new SimdJsonParser();

        SimdJsonElement array = parser.Parse(Document("[\"", "\",\"bc\"]"));
        AssertLong(array[0].GetUtf8String());
        Assert.True(array[1].ValueEquals("bc"u8));

        SimdJsonElement obj = parser.Parse(Document("{\"", "\":\"v\",\"k\":\"w\"}"));
        SimdJsonObjectEnumerator properties = obj.EnumerateObject();
        Assert.True(properties.MoveNext());
        AssertLong(properties.Current.Utf8Name);
        Assert.True(properties.Current.Value.ValueEquals("v"u8));
        Assert.True(obj["k"u8].ValueEquals("w"u8));

        SimdJsonElement value = parser.Parse(Document("{\"k\":\"", "\"}"));
        AssertLong(value["k"u8].GetUtf8String());
    }

    [Fact]
    public void Root_string_of_32_MiB_and_more()
    {
        var parser = new SimdJsonParser();
        SimdJsonReader reader = parser.Parse(Document("\"", "\"")).CreateReader();
        Assert.True(reader.Read());
        AssertLong(reader.GetUtf8String());
    }
}
