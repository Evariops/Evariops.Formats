using System.Runtime.Intrinsics;
using System.Text;
using SimdJson.Internal;

namespace SimdJson.Tests;

public unsafe class StringParserTests
{
    private delegate byte* ParseFn(byte* src, byte* end, byte* dst);

    [Fact]
    public void All_vector_widths_unescape_like_System_Text_Json()
    {
        var variants = new List<(string Name, ParseFn Fn)> { ("128", StringParser.Parse128) };
        if (Vector256.IsHardwareAccelerated)
        {
            variants.Add(("256", StringParser.Parse256));
        }
        if (Vector512.IsHardwareAccelerated)
        {
            variants.Add(("512", StringParser.Parse512));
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
                fixed (byte* src = input)
                fixed (byte* dst = output)
                {
                    byte* end = fn(src + 1, src + input.Length, dst);
                    Assert.True(end != null, $"{name}: rejected {sb}");
                    string actual = Encoding.UTF8.GetString(dst, (int)(end - dst));
                    Assert.True(expected == actual, $"{name}: {sb}");
                }
            }
        }
    }
}
