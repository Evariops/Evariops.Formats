using System.Runtime.Intrinsics;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

public class StringParserTests
{
    private delegate int ParseFn(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d);

    /// <summary><see cref="StringParser.ParseEscapes512"/>, which takes the string buffer itself, into any span.</summary>
    private static int EscapeBlocks(ReadOnlySpan<byte> buf, int src, Span<byte> dst, int d)
    {
        byte[] array = dst.ToArray();
        int end = StringParser.ParseEscapes512(buf, src, array, d);
        array.CopyTo(dst);
        return end;
    }

    private static List<(string Name, ParseFn Fn)> Variants()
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
            if (StringParser.UsesEscapeBlocks)
            {
                variants.Add(("512 escape blocks", EscapeBlocks));
            }
        }
        return variants;
    }

    /// <summary>A \uXXXX escape: mostly three UTF-8 bytes (the vector path), sometimes one, two or a surrogate pair.</summary>
    private static void UnicodeEscape(Random rng, StringBuilder sb)
    {
        int[] edges = [0x0800, 0x0FFF, 0x1000, 0x7FFF, 0xD7FF, 0xE000, 0xFFFF];
        int r = rng.Next(100);
        int cp = r switch
        {
            < 60 => rng.Next(0x0800, 0xD800),
            < 70 => rng.Next(0xE000, 0x10000),
            < 78 => edges[rng.Next(edges.Length)],
            < 84 => rng.Next(0, 0x80),
            < 92 => rng.Next(0x80, 0x800),
            _ => rng.Next(0x10000, 0x110000),
        };
        string hex(int v) => rng.Next(3) switch
        {
            0 => v.ToString("x4", System.Globalization.CultureInfo.InvariantCulture),
            1 => v.ToString("X4", System.Globalization.CultureInfo.InvariantCulture),
            _ => string.Concat(v.ToString("x4", System.Globalization.CultureInfo.InvariantCulture).Select(c => rng.Next(2) == 0 ? char.ToUpperInvariant(c) : c)),
        };
        if (cp < 0x10000)
        {
            sb.Append("\\u").Append(hex(cp));
        }
        else
        {
            string s = char.ConvertFromUtf32(cp);
            sb.Append("\\u").Append(hex(s[0])).Append("\\u").Append(hex(s[1]));
        }
    }

    [Fact]
    public void Runs_of_unicode_escapes_unescape_like_System_Text_Json()
    {
        List<(string Name, ParseFn Fn)> variants = Variants();
        var rng = new Random(57);
        var sb = new StringBuilder();
        byte[] output = new byte[4096];
        for (int i = 0; i < 20000; i++)
        {
            sb.Clear();
            sb.Append('"');
            int runs = rng.Next(1, 4);
            for (int run = 0; run < runs; run++)
            {
                if (rng.Next(3) == 0)
                {
                    string[] separators = ["a", " ", "ab c", "\\n", "x\\t", "日本", "é"];
                    sb.Append(separators[rng.Next(separators.Length)]);
                }
                int length = rng.Next(1, 21);
                for (int k = 0; k < length; k++)
                {
                    UnicodeEscape(rng, sb);
                }
            }
            sb.Append('"');
            // The string ends at every distance from the end of the input (the vector path needs 24 bytes).
            sb.Append(new string(']', i % 40));
            byte[] input = Encoding.UTF8.GetBytes(sb.ToString());
            string expected = System.Text.Json.JsonDocument.Parse(input.AsMemory(0, input.Length - i % 40)).RootElement.GetString()!;

            foreach ((string name, ParseFn fn) in variants)
            {
                Array.Fill(output, (byte)0xEE); // nothing left from the previous variant
                int end = fn(input, 1, output, 0);
                Assert.True(end >= 0, $"{name}: rejected {sb}");
                string actual = Encoding.UTF8.GetString(output, 0, end);
                Assert.True(expected == actual, $"{name}: {sb}");
            }
        }
    }

    [Fact]
    public void Runs_of_unicode_escapes_with_an_error_anywhere_are_rejected()
    {
        List<(string Name, ParseFn Fn)> variants = Variants();
        var rng = new Random(91);
        var sb = new StringBuilder();
        byte[] output = new byte[4096];
        string[] bad = ["g", "G", "/", ":", "@", "`", " ", "é"];
        for (int i = 0; i < 20000; i++)
        {
            sb.Clear();
            sb.Append('"');
            int length = rng.Next(1, 13);
            var starts = new List<int>();
            for (int k = 0; k < length; k++)
            {
                starts.Add(sb.Length);
                sb.Append("\\u").Append(rng.Next(0x0800, 0xD800).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            }
            int target = starts[rng.Next(starts.Count)];
            switch (rng.Next(4))
            {
                case 0: // a bad hex digit
                    int at = target + 2 + rng.Next(4);
                    sb.Remove(at, 1).Insert(at, bad[rng.Next(bad.Length)]);
                    break;
                case 1: // a lone low surrogate
                    sb.Remove(target + 2, 4).Insert(target + 2, rng.Next(0xDC00, 0xE000).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case 2: // a high surrogate not followed by a low one
                    sb.Remove(target + 2, 4).Insert(target + 2, rng.Next(0xD800, 0xDC00).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                default: // a backslash followed by something other than u
                    sb.Remove(target + 1, 1).Insert(target + 1, "x");
                    break;
            }
            sb.Append('"');
            sb.Append(new string(']', i % 40));
            byte[] input = Encoding.UTF8.GetBytes(sb.ToString());
            bool valid;
            try
            {
                _ = System.Text.Json.JsonDocument.Parse(input.AsMemory(0, input.Length - i % 40)).RootElement.GetString();
                valid = true;
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
            {
                valid = false;
            }
            Assert.False(valid, sb.ToString());

            foreach ((string name, ParseFn fn) in variants)
            {
                Array.Fill(output, (byte)0xEE); // nothing left from the previous variant
                int end = fn(input, 1, output, 0);
                Assert.True(end < 0, $"{name}: accepted {sb}");
            }
        }
    }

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
            if (StringParser.UsesEscapeBlocks)
            {
                variants.Add(("512 escape blocks", EscapeBlocks));
            }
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
                Array.Fill(output, (byte)0xEE); // nothing left from the previous variant
                int end = fn(input, 1, output, 0);
                Assert.True(end >= 0, $"{name}: rejected {sb}");
                string actual = Encoding.UTF8.GetString(output, 0, end);
                Assert.True(expected == actual, $"{name}: {sb}");
            }
        }
    }

    /// <summary>
    /// Short escapes and runs of backslashes at every position of the 64-byte blocks, across their edges, sometimes
    /// with a \u escape or an invalid escape: the cases of the 512-bit escape blocks.
    /// </summary>
    [Fact]
    public void Short_escapes_and_backslash_runs_across_blocks_unescape_like_System_Text_Json()
    {
        List<(string Name, ParseFn Fn)> variants = Variants();
        var rng = new Random(57);
        var sb = new StringBuilder();
        byte[] output = new byte[4096];
        string[] escapes = [@"\""", @"\\", @"\/", @"\b", @"\f", @"\n", @"\r", @"\t"];
        string[] invalid = [@"\x", @"\0", @"\a", @"\U", @"\'", "\\é", "\\¢"];
        for (int i = 0; i < 40000; i++)
        {
            sb.Clear();
            sb.Append('"');
            int length = rng.Next(4) == 0 ? rng.Next(400) : rng.Next(140);
            bool bad = rng.Next(20) == 0;
            int badAt = rng.Next(length + 1);
            while (sb.Length - 1 < length)
            {
                if (bad && sb.Length - 1 >= badAt)
                {
                    sb.Append(invalid[rng.Next(invalid.Length)]);
                    bad = false;
                    continue;
                }
                int r = rng.Next(100);
                if (r < 55)
                {
                    char c = (char)rng.Next(0x20, 0x7F);
                    sb.Append(c is '"' or '\\' ? 'x' : c);
                }
                else if (r < 85)
                {
                    sb.Append(escapes[rng.Next(escapes.Length)]);
                }
                else if (r < 93)
                {
                    sb.Append('\\', 2 * rng.Next(1, 6)); // a run of escaped backslashes
                    if (rng.Next(2) == 0)
                    {
                        sb.Append(escapes[rng.Next(escapes.Length)]);
                    }
                }
                else if (r < 97)
                {
                    sb.Append((char)rng.Next(0x80, 0xD800));
                }
                else
                {
                    sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"\\u{rng.Next(0, 0xD800):x4}");
                }
            }
            sb.Append('"');
            // Trailing bytes after the closing quote, so that the string ends at every distance from the end.
            int trailing = i % 70;
            sb.Append(new string(']', trailing));
            byte[] input = Encoding.UTF8.GetBytes(sb.ToString());
            // The string starts at every offset of a block (1 to 64).
            int pad = rng.Next(64);
            byte[] padded = new byte[input.Length + pad];
            padded.AsSpan(0, pad).Fill((byte)' ');
            input.CopyTo(padded, pad);

            string? expected;
            try
            {
                expected = System.Text.Json.JsonDocument.Parse(input.AsMemory(0, input.Length - trailing)).RootElement.GetString();
            }
            catch (System.Text.Json.JsonException)
            {
                expected = null;
            }

            foreach ((string name, ParseFn fn) in variants)
            {
                Array.Fill(output, (byte)0xEE); // nothing left from the previous variant
                int end = fn(padded, pad + 1, output, 0);
                if (expected is null)
                {
                    Assert.True(end < 0, $"{name}: accepted {sb}");
                }
                else
                {
                    Assert.True(end >= 0, $"{name}: rejected {sb}");
                    Assert.True(expected == Encoding.UTF8.GetString(output, 0, end), $"{name}: {sb}");
                }
            }
        }
    }
}
