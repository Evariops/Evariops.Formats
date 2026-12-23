namespace Evariops.Formats.SimdJson.Tests;

public class AllocationTests
{
    private static long Walk(SimdJsonElement element)
    {
        long sum = 0;
        switch (element.ValueKind)
        {
            case SimdJsonValueKind.Object:
                foreach (SimdJsonProperty property in element.EnumerateObject())
                {
                    sum += property.Utf8Name.Length;
                    sum += Walk(property.Value);
                }
                break;
            case SimdJsonValueKind.Array:
                foreach (SimdJsonElement item in element.EnumerateArray())
                {
                    sum += Walk(item);
                }
                break;
            case SimdJsonValueKind.String:
                sum += element.GetUtf8String().Length;
                break;
            case SimdJsonValueKind.Number:
                sum += element.NumberType == SimdJsonNumberType.Double ? (long)element.GetDouble() : 1;
                break;
            default:
                sum++;
                break;
        }
        return sum;
    }

    private static long ReadAll(SimdJsonReader reader)
    {
        long sum = 0;
        while (reader.Read())
        {
            sum += reader.TokenType switch
            {
                SimdJsonTokenType.String or SimdJsonTokenType.PropertyName => reader.GetUtf8String().Length,
                SimdJsonTokenType.Number => (long)reader.GetDouble(),
                _ => 1,
            };
        }
        return sum;
    }

    [Fact]
    public void Parsing_and_reading_real_files_allocates_nothing_in_steady_state()
    {
        TestData.Require();
        var files = TestData.ExampleFiles.Select(f => File.ReadAllBytes(Path.Combine(TestData.JsonExamples, f))).ToArray();
        var parser = new SimdJsonParser();
        parser.EnsureCapacity(files.Max(f => f.Length));

        // Warm up: JIT, static constructors, tiering.
        for (int i = 0; i < 3; i++)
        {
            foreach (byte[] file in files)
            {
                Walk(parser.Parse(file));
            }
        }

        foreach (byte[] file in files)
        {
            // The least of three rounds: what the code allocates comes back every round, a one-off allocation of the
            // runtime (a method that the tiered JIT compiles again) does not.
            long allocated = long.MaxValue, checksum = 0;
            for (int round = 0; round < 3; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                SimdJsonElement root = parser.Parse(file);
                checksum = Walk(root);
                checksum += ReadAll(root.CreateReader());
                _ = root.TryAtPointer("/0"u8, out _);
                _ = root.ValueKind == SimdJsonValueKind.Object && root.TryGetProperty("statuses", out _);
                allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
            }
            Assert.True(allocated == 0, $"{allocated} bytes allocated (checksum {checksum})");
        }
    }

    [Fact]
    public void Failed_parses_allocate_nothing()
    {
        var parser = new SimdJsonParser();
        byte[][] invalid = ["[1,2"u8.ToArray(), "{\"a\" 1}"u8.ToArray(), "[\"\\q\"]"u8.ToArray(), "[1e999]"u8.ToArray(), [0xFF]];
        foreach (byte[] json in invalid)
        {
            parser.TryParse(json, out _);
        }

        Span<SimdJsonError> errors = stackalloc SimdJsonError[invalid.Length];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < invalid.Length; i++)
        {
            errors[i] = parser.TryParse(invalid[i], out _);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        foreach (SimdJsonError error in errors)
        {
            Assert.NotEqual(SimdJsonError.None, error);
        }
    }

    /// <summary>An array of short objects of about <paramref name="size"/> bytes, newline-delimited when <paramref name="lines"/>.</summary>
    private static byte[] Records(int size, bool lines = false)
    {
        var text = new System.Text.StringBuilder(lines ? "" : "[");
        while (text.Length < size)
        {
            text.Append("""{"id":123456,"name":"some name here","tags":["a","b"],"score":1.5}""").Append(lines ? '\n' : ',');
        }
        if (!lines)
        {
            text[^1] = ']';
        }
        return System.Text.Encoding.UTF8.GetBytes(text.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetainedBytes_counts_every_buffer_and_grows_with_the_largest_document(bool stringsInPlace)
    {
        var parser = new SimdJsonParser { StringsInPlace = stringsInPlace };
        Assert.Equal(0, parser.RetainedBytes);

        byte[] small = Records(4_000);
        parser.Parse(small);
        long afterSmall = parser.RetainedBytes;
        long backslashes = stringsInPlace ? (small.Length + 63) / 64 * 8L : 0; // one bit per byte
        Assert.Equal(parser.Structurals.Length * 4L + parser.Document.Tape.Length * 8L + parser.Document.Strings.Length + backslashes, afterSmall);
        Assert.Empty(parser.Chars);   // only streams need the structural characters

        byte[] large = Records(400_000);
        parser.Parse(large);
        long afterLarge = parser.RetainedBytes;
        Assert.InRange(afterLarge, 9L * large.Length, 14L * large.Length);

        // A smaller document reuses the buffers: the parser keeps what the largest one needed.
        parser.Parse(small);
        Assert.Equal(afterLarge, parser.RetainedBytes);

        // A stream adds the structural characters, one byte per input byte, sized like the structural index, unless its
        // strings stay in place.
        foreach (SimdJsonElement _ in parser.ParseMany(Records(4_000, lines: true)))
        {
        }
        Assert.Equal(stringsInPlace, parser.IsInPlace);
        Assert.Equal(stringsInPlace ? 0 : parser.Structurals.Length, parser.Chars.Length);
        Assert.Equal(afterLarge + parser.Chars.Length, parser.RetainedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stream_allocates_its_characters_once_and_then_nothing(bool stringsInPlace)
    {
        byte[] lines = Records(64_000, lines: true);
        var parser = new SimdJsonParser { StringsInPlace = stringsInPlace };
        parser.EnsureCapacity(lines.Length);
        Assert.Empty(parser.Chars);

        foreach (SimdJsonElement document in parser.ParseMany(lines))
        {
            Walk(document);
        }
        Assert.Equal(stringsInPlace, parser.IsInPlace);
        Assert.Equal(stringsInPlace ? 0 : parser.Structurals.Length, parser.Chars.Length);

        // Once the characters exist, EnsureCapacity sizes them with the rest.
        parser.EnsureCapacity(2 * lines.Length);
        Assert.Equal(stringsInPlace ? 0 : parser.Structurals.Length, parser.Chars.Length);

        long allocated = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (SimdJsonElement document in parser.ParseMany(lines))
            {
                Walk(document);
            }
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void A_stream_after_a_larger_parse_gets_characters_for_every_structural()
    {
        var parser = new SimdJsonParser { StringsInPlace = false };
        foreach (SimdJsonElement _ in parser.ParseMany(Records(1_000, lines: true)))
        {
        }
        parser.Parse(Records(100_000));   // grows the index, and the characters with it
        Assert.Equal(parser.Structurals.Length, parser.Chars.Length);

        int count = 0;
        foreach (SimdJsonElement document in parser.ParseMany(Records(100_000, lines: true)))
        {
            Assert.Equal(123456, document["id"u8].GetInt64());
            count++;
        }
        Assert.True(count > 1000);
    }
}
