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
}
