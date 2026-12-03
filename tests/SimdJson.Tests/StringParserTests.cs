using System.Runtime.Intrinsics;
using System.Text;
using SimdJson.Internal;

namespace SimdJson.Tests;

public class StringParserTests
{
    private delegate int ParseFn(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d);

    [Fact]
    public void All_vector_widths_unescape_like_System_Text_Json()
    {
        var variants = new List<(string Name, ParseFn Fn)>
        {
            ("inlined", (buf, src, dst, d) => { byte[] array = new byte[dst.Length]; int end = StringParser.Parse(buf, src, array, d); array.CopyTo(dst); return end; }),
            ("general", StringParser.ParseGeneral),
            ("128", StringParser.ParseGeneral128),
        };
        if (Vector256.IsHardwareAccelerated)
        {
            variants.Add(("256", StringParser.ParseGeneral256));
        }
        if (Vector512.IsHardwareAccelerated)
        {
            variants.Add(("512", StringParser.ParseGeneral512));
        }

        var random = new RandomJson(31);
        var sb = new StringBuilder();
        byte[] output = new byte[4096];
        for (int i = 0; i < 20000; i++)
        {
            sb.Clear();
            random.String(sb);
            // Trailing bytes after the closing quote vary so that the string ends at every distance from the end.
            sb.Append(new string(']', i % 70));
            byte[] input = Encoding.UTF8.GetBytes(sb.ToString());
            string expected = System.Text.Json.JsonDocument.Parse(input.AsMemory(0, input.Length - i % 70)).RootElement.GetString()!;

            foreach ((string name, ParseFn fn) in variants)
            {
                int end = fn(input, 1, output, 0);
                Assert.True(end >= 0, $"{name}: rejected {sb}");
                string actual = Encoding.UTF8.GetString(output, 0, end);
                Assert.True(expected == actual, $"{name}: {sb}");
            }
        }
    }
}
