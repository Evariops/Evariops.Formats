using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>The opt-in escaping of HTML-sensitive characters, the static TryDeserialize, and the interface's contract.</summary>
public class EscapingAndContractTests
{
    private static readonly char LineSeparator = (char)0x2028;
    private static readonly char ParagraphSeparator = (char)0x2029;

    /// <summary>The six-character escape of <paramref name="code"/>, as System.Text.Json writes it.</summary>
    private static string U(int code) => "\\" + "u" + code.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Html_sensitive_characters_are_escaped_on_request()
    {
        string text = $"</script><script>alert('x')</script> & a{LineSeparator}b{ParagraphSeparator}c 日本 ’quote’ é";
        string escaped = $"{U('<')}/script{U('>')}{U('<')}script{U('>')}alert({U('\'')}x{U('\'')}){U('<')}/script{U('>')} {U('&')} a{U(0x2028)}b{U(0x2029)}c 日本 ’quote’ é";

        // Off by default: the text is written as it is (valid JSON, but unsafe inside a script element).
        Assert.Equal("{\"Value\":\"" + text + "\"}", SimdJsonSerializer.SerializeToString(new StringHolder { Value = text }));

        var serializer = new SimdJsonSerializer { EscapeHtml = true };
        string json = Encoding.UTF8.GetString(serializer.Serialize(new StringHolder { Value = text }));
        Assert.Equal("{\"Value\":\"" + escaped + "\"}", json);
        Assert.Equal(text, JsonSerializer.Deserialize<StringHolder>(json)!.Value);
        Assert.Equal(text, new SimdJsonParser().Deserialize<StringHolder>(Encoding.UTF8.GetBytes(json))!.Value);

        // The same through an IBufferWriter, through the UTF-8 strings and the property names of a writer, and when an
        // element is written.
        var output = new ArrayBufferWriter<byte>();
        serializer.Serialize(new StringHolder { Value = text }, output);
        Assert.Equal(json, Encoding.UTF8.GetString(output.WrittenSpan));

        output = new ArrayBufferWriter<byte>();
        var writer = new SimdJsonWriter(output) { EscapeHtml = true };
        Assert.True(writer.EscapeHtml);
        writer.WriteStartObject();
        writer.WritePropertyName("<k>");
        writer.WriteString(Encoding.UTF8.GetBytes(text));
        writer.WriteRaw(","u8);
        writer.WritePropertyName("&"u8);
        writer.WriteString("’" + LineSeparator);
        writer.WriteEndObject();
        writer.Flush();
        Assert.Equal("{\"" + U('<') + "k" + U('>') + "\":\"" + escaped + "\",\"" + U('&') + "\":\"’" + U(0x2028) + "\"}", Encoding.UTF8.GetString(output.WrittenSpan));

        var parser = new SimdJsonParser();
        SimdJsonElement element = parser.Parse(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Value = text })));
        output = new ArrayBufferWriter<byte>();
        writer = new SimdJsonWriter(output) { EscapeHtml = true };
        element.WriteTo(ref writer);
        writer.Flush();
        Assert.Equal(json, Encoding.UTF8.GetString(output.WrittenSpan));

        // A lone 0xE2 lead byte at the end and other E2 characters are copied.
        output = new ArrayBufferWriter<byte>();
        writer = new SimdJsonWriter(output) { EscapeHtml = true };
        writer.WriteString("‰€‡");
        writer.Flush();
        Assert.Equal("\"‰€‡\"", Encoding.UTF8.GetString(output.WrittenSpan));
    }

    [Fact]
    public void The_static_TryDeserialize_reports_errors_without_throwing()
    {
        Assert.Equal(SimdJsonError.None, SimdJsonSerializer.TryDeserialize("{\"Value\":\"a\"}"u8, out StringHolder? value));
        Assert.Equal("a", value!.Value);
        Assert.Equal(SimdJsonError.UnexpectedType, SimdJsonSerializer.TryDeserialize("{\"Value\":1}"u8, out value));
        Assert.Null(value);
        Assert.NotEqual(SimdJsonError.None, SimdJsonSerializer.TryDeserialize("{\"Value\":"u8, out value));
        Assert.Equal(SimdJsonError.DepthExceeded, SimdJsonSerializer.TryDeserialize<Node>(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"Next\":", 65)) + "null" + new string('}', 65)), out _));
    }

    [Fact]
    public void An_implementation_that_breaks_the_contract_gets_an_error_not_an_exception()
    {
        // ReturnsEarly reads nothing: its value's tokens are then taken for more elements than the array holds.
        byte[] json = "[{\"a\":1},{\"b\":2}]"u8.ToArray();
        var e = Assert.Throws<SimdJsonException>(() => new SimdJsonParser().DeserializeArray<ReturnsEarly>(json));
        Assert.Equal(SimdJsonError.InvalidValue, e.Error);
        Assert.Contains("before the end of its value", e.Message);

        Assert.Equal(SimdJsonError.InvalidValue, new SimdJsonParser().TryDeserialize("{\"Items\":[{\"a\":1},{\"b\":2}]}"u8, out HoldsReturnsEarly? _));
    }
}

/// <summary>An implementation written by hand that returns without reading its value.</summary>
public sealed class ReturnsEarly : ISimdJsonSerializable<ReturnsEarly>
{
    public static bool TryReadJson(ref SimdJsonReader reader, out ReturnsEarly? value)
    {
        value = new ReturnsEarly();
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, ReturnsEarly? value) => writer.WriteNull();
}

[SimdJsonSerializable]
public sealed partial class HoldsReturnsEarly
{
    public ReturnsEarly[]? Items { get; set; }
}
