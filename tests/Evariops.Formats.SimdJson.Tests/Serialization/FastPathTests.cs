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
        string[] specials = ["\"", "\\", "\n", "\t", "\u0000", "\u0001", "\u001f", " ", "~", "\u007f", "\u0080", "\u00e9", "\u0122", "\u015c", "\u4141", "\uffff", "\ud83d\ude00", "\ud800", "\udc00",
            // Escaped for HTML; "=" and "%" differ in one bit from two of them, and so do the last two from the separators.
            "<", ">", "&", "'", "\u2028", "\u2029", "=", "%", "\u202a", "\u2019"];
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

    /// <summary>One byte that no character has, or that needs others, at every place of strings of every length.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Invalid_UTF8_is_refused_and_nothing_of_it_is_written(bool escapeHtml)
    {
        var output = new ArrayBufferWriter<byte>(256);
        for (int length = 1; length <= 100; length++)
        {
            for (int position = 0; position < length; position++)
            {
                foreach (byte invalid in (ReadOnlySpan<byte>)[0x80, 0xBF, 0xC3, 0xE2, 0xF0, 0xFF])
                {
                    byte[] text = new byte[length];
                    text.AsSpan().Fill((byte)'a');
                    text[position] = invalid;
                    output.ResetWrittenCount();
                    var writer = new SimdJsonWriter(output) { EscapeHtml = escapeHtml };
                    writer.WriteRaw("["u8);
                    bool isRefused = false;
                    try
                    {
                        writer.WriteString(text);
                    }
                    catch (ArgumentException)
                    {
                        isRefused = true;
                    }
                    Assert.True(isRefused, $"{invalid:X2} at {position} of {length}");
                    writer.WriteRaw("]"u8);
                    writer.Flush();
                    Same("[]"u8, output.WrittenSpan);
                }
            }
        }
    }

    /// <summary>Characters cut, too long, out of range or in excess, at every place of text beyond ASCII, and whole ones at the same places.</summary>
    [Fact]
    public void UTF8_beyond_ASCII_is_valid_when_dotnet_says_so()
    {
        byte[][] sequences =
        [
            [0xC3, 0xA9], [0xC3], [0xC3, 0xC3, 0xA9], [0xC0, 0x80], [0xC1, 0xBF], [0xA9],
            [0xE3, 0x81, 0x82], [0xE3, 0x81], [0xE3], [0xE0, 0x9F, 0xBF], [0xE0, 0xA0, 0x80], [0xED, 0xA0, 0x80], [0xED, 0x9F, 0xBF], [0xE3, 0x81, 0x82, 0x82],
            [0xF0, 0x9F, 0x98, 0x80], [0xF0, 0x9F, 0x98], [0xF0, 0x9F], [0xF0], [0xF0, 0x8F, 0xBF, 0xBF], [0xF4, 0x8F, 0xBF, 0xBF], [0xF4, 0x90, 0x80, 0x80], [0xF5, 0x80, 0x80, 0x80],
        ];
        int valid = 0, invalid = 0;
        foreach (string filler in (ReadOnlySpan<string>)["a", "\u00e9", "\u3042", "\ud83d\ude00", "\"\u00e9"])
        {
            byte[] one = Encoding.UTF8.GetBytes(filler);
            for (int before = 0; before <= 52 / one.Length; before++)
            {
                for (int after = 0; after <= 36 / one.Length; after++)
                {
                    foreach (byte[] sequence in sequences)
                    {
                        byte[] text = [.. Enumerable.Repeat(one, before).SelectMany(b => b), .. sequence, .. Enumerable.Repeat(one, after).SelectMany(b => b)];
                        bool isValid = System.Text.Unicode.Utf8.IsValid(text), isWritten = true;
                        var output = new ArrayBufferWriter<byte>(256);
                        try
                        {
                            Same(isValid ? Reference(Encoding.UTF8.GetString(text), isHtml: false) : [], Written(output, text, static (ref SimdJsonWriter writer, byte[] v) => writer.WriteString(v)));
                        }
                        catch (ArgumentException)
                        {
                            isWritten = false;
                        }
                        Assert.True(isValid == isWritten, $"{System.Convert.ToHexString(text)}: {isValid} expected");
                        _ = isValid ? valid++ : invalid++;
                    }
                }
            }
        }
        Assert.True(valid > 10_000 && invalid > 10_000, $"{valid} valid, {invalid} not");
    }

    /// <summary>The room ends inside a surrogate pair, whichever way the text is written: the pair must not become two lone halves.</summary>
    [Fact]
    public void Surrogate_pairs_longer_than_the_room()
    {
        for (int before = 0; before < 40; before++)
        {
            foreach (int count in (ReadOnlySpan<int>)[1, 7, 8, 9, 60, 100, 1000, 6000])
            {
                foreach (string pair in (ReadOnlySpan<string>)["\ud83d\ude00", "\ud83d\ude00\u3042", "\u00e9\ud83d\ude00", "\ud83d\ude00\"", "\ud83d\ud83d\ude00"])
                {
                    string text = new string('x', before) + string.Concat(Enumerable.Repeat(pair, count));
                    Check(Reference(text, isHtml: false), text, static (ref SimdJsonWriter writer, string v) => writer.WriteString(v));
                }
            }
        }
    }

    /// <summary>The way a number of an array is written depends on those before it: runs of short and long ones, and others, of every length.</summary>
    [Fact]
    public void Arrays_that_mix_short_and_long_numbers()
    {
        var random = new Random(42);
        for (int i = 0; i < 40_000; i++)
        {
            double[] doubles = new double[random.Next(1, 60)];
            int kind = 0, run = 0;
            for (int n = 0; n < doubles.Length; n++)
            {
                if (run-- == 0)
                {
                    (kind, run) = (random.Next(6), random.Next(9));
                }
                double sign = random.Next(3) == 0 ? -1 : 1;
                doubles[n] = sign * kind switch
                {
                    0 => Math.Round(random.NextDouble() * 1000, random.Next(4)),
                    1 => random.NextDouble() * 180,
                    2 => random.Next(100_000),
                    3 => random.NextDouble() * Math.Pow(10, random.Next(-12, 25)),
                    4 => Math.ScaleB(1, random.Next(-20, 60)),
                    _ => 0,
                };
            }
            float[] floats = [.. doubles.Select(d => (float)d)];
            double[][] pairs = [.. doubles.Chunk(2)];
            CheckNumbers($"[{string.Join(',', doubles.Select(Text))}]", doubles, static (ref SimdJsonWriter writer, double[] v) => writer.WriteNumbers<double>(v));
            CheckNumbers($"[{string.Join(',', floats.Select(f => f.ToString(CultureInfo.InvariantCulture)))}]", floats, static (ref SimdJsonWriter writer, float[] v) => writer.WriteNumbers<float>(v));
            CheckNumbers($"[{string.Join(',', pairs.Select(p => $"[{string.Join(',', p.Select(Text))}]"))}]", pairs, static (ref SimdJsonWriter writer, double[][] v) => writer.WriteNumberArrays(v));

            int at = random.Next(doubles.Length);
            doubles[at] = random.Next(3) switch { 0 => double.NaN, 1 => double.PositiveInfinity, _ => double.NegativeInfinity };
            floats[at] = (float)doubles[at];
            pairs[at / 2][at % 2] = doubles[at];
            Assert.Throws<ArgumentException>(() => Written(new ArrayBufferWriter<byte>(256), doubles, static (ref SimdJsonWriter writer, double[] v) => writer.WriteNumbers<double>(v)).Length);
            Assert.Throws<ArgumentException>(() => Written(new ArrayBufferWriter<byte>(256), floats, static (ref SimdJsonWriter writer, float[] v) => writer.WriteNumbers<float>(v)).Length);
            Assert.Throws<ArgumentException>(() => Written(new ArrayBufferWriter<byte>(256), pairs, static (ref SimdJsonWriter writer, double[][] v) => writer.WriteNumberArrays(v)).Length);
        }

        static string Text(double value) => value.ToString(CultureInfo.InvariantCulture);

        static void CheckNumbers<T>(string expected, T values, Write<T> write) => Check(Encoding.ASCII.GetBytes(expected), values, write);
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
    public void Every_day_is_written_as_dotnet_writes_it()
    {
        var output = new ArrayBufferWriter<byte>(256);
        Span<byte> expected = stackalloc byte[32];
        expected[0] = (byte)'"';
        for (DateTime day = default; ; day = day.AddDays(1))
        {
            // Another time each day: every second is met, on days of every kind.
            DateTime date = day.AddSeconds(day.Ticks / TimeSpan.TicksPerDay * 7919 % 86_400);
            output.ResetWrittenCount();
            ReadOnlySpan<byte> written = Written(output, date, static (ref SimdJsonWriter writer, DateTime v) => writer.WriteString(v));
            Assert.True(date.TryFormat(expected.Slice(1), out int length, "s", CultureInfo.InvariantCulture));
            expected[length + 1] = (byte)'"';
            if (!written.SequenceEqual(expected.Slice(0, length + 2)))
            {
                Same(expected.Slice(0, length + 2), written);
            }
            if (day == DateTime.MaxValue.Date)
            {
                break;
            }
        }
    }

    [Fact]
    public void Dates_with_an_offset_are_written_as_System_Text_Json_writes_them()
    {
        var random = new Random(42);
        for (int minutes = -14 * 60; minutes <= 14 * 60; minutes++)
        {
            var offset = TimeSpan.FromMinutes(minutes);
            for (int i = 0; i < 20; i++)
            {
                long unit = (long)Math.Pow(10, random.Next(9));
                var date = new DateTimeOffset(random.NextInt64(TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay) / unit * unit, offset);
                Check(JsonSerializer.SerializeToUtf8Bytes(date), date, static (ref SimdJsonWriter writer, DateTimeOffset v) => writer.WriteString(v));
            }
        }
        foreach (DateTimeOffset date in (ReadOnlySpan<DateTimeOffset>)[DateTimeOffset.MinValue, DateTimeOffset.MaxValue])
        {
            Check(JsonSerializer.SerializeToUtf8Bytes(date), date, static (ref SimdJsonWriter writer, DateTimeOffset v) => writer.WriteString(v));
        }
    }

    [Fact]
    public void Short_decimals_of_every_scale_are_written_as_dotnet_writes_them()
    {
        var random = new Random(42);
        byte[] expected = new byte[64];
        for (int scale = 0; scale <= 10; scale++)
        {
            for (int count = 1; count <= 10; count++)
            {
                long lowest = (long)Math.Pow(10, count - 1);
                foreach (long digits in (long[])[lowest, (lowest * 10) - 1, .. Enumerable.Range(0, 500).Select(_ => random.NextInt64(lowest, lowest * 10))])
                {
                    foreach (bool negative in (ReadOnlySpan<bool>)[false, true])
                    {
                        var value = new decimal((int)digits, (int)(digits >> 32), 0, negative, (byte)scale);
                        Assert.True(Utf8Formatter.TryFormat(value, expected, out int length));
                        Check(expected.AsSpan(0, length), value, static (ref SimdJsonWriter writer, decimal v) => writer.WriteNumber(v));
                    }
                }
            }
        }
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

    [Fact]
    public void Dates_are_read_as_System_Text_Json_reads_them()
    {
        var parser = new SimdJsonParser();
        var random = new Random(42);
        string[] suffixes = ["", "Z", "+00:00", "-00:00", "+02:00", "-05:30", "+14:00", "-14:00", "+14:01", "+15:00", "+05", "+0530", "z", "+1:00"];
        for (int i = 0; i < 60_000; i++)
        {
            // Every field in its range or just past it, and a fraction of 0 to 9 digits, or a period alone.
            string text = $"{random.Next(random.Next(20) == 0 ? 3 : 10_000):D4}-{random.Next(random.Next(8) == 0 ? 14 : 13):D2}-{random.Next(1, 32):D2}T{random.Next(random.Next(8) == 0 ? 26 : 24):D2}:{random.Next(random.Next(8) == 0 ? 62 : 60):D2}:{random.Next(random.Next(8) == 0 ? 62 : 60):D2}";
            text += random.Next(3) == 0 ? "" : "." + random.Next(1_000_000_000).ToString("D9", CultureInfo.InvariantCulture)[..random.Next(10)];
            CheckDate(text + suffixes[random.Next(suffixes.Length)]);
        }
        foreach (string date in (ReadOnlySpan<string>)["2024-02-29T00:00:00", "2023-02-29T00:00:00", "1900-02-29T00:00:00Z", "2000-02-29T23:59:59Z", "0001-01-01T00:00:00+14:00",
            "9999-12-31T23:59:59.9999999Z", "9999-12-31T23:59:59.9999999-14:00", "0000-01-01T00:00:00", "2026-01-00T00:00:00", "2026-04-31T00:00:00", "2026-07-14T24:00:00", "2026-07-14T24:00:00Z"])
        {
            CheckDate(date);
        }

        // Every other byte in every place.
        foreach (string date in (ReadOnlySpan<string>)["2026-07-14T01:02:03", "2026-07-14T01:02:03Z", "2026-07-14T01:02:03.4567Z", "2026-07-14T01:02:03.4567891+02:00", "2026-07-14T01:02:03-02:00"])
        {
            for (int position = 0; position < date.Length; position++)
            {
                for (char c = ' '; c < 0x7F; c++)
                {
                    if (c is not ('"' or '\\'))
                    {
                        CheckDate(date[..position] + c + date[(position + 1)..]);
                    }
                }
                CheckDate(date[..position] + "\u00e9" + date[(position + 1)..]);
                CheckDate(date.Remove(position, 1));
            }
        }

        void CheckDate(string text)
        {
            using JsonDocument reference = JsonDocument.Parse("\"" + text + "\"");
            byte[] json = Encoding.UTF8.GetBytes("{\"DateTime\":\"" + text + "\"}"), json2 = Encoding.UTF8.GetBytes("{\"DateTimeOffset\":\"" + text + "\"}");
            DateTime? expected = reference.RootElement.TryGetDateTime(out DateTime date) ? date : null;
            DateTime? actual = parser.TryDeserialize(json, out Primitives? value) == SimdJsonError.None ? value!.DateTime : null;
            Assert.True(expected == actual && expected?.Kind == actual?.Kind, $"{text}: {expected:O} expected, {actual:O} read");
            DateTimeOffset? expected2 = reference.RootElement.TryGetDateTimeOffset(out DateTimeOffset offset) ? offset : null;
            DateTimeOffset? actual2 = parser.TryDeserialize(json2, out value) == SimdJsonError.None ? value!.DateTimeOffset : null;
            Assert.True(expected2 == actual2 && expected2?.Offset == actual2?.Offset, $"{text}: {expected2:O} expected, {actual2:O} read");
        }
    }

    [Fact]
    public void Days_times_and_durations_are_read_as_System_Text_Json_reads_them()
    {
        var parser = new SimdJsonParser();
        var random = new Random(43);
        for (int day = 0; day <= DateOnly.MaxValue.DayNumber; day++)
        {
            DateOnly date = DateOnly.FromDayNumber(day);
            Assert.Equal(date, parser.Deserialize<Primitives>(Encoding.UTF8.GetBytes($"{{\"DateOnly\":\"{date:yyyy-MM-dd}\"}}"))!.DateOnly);
        }
        for (int i = 0; i < 20_000; i++)
        {
            // Every field in its range or just past it, and a fraction of 0 to 9 digits, or a period alone.
            Check("DateOnly", $"{random.Next(random.Next(20) == 0 ? 3 : 10_000):D4}-{random.Next(random.Next(8) == 0 ? 14 : 13):D2}-{random.Next(33):D2}");
            string time = $"{random.Next(random.Next(8) == 0 ? 26 : 24):D2}:{random.Next(random.Next(8) == 0 ? 62 : 60):D2}:{random.Next(random.Next(8) == 0 ? 62 : 60):D2}";
            CheckTime(time + (random.Next(3) == 0 ? "" : "." + random.Next(1_000_000_000).ToString("D9", CultureInfo.InvariantCulture)[..random.Next(10)]));
        }

        // Every other byte in every place.
        foreach (string text in (ReadOnlySpan<string>)["2026-07-14", "01:02:03", "01:02:03.4", "01:02:03.4567891"])
        {
            for (int position = 0; position < text.Length; position++)
            {
                for (char c = ' '; c < 0x7F; c++)
                {
                    if (c is not ('"' or '\\'))
                    {
                        CheckOne(text[..position] + c + text[(position + 1)..]);
                    }
                }
                CheckOne(text[..position] + "\u00e9" + text[(position + 1)..]);
                CheckOne(text.Remove(position, 1));
            }

            void CheckOne(string other)
            {
                if (text.Contains(':'))
                {
                    CheckTime(other);
                }
                else
                {
                    Check("DateOnly", other);
                }
            }
        }

        void CheckTime(string text)
        {
            Check("TimeOnly", text);
            Check("TimeSpan", text);
        }

        void Check(string member, string text)
        {
            byte[] json = Encoding.UTF8.GetBytes($"{{\"{member}\":\"{text}\"}}");
            Primitives? expected;
            try
            {
                expected = JsonSerializer.Deserialize<Primitives>(json);
            }
            catch (JsonException)
            {
                expected = null;
            }
            Primitives? actual = parser.TryDeserialize(json, out Primitives? value) == SimdJsonError.None ? value : null;
            Assert.True((expected?.DateOnly, expected?.TimeOnly, expected?.TimeSpan) == (actual?.DateOnly, actual?.TimeOnly, actual?.TimeSpan), $"{member} {text}");
        }
    }

    [Fact]
    public void Bytes_of_every_length_are_read_from_Base64()
    {
        var parser = new SimdJsonParser();
        var random = new Random(44);
        for (int length = 0; length <= 300; length++)
        {
            byte[] bytes = new byte[length];
            random.NextBytes(bytes);
            string text = Convert.ToBase64String(bytes);
            Assert.Equal(bytes, Read(text));
            Assert.Equal(bytes, Read(text.Insert(random.Next(text.Length + 1), "    ")));   // .NET skips white space
            if (length == 0)
            {
                continue;
            }
            foreach (string wrong in (ReadOnlySpan<string>)[text + "=", text + "A===", text[..^1], text[..^1] + "*", "=" + text[1..], "====" + text, text.Remove(random.Next(text.Length), 1).Insert(random.Next(text.Length), "\u00e9")])
            {
                byte[]? expected;
                try
                {
                    expected = JsonSerializer.Deserialize<byte[]>("\"" + wrong + "\"");
                }
                catch (JsonException)
                {
                    expected = null;
                }
                Assert.Equal(expected, Read(wrong));
            }
        }

        byte[]? Read(string text) => parser.TryDeserialize(Encoding.UTF8.GetBytes("{\"Bytes\":\"" + text + "\"}"), out Primitives? value) == SimdJsonError.None ? value!.Bytes : null;
    }

    [Fact]
    public void Decimals_are_read_as_System_Text_Json_reads_them()
    {
        var parser = new SimdJsonParser();
        var random = new Random(42);
        for (int i = 0; i < 200_000; i++)
        {
            int length = random.Next(1, 20), point = random.Next(4) == 0 ? -1 : random.Next(length + 1);
            string digits = string.Concat(Enumerable.Range(0, length).Select(n => n == point ? "." : random.Next(6) == 0 ? "0" : random.Next(10).ToString(CultureInfo.InvariantCulture)));
            CheckDecimal((random.Next(3) == 0 ? "-" : "") + digits, random.Next(4) == 0 ? " " : "");
        }
        foreach (string text in (ReadOnlySpan<string>)["0", "-0", "0.0", "-0.0", "0.00", "1.", ".5", "-", "-.5", "00.5", "01", "-01.5", "1.5e3", "1e2", "1.5E-3", "1..5", "1.2.3", "1-2", "+1", "1.50", "9999999999999999", "0.000000000000001"])
        {
            CheckDecimal(text, "");
            CheckDecimal(text, " ");
        }

        void CheckDecimal(string text, string after)
        {
            decimal? expected = null;
            try
            {
                using JsonDocument reference = JsonDocument.Parse(text);
                expected = text == "-0" ? 0m   // an integer here, as in simdjson, and integers have no negative zero
                    : reference.RootElement.TryGetDecimal(out decimal number) ? number : null;
            }
            catch (JsonException)
            {
            }
            decimal? actual = parser.TryDeserialize(Encoding.ASCII.GetBytes("{\"Decimal\":" + text + after + ",\"Int32\":1234567890}"), out Primitives? value) == SimdJsonError.None ? value!.Decimal : null;
            Assert.True(expected.HasValue == actual.HasValue && (expected is null || decimal.GetBits(expected.Value).AsSpan().SequenceEqual(decimal.GetBits(actual!.Value))), $"{text}: {expected} expected, {actual} read");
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
        string[] characters = [.. s_characters, "\ud83d", "\ude00", "\udbff", "\udc00", "\"", "\\", "\n", "\u0001", "\u001c", "\0", "<", "&", "\u2029"];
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
    private static void Check<T>(ReadOnlySpan<byte> expected, T value, Write<T> write, bool escapeHtml = false)
    {
        Same(expected, Written(new ArrayBufferWriter<byte>(256), value, write, escapeHtml));
        Same(expected, Written(new ExactBufferWriter(), value, write, escapeHtml));
    }

    private static void Check(SimdJsonSerializer serializer, string text)
    {
        byte[] expected = Reference(text, isHtml: false), html = Reference(text, isHtml: true), utf8 = Encoding.UTF8.GetBytes(text);
        Check(expected, text, static (ref SimdJsonWriter writer, string v) => writer.WriteString(v));
        Check(expected, utf8, static (ref SimdJsonWriter writer, byte[] v) => writer.WriteString(v));
        Check(html, text, static (ref SimdJsonWriter writer, string v) => writer.WriteString(v), escapeHtml: true);
        Check(html, utf8, static (ref SimdJsonWriter writer, byte[] v) => writer.WriteString(v), escapeHtml: true);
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

    private static ReadOnlySpan<byte> Written<T>(IBufferWriter<byte> output, T value, Write<T> write, bool escapeHtml = false)
    {
        var writer = new SimdJsonWriter(output) { EscapeHtml = escapeHtml };
        write(ref writer, value);
        writer.Flush();
        return output is ArrayBufferWriter<byte> array ? array.WrittenSpan : ((ExactBufferWriter)output).Written;
    }

    /// <summary>RFC 8259's minimal escaping, or that of <see cref="SimdJsonWriter.EscapeHtml"/>, one character at a time.</summary>
    private static byte[] Reference(string text, bool isHtml)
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
                '<' or '>' or '&' or '\'' or '\u2028' or '\u2029' when isHtml => json.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)),
                _ => json.Append(c),
            };
        }
        return Encoding.UTF8.GetBytes(json.Append('"').ToString());   // a lone surrogate becomes U+FFFD
    }
}
