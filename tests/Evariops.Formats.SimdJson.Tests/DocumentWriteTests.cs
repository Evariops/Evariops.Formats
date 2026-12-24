using System.Buffers;
using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Tests.Serialization;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>Values of a parsed document written back as JSON: the text that the simplest walk of their elements gives.</summary>
public class DocumentWriteTests
{
    [Fact]
    public void Random_documents()
    {
        var random = new Random(2040);
        var parser = new SimdJsonParser();
        for (int i = 0; i < 1500; i++)
        {
            var json = new StringBuilder();
            Append(json, random, depth: 0);
            Check(parser, json.ToString());
        }
    }

    [Fact]
    public void Strings_of_every_length_with_an_escape_at_every_place()
    {
        var parser = new SimdJsonParser();
        string[] escapes = ["", "\\n", "\\\"", "\\\\", "\\u0001", "é", "日", "😀", "\u007F", "<", "\\u2028"];
        for (int length = 0; length <= 140; length++)
        {
            string escape = escapes[length % escapes.Length];
            // The first one of a document and the last one, which has the end of the strings after it.
            var json = new StringBuilder("[");
            for (int place = 0; place <= length; place += 1 + (length / 40))
            {
                json.Append('"').Append('a', place).Append(escape).Append('b', length - place).Append("\",");
            }
            json.Append("\"end\"]");
            Check(parser, json.ToString());
            Check(parser, "{\"" + new string('k', length) + escape + "\":\"" + escape + new string('v', length) + "\"}");
            Check(parser, '"' + new string('x', length) + escape + '"');
        }
    }

    [Fact]
    public void Numbers_and_pairs_with_something_else_among_them()
    {
        // An integer that is a double keeps its ".0", so that it is not one of a batch.
        string[] others = ["1.0", "-0.0", "1e2", "0", "7", "null", "\"x\"", "[]", "[1.5]", "[1.5,2.5,3.5]", "[1.0,2.5]", "[2.5,3]", "[\"a\",\"b\"]", "[[1.5,2.5],[1.5,2.5]]", "1e-9", "1.5e300", "{\"a\":[1.5,2.5]}"];
        var parser = new SimdJsonParser();
        for (int count = 0; count <= 20; count++)
        {
            foreach (string item in (string[])["0.1", "-123.456", "[-65.61361,43.42027]", "3.141592653589793"])
            {
                for (int i = 0; i < others.Length * (count + 1); i++)
                {
                    var items = Enumerable.Repeat(item, count).ToList();
                    items.Insert(i / others.Length, others[i % others.Length]);
                    Check(parser, '[' + string.Join(",", items) + ']', subValues: false);
                }
                Check(parser, '[' + string.Join(",", Enumerable.Repeat(item, count * 17)) + ']');
            }
        }
    }

    [Fact]
    public void Properties_by_name()
    {
        // The names: every length around those of the vectors, ASCII or not, with characters that JSON escapes.
        var names = new List<string> { "", "\"", "a\"b", "back\\slash", "\n", "é", "日本", "😀", "e\u0301", "\u007F" };
        names.AddRange(Enumerable.Range(1, 200).Select(i => new string((char)('a' + (i % 26)), i)));
        names.AddRange(Enumerable.Range(1, 140).Select(i => new string('a', i) + "é"));
        var parser = new SimdJsonParser();
        SimdJsonElement root = parser.Parse(Encoding.UTF8.GetBytes('{' + string.Join(",", names.Select((name, i) => $"{System.Text.Json.JsonSerializer.Serialize(name)}:{i}")) + '}'));
        for (int i = 0; i < names.Count; i++)
        {
            Assert.True(root.TryGetProperty(names[i], out SimdJsonElement value), names[i]);
            Assert.Equal(i, value.GetInt32());
            Assert.True(root.TryGetProperty(Encoding.UTF8.GetBytes(names[i]), out value));
            Assert.Equal(i, value.GetInt32());
            Assert.False(root.TryGetProperty(names[i] + "?", out _));
            Assert.False(root.TryGetProperty(names[i] + "\uD800", out _));
        }
        // Of two names, the first.
        Assert.Equal(1, parser.Parse("{\"b\":0,\"a\":1,\"a\":2}"u8)["a"].GetInt32());
    }

    [Fact]
    public async Task Strings_made_by_several_threads()
    {
        // They share the buffers where the text is made.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            var random = new Random(t);
            var parser = new SimdJsonParser();
            for (int i = 0; i < 300; i++)
            {
                string text = string.Concat(Enumerable.Range(0, random.Next(1, 1500)).Select(_ => random.Next(5) == 0 ? "é" : ((char)random.Next('a', 'z')).ToString()));
                string json = $"{{\"{t}\":\"{text}\",\"more\":[0.5,1.5,2.5,3.5,4.5]}}";
                Assert.Equal(json, parser.Parse(Encoding.UTF8.GetBytes(json)).ToJsonString());
            }
        }, TestContext.Current.CancellationToken)));
    }

    private static void Check(SimdJsonParser parser, string json, bool subValues = true)
    {
        SimdJsonElement root = parser.Parse(Encoding.UTF8.GetBytes(json));
        CheckValue(root);
        if (!subValues)
        {
            return;
        }
        if (root.ValueKind == SimdJsonValueKind.Array)
        {
            foreach (SimdJsonElement element in root.EnumerateArray())
            {
                CheckValue(element);
            }
        }
        else if (root.ValueKind == SimdJsonValueKind.Object)
        {
            foreach (SimdJsonProperty property in root.EnumerateObject())
            {
                CheckValue(property.Value);
            }
        }
    }

    private static void CheckValue(SimdJsonElement element)
    {
        string expected = Walk(element, isHtml: false);
        Assert.Equal(expected, element.ToJsonString());
        var output = new ArrayBufferWriter<byte>(1);
        element.WriteTo(output);
        Assert.Equal(expected, Encoding.UTF8.GetString(output.WrittenSpan));
        // Never more room than asked, and what was written before stays.
        var exact = new ExactBufferWriter();
        var writer = new SimdJsonWriter(exact);
        writer.WriteRaw("[1,"u8);
        element.WriteTo(ref writer);
        writer.WriteRaw("]"u8);
        writer.Flush();
        Assert.Equal($"[1,{expected}]", Encoding.UTF8.GetString(exact.Written));
        output.ResetWrittenCount();
        writer = new SimdJsonWriter(output) { EscapeHtml = true };
        element.WriteTo(ref writer);
        writer.Flush();
        Assert.Equal(Walk(element, isHtml: true), Encoding.UTF8.GetString(output.WrittenSpan));
    }

    private static string Walk(SimdJsonElement element, bool isHtml)
    {
        switch (element.ValueKind)
        {
            case SimdJsonValueKind.Object:
                return '{' + string.Join(",", element.EnumerateObject().Select(p => $"{Quote(Encoding.UTF8.GetString(p.Utf8Name), isHtml)}:{Walk(p.Value, isHtml)}")) + '}';
            case SimdJsonValueKind.Array:
                var items = new List<string>();
                foreach (SimdJsonElement item in element.EnumerateArray())
                {
                    items.Add(Walk(item, isHtml));
                }
                return '[' + string.Join(",", items) + ']';
            case SimdJsonValueKind.String:
                return Quote(element.GetString(), isHtml);
            case SimdJsonValueKind.Number when element.NumberType == SimdJsonNumberType.Double:
                string number = element.GetDouble().ToString("R", CultureInfo.InvariantCulture);
                return number.AsSpan().IndexOfAny('.', 'E') < 0 ? number + ".0" : number;
            case SimdJsonValueKind.Number:
                return element.TryGetInt64(out long integer) ? integer.ToString(CultureInfo.InvariantCulture) : element.GetUInt64().ToString(CultureInfo.InvariantCulture);
            case SimdJsonValueKind.Null:
                return "null";
            default:
                return element.GetBoolean() ? "true" : "false";
        }
    }

    private static string Quote(string text, bool isHtml)
    {
        var quoted = new StringBuilder("\"");
        foreach (char c in text)
        {
            quoted.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\t' => "\\t",
                '\n' => "\\n",
                '\f' => "\\f",
                '\r' => "\\r",
                < ' ' => $"\\u{(int)c:X4}",
                '<' or '>' or '&' or '\'' or '\u2028' or '\u2029' when isHtml => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }
        return quoted.Append('"').ToString();
    }

    private static void Append(StringBuilder json, Random random, int depth)
    {
        switch (random.Next(depth == 0 ? 6 : depth > 5 ? 0 : -8, 11))
        {
            case 0 or 1 or 2:
                AppendMany(json, random, '{', '}', () =>
                {
                    AppendString(json, random);
                    json.Append(':');
                    Append(json, random, depth + 1);
                });
                break;
            case 3 or 4:
                AppendMany(json, random, '[', ']', () => Append(json, random, depth + 1));
                break;
            case 5 or 6:
                AppendMany(json, random, '[', ']', () => AppendDouble(json, random));
                break;
            case 7 or 8:
                AppendMany(json, random, '[', ']', () =>
                {
                    json.Append('[');
                    AppendDouble(json, random);
                    json.Append(',');
                    AppendDouble(json, random);
                    json.Append(random.Next(30) == 0 ? ",null]" : "]");
                });
                break;
            case 9 or 10:
                AppendString(json, random);
                break;
            case -1:
                json.Append("true");
                break;
            case -2:
                json.Append("false");
                break;
            case -3:
                json.Append("null");
                break;
            case -4:
                json.Append(random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64));
                break;
            case -5:
                json.Append(ulong.MaxValue - (ulong)random.Next());
                break;
            default:
                AppendDouble(json, random);
                break;
        }
    }

    private static void AppendMany(StringBuilder json, Random random, char open, char close, Action item)
    {
        json.Append(open);
        int count = random.Next(4) == 0 ? random.Next(90) : random.Next(7);
        for (int i = 0; i < count && json.Length < 20_000; i++)
        {
            json.Append(i == 0 ? "" : ",");
            item();
        }
        json.Append(close);
    }

    private static void AppendDouble(StringBuilder json, Random random)
        => json.Append((random.Next(40) switch
        {
            0 => 5.0,
            1 => -0.0,
            2 => random.NextDouble() * 1e-7,
            3 => random.NextDouble() * 1e40,
            < 20 => Math.Round(random.NextDouble() * 200, 3) - 100,
            _ => (random.NextDouble() * 360) - 180,
        }).ToString(random.Next(2) == 0 ? "R" : "E16", CultureInfo.InvariantCulture));

    private static void AppendString(StringBuilder json, Random random)
    {
        string[] parts = ["a", "Z", " ", "/", "é", "ж", "日", "😀", "\\n", "\\\"", "\\\\", "\\u0007", "<", "&", "'", "\\u2029"];
        json.Append('"');
        int usual = random.Next(3) == 0 ? parts.Length : 4;
        int length = random.Next(5) == 0 ? random.Next(300) : random.Next(24);
        for (int i = 0; i < length; i++)
        {
            json.Append(parts[random.Next(usual)]);
        }
        json.Append('"');
    }
}
