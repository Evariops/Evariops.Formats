using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// The usual strings, decimals, dates and GUIDs take a path of their own, the others go to .NET: whichever is taken, and
/// whatever room the output has, the result is the one .NET gives.
/// </summary>
public class FastPathTests
{
    [Fact]
    public void Strings_of_every_length_with_every_kind_of_character()
    {
        // U+0122 and U+015C end with the byte of a quote and of a backslash, U+4141 with that of a letter.
        string[] specials = ["\"", "\\", "\n", "\t", "\u0000", "\u0001", "\u001f", " ", "~", "\u007f", "\u0080", "\u00e9", "\u0122", "\u015c", "\u4141", "\uffff", "\ud83d\ude00", "\ud800", "\udc00"];
        var serializer = new SimdJsonSerializer();
        for (int length = 0; length <= 140; length++)
        {
            string plain = string.Create(length, 0, (span, _) =>
            {
                for (int i = 0; i < span.Length; i++)
                {
                    span[i] = (char)('!' + (i * 7 % 90) is var c && c is '"' or '\\' ? 'x' : c);
                }
            });
            Check(serializer, plain);
            for (int position = 0; position < length; position++)
            {
                foreach (string special in specials)
                {
                    Check(serializer, plain[..position] + special + plain[(position + 1)..]);
                    Check(serializer, plain[..position] + special + special + plain[(position + 1)..]);
                }
            }
        }

        var random = new Random(42);
        for (int i = 0; i < 100_000; i++)
        {
            int special = random.Next(1, 60);   // one character in so many is special
            Check(serializer, string.Concat(Enumerable.Range(0, random.Next(100)).Select(_ =>
                random.Next(special) == 0 ? specials[random.Next(specials.Length)] : ((char)random.Next('a', 'z' + 1)).ToString())));
        }
    }

    [Fact]
    public void A_string_larger_than_what_is_reserved_at_once()
    {
        // Past 2^24 characters, no room is reserved for the whole string: it starts on an output that has none left.
        string text = "\"" + new string('a', 1 << 24) + "\u00e9";
        var output = new ExactBufferWriter();
        var writer = new SimdJsonWriter(output);
        writer.WriteString(text);
        writer.Flush();
        Assert.True(output.Written.SequenceEqual(Encoding.UTF8.GetBytes("\"\\" + text + "\"")));
    }

    [Fact]
    public void Decimals_are_written_as_dotnet_writes_them()
    {
        var random = new Random(42);
        decimal[] edges = [0m, 0.0m, -0.0m, 1m, -1m, 0.1m, 1.50m, -12.00m, 0.00000001m, 0.000000001m, 99999999m, 100000000m, 99999999.99999999m, 100000000.00000001m,
            ulong.MaxValue, ulong.MaxValue + 1m, ulong.MaxValue / 100000000m, decimal.MaxValue, decimal.MinValue, new decimal(1, 0, 0, true, 28)];
        IEnumerable<decimal> values = edges.Concat(Enumerable.Range(0, 200_000).Select(_ =>
            new decimal(random.Next(), random.Next(3) == 0 ? random.Next() : 0, random.Next(10) == 0 ? random.Next() : 0, random.Next(2) == 0, (byte)random.Next(random.Next(4) == 0 ? 29 : 10)) / (random.Next(2) == 0 ? 1 : 1.0m)));
        byte[] expected = new byte[64];
        foreach (decimal value in values)
        {
            Assert.True(Utf8Formatter.TryFormat(value, expected, out int length));
            Check(expected.AsSpan(0, length), value, static (ref SimdJsonWriter writer, decimal v) => writer.WriteNumber(v));
        }
    }

    [Fact]
    public void Dates_are_written_as_System_Text_Json_writes_them()
    {
        var random = new Random(42);
        long[] ticks = [0, 1, 10, 9_999_999, 10_000_000, TimeSpan.TicksPerDay - 1, TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks, new DateTime(2024, 2, 29, 23, 59, 59).Ticks, new DateTime(2026, 12, 31).Ticks];
        IEnumerable<long> values = ticks.Concat(Enumerable.Range(0, 60_000).Select(_ =>
        {
            long unit = (long)Math.Pow(10, random.Next(9));   // fractions of every length
            return random.NextInt64(DateTime.MaxValue.Ticks) / unit * unit;
        }));
        foreach (long value in values)
        {
            foreach (DateTimeKind kind in (ReadOnlySpan<DateTimeKind>)[DateTimeKind.Utc, DateTimeKind.Unspecified])
            {
                var date = new DateTime(value, kind);
                Check(JsonSerializer.SerializeToUtf8Bytes(date), date, static (ref SimdJsonWriter writer, DateTime v) => writer.WriteString(v));
            }
        }
        var local = new DateTime(2026, 7, 14, 1, 2, 3, DateTimeKind.Local);
        Assert.Equal(local, JsonSerializer.Deserialize<DateTime>(Written(new ArrayBufferWriter<byte>(), local, static (ref SimdJsonWriter writer, DateTime v) => writer.WriteString(v))));
    }

    [Fact]
    public void Decimals_are_read_with_their_scale()
    {
        var parser = new SimdJsonParser();
        var random = new Random(42);
        string[] edges = ["0", "0.0", "-0.0", "-0.00", "1", "1.5", "1.50", "-1.50", "0.000000000000000001", "123456789012345.678", "1234567890123456.789", "-123456789012345.678",
            "999999999999999999.9", "0.1234567890123456789", "1.5e3", "1.5E-3", "-1e2", "79228162514264337593543950335", "7.9228162514264337593543950335", "100000000000000000.0"];
        IEnumerable<string> texts = edges.Concat(Enumerable.Range(0, 100_000).Select(_ =>
            new decimal(random.Next(), random.Next(2) == 0 ? random.Next() : 0, random.Next(10) == 0 ? random.Next() : 0, random.Next(2) == 0, (byte)random.Next(20)).ToString(CultureInfo.InvariantCulture)));
        foreach (string text in texts)
        {
            byte[] json = Encoding.ASCII.GetBytes("{\"Decimal\":" + text + "}");
            Assert.Equal(decimal.GetBits(JsonSerializer.Deserialize<Primitives>(json)!.Decimal), decimal.GetBits(parser.Deserialize<Primitives>(json)!.Decimal));
        }
    }

    [Fact]
    public void Guids_are_read_and_refused_as_System_Text_Json_does()
    {
        var parser = new SimdJsonParser();
        var random = new Random(42);
        byte[] bytes = new byte[16];
        for (int i = 0; i < 20_000; i++)
        {
            random.NextBytes(bytes);
            var value = new Guid(bytes);
            string text = value.ToString(), mixed = string.Concat(text.Select(c => random.Next(2) == 0 ? c : char.ToUpperInvariant(c)));
            Assert.Equal(value, Read(text));
            Assert.Equal(value, Read(mixed));
        }

        // Every other byte in every place: the neighbours of the digits and of the letters, and the dashes elsewhere.
        const string Text = "0123abCD-4567-89eF-0a1B-c2D3e4F5a6b7";
        for (int position = 0; position < Text.Length; position++)
        {
            for (char c = ' '; c < 0x7F; c++)
            {
                if (c is '"' or '\\')
                {
                    continue;
                }
                string text = Text[..position] + c + Text[(position + 1)..];
                using JsonDocument reference = JsonDocument.Parse("\"" + text + "\"");
                Assert.Equal(reference.RootElement.TryGetGuid(out Guid expected) ? expected : null, Read(text));
            }
        }
        Assert.Null(Read(Text[1..]));
        Assert.Null(Read(Text + "0"));
        Assert.Null(Read(Text.Replace("-", "", StringComparison.Ordinal)));

        Guid? Read(string text) =>
            parser.TryDeserialize(Encoding.ASCII.GetBytes("{\"Guid\":\"" + text + "\"}"), out Primitives? value) == SimdJsonError.None ? value!.Guid : null;
    }

    [Fact]
    public void Strings_are_read_whatever_their_characters()
    {
        var parser = new SimdJsonParser();
        for (int length = 0; length <= 80; length++)
        {
            foreach (string special in (ReadOnlySpan<string>)["a", "\u007f", "\u0080", "\u00ff", "\u65e5", "\ud83d\ude00"])
            {
                for (int position = 0; position < length; position++)
                {
                    string text = new string('x', position) + special + new string('y', length - position - 1);
                    byte[] json = Encoding.UTF8.GetBytes("\"" + text + "\"");
                    Assert.Equal(text, parser.Deserialize<StringHolder>(Encoding.UTF8.GetBytes("{\"Value\":\"" + text + "\"}"))!.Value);
                    SimdJsonReader reader = parser.Parse(json).CreateReader();
                    Assert.True(reader.Read());
                    Assert.Equal(text, reader.GetString());
                }
            }
        }
    }

    /// <summary>Characters of one to four bytes, those at the limits of each length among them.</summary>
    private static readonly string[] s_characters =
        ["a", "Z", " ", "~", "\u007f", "\u0080", "\u00e9", "\u00ff", "\u0416", "\u07ff", "\u0800", "\u2019", "\u2028", "\u65e5", "\u8a9e", "\ud7ff", "\ue000", "\uffff",
            "\ud800\udc00", "\ud83d\ude00", "\ud83c\udf89", "\udbff\udfff"];

    /// <summary>Texts of <paramref name="characters"/>, from one script to all of them mixed, in runs of the same one or not.</summary>
    private static IEnumerable<string> Texts(string[] characters, int count, int longest)
    {
        var random = new Random(42);
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            text.Clear();
            string[] some = random.GetItems(characters, random.Next(1, 5));
            int length = random.Next(longest), run = random.Next(1, 20);
            while (text.Length < length)
            {
                string character = random.Next(4) == 0 ? "x" : random.GetItems(some, 1)[0];
                for (int n = random.Next(run); n >= 0; n--)
                {
                    text.Append(character);
                }
            }
            yield return text.ToString();
        }
    }

    [Fact]
    public void Text_of_every_script_is_written_as_dotnet_transcodes_it()
    {
        var serializer = new SimdJsonSerializer();
        // Surrogates alone, and what is to be escaped, beside every other character.
        string[] characters = [.. s_characters, "\ud83d", "\ude00", "\udbff", "\udc00", "\"", "\\", "\n", "\u0001", "\u001c", "\0"];
        foreach (string text in Texts(characters, 60_000, 100).Concat(Texts(characters, 200, 10_000)))
        {
            Check(serializer, text);
        }
        foreach (string first in characters)
        {
            foreach (string second in characters)
            {
                for (int before = 0; before < 40; before++)
                {
                    Check(serializer, new string('x', before) + first + second);
                    Check(serializer, new string('\u3042', before) + first + second + "yz");
                }
            }
        }
    }

    [Fact]
    public void Text_of_every_script_is_read_as_dotnet_transcodes_it()
    {
        var parser = new SimdJsonParser();
        foreach (string text in Texts(s_characters, 60_000, 100).Concat(Texts(s_characters, 200, 5_000)))
        {
            CheckRead(text, text);
            CheckRead("\\n" + text, "\n" + text);   // unescaped first: its bytes are elsewhere
        }
        foreach (string first in s_characters)
        {
            foreach (string second in s_characters)
            {
                for (int before = 0; before < 40; before++)
                {
                    CheckRead(new string('x', before) + first + second, new string('x', before) + first + second);
                }
            }
        }

        void CheckRead(string escaped, string expected)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes("{\"Value\":\"" + escaped + "\"}");
            Assert.Equal(expected, parser.Deserialize<StringHolder>(utf8)!.Value);
            Assert.Equal(expected, parser.Parse(utf8).GetProperty("Value"u8).GetString());
            // As the whole document and as a name: nothing before it, or after it, but its quotes.
            Assert.Equal(expected, parser.Parse(Encoding.UTF8.GetBytes("\"" + escaped + "\"")).GetString());
            foreach (SimdJsonProperty property in parser.Parse(Encoding.UTF8.GetBytes("{\"" + escaped + "\":0}")).EnumerateObject())
            {
                Assert.Equal(expected, property.Name);
            }
        }
    }

    [Fact]
    public void Several_threads_may_read_the_strings_of_a_document()
    {
        string[] texts = [.. Texts(s_characters, 500, 1500)];
        SimdJsonElement root = new SimdJsonParser().Parse(JsonSerializer.SerializeToUtf8Bytes(texts, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Parallel.For(0, 64, _ =>
        {
            int i = 0;
            foreach (string text in texts)
            {
                Assert.Equal(text, root[i++].GetString());
            }
        });
    }

    private delegate void Write<T>(ref SimdJsonWriter writer, T value);

    /// <summary>The same bytes on an output with room to spare and on one that gives exactly what it is asked.</summary>
    private static void Check<T>(ReadOnlySpan<byte> expected, T value, Write<T> write)
    {
        Same(expected, Written(new ArrayBufferWriter<byte>(256), value, write));
        Same(expected, Written(new ExactBufferWriter(), value, write));
    }

    private static void Check(SimdJsonSerializer serializer, string text)
    {
        byte[] expected = Reference(text);
        Check(expected, text, static (ref SimdJsonWriter writer, string v) => writer.WriteString(v));
        ReadOnlySpan<byte> json = serializer.Serialize(new StringHolder { Value = text });
        Same(expected, json.Slice(9, json.Length - 10));
    }

    private static void Same(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        if (!expected.SequenceEqual(actual))
        {
            Assert.Fail($"Expected {Encoding.UTF8.GetString(expected)}, got {Encoding.UTF8.GetString(actual)}");
        }
    }

    private static ReadOnlySpan<byte> Written<T>(IBufferWriter<byte> output, T value, Write<T> write)
    {
        var writer = new SimdJsonWriter(output);
        write(ref writer, value);
        writer.Flush();
        return output is ArrayBufferWriter<byte> array ? array.WrittenSpan : ((ExactBufferWriter)output).Written;
    }

    /// <summary>RFC 8259's minimal escaping, one character at a time.</summary>
    private static byte[] Reference(string text)
    {
        var json = new StringBuilder("\"");
        foreach (char c in text)
        {
            _ = c switch
            {
                '"' => json.Append("\\\""),
                '\\' => json.Append("\\\\"),
                '\b' => json.Append("\\b"),
                '\f' => json.Append("\\f"),
                '\n' => json.Append("\\n"),
                '\r' => json.Append("\\r"),
                '\t' => json.Append("\\t"),
                < ' ' => json.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)),
                _ => json.Append(c),
            };
        }
        return Encoding.UTF8.GetBytes(json.Append('"').ToString());   // a lone surrogate becomes U+FFFD
    }

    /// <summary>An output that never gives more than it is asked.</summary>
    private sealed class ExactBufferWriter : IBufferWriter<byte>
    {
        private byte[] _bytes = new byte[256];
        private int _count;

        public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, _count);

        public void Advance(int count) => _count += count;

        public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            int size = Math.Max(sizeHint, 1);
            if (_bytes.Length - _count < size)
            {
                Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _count + size));
            }
            return _bytes.AsSpan(_count, size);
        }
    }
}
