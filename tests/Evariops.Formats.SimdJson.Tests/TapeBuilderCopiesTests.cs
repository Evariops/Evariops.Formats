using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// The tape builder exists three times: <see cref="TapeBuilder.Build{TOffsets}"/>, <see cref="TapeBuilder.BuildDeferred"/>
/// (numbers parsed afterwards by a batch) and <see cref="TapeBuilder.BuildNext{TOffsets}"/> (the documents of a stream),
/// copies of one state machine kept apart for the register allocator. These tests run the three on the same documents
/// and compare the tapes word for word, and the strings byte for byte, so that a fix made to one copy and not to the
/// others fails here.
/// </summary>
public class TapeBuilderCopiesTests
{
    private const int MaxDepth = 1024;

    [Fact]
    public void The_three_builders_write_the_same_tape_for_random_documents()
    {
        var random = new RandomJson(77);
        for (int i = 0; i < 2000; i++)
        {
            byte[] json = random.Document(maxDepth: 1 + i % 6, maxWidth: 1 + i % 12);
            byte first = json.First(b => b is not ((byte)' ' or 9 or 10 or 13));
            if (first is (byte)'{' or (byte)'[')
            {
                Compare(json, $"random #{i}"); // the builders take arrays and objects; scalars are built apart
            }
        }
    }

    [Fact]
    public void The_three_builders_write_the_same_tape_for_number_heavy_documents()
    {
        // The deferred builder records numbers that follow a number in an array in a loop of its own: long runs,
        // nested arrays of numbers, numbers as values of objects, and every number form.
        var random = new Random(78);
        string[] forms = ["0", "-0", "1", "-1", "12.5", "-0.0", "1e10", "1E-5", "123456789012345678", "18446744073709551615",
            "18446744073709551616", "-9223372036854775808", "3.141592653589793", "2.2250738585072014e-308", "1.7976931348623157e308",
            "0.1e1", "100000000000000000000000000000", "4.9e-324"];
        for (int i = 0; i < 300; i++)
        {
            var sb = new StringBuilder("[");
            int count = 1 + random.Next(200);
            for (int k = 0; k < count; k++)
            {
                if (k != 0)
                {
                    sb.Append(',');
                }
                switch (random.Next(5))
                {
                    case 0:
                        sb.Append('[').Append(forms[random.Next(forms.Length)]).Append(',').Append(forms[random.Next(forms.Length)]).Append(']');
                        break;
                    case 1:
                        sb.Append("{\"n\":").Append(forms[random.Next(forms.Length)]).Append(",\"s\":\"x\\n\"}");
                        break;
                    default:
                        sb.Append(random.Next(2) == 0 ? forms[random.Next(forms.Length)] : random.NextDouble().ToString("R", CultureInfo.InvariantCulture));
                        break;
                }
            }
            Compare(Encoding.UTF8.GetBytes(sb.Append(']').ToString()), $"numbers #{i}");
        }
    }

    [Fact]
    public void The_three_builders_write_the_same_tape_for_the_reference_files()
    {
        TestData.Require();
        foreach (string file in TestData.ExampleFiles)
        {
            Compare(File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file)), file);
        }
    }

    [Fact]
    public void Build_and_BuildNext_reject_the_same_documents()
    {
        // Both parse numbers in place and validate the same grammar. Their error codes may differ: Build checks first
        // that the first and last structurals pair up (it knows the end of the document), BuildNext cannot (a stream).
        // The deferred builder is left out: its numbers are checked after the tape, and on an error the parser builds
        // again with Build.
        var random = new RandomJson(79);
        var mutate = new Random(80);
        byte[] alphabet = "{}[],:\"\\0123456789.-+eE tfnaluxr"u8.ToArray();
        int rejected = 0;
        for (int i = 0; i < 8000; i++)
        {
            byte[] json = random.Document(maxDepth: 1 + i % 5, maxWidth: 1 + i % 8);
            json[mutate.Next(json.Length)] = alphabet[mutate.Next(alphabet.Length)];
            uint[] idx = new uint[json.Length + Stage1.IndexSlack];
            if (Stage1.Run<ScalarClassifier>(json, idx, out int n) != SimdJsonError.None || n == 0
                || json[(int)idx[0]] is not ((byte)'{' or (byte)'[') || json[(int)idx[n - 1]] is not ((byte)'}' or (byte)']'))
            {
                continue; // BuildNext's bound ends on a closing bracket, which a stream guarantees
            }
            (ulong[] tape, byte[] strings) = Buffers(json, n);
            SimdJsonError error = TapeBuilder.Build<NoNumberOffsets>(json, idx, n, tape, strings, MaxDepth, out _);
            (tape, strings) = Buffers(json, n, TapeBuilder.BatchWords);
            int end = TapeBuilder.BuildNext<NoNumberOffsets>(json, idx, Chars(json, idx), tape, strings, 0, n, MaxDepth);
            string text = Encoding.UTF8.GetString(json);
            if (error == SimdJsonError.None)
            {
                Assert.True(end == n, $"#{i}: Build accepted, BuildNext returned {end} of {n}: {text}");
                continue;
            }
            // Rejected by BuildNext too, or a complete document followed by more (another document of a stream).
            Assert.True(end < 0 || (end > 0 && end < n), $"#{i}: Build {error}, BuildNext returned {end} of {n}: {text}");
            rejected++;
        }
        Assert.True(rejected > 500, rejected.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Builds <paramref name="json"/> with each copy, with and without number offsets, and compares the results.</summary>
    private static void Compare(byte[] json, string name)
    {
        foreach (bool keep in new[] { false, true })
        {
            (ulong[] Tape, byte[] Strings, int Length) expected = keep ? RunBuild<KeepNumberOffsets>(json) : RunBuild<NoNumberOffsets>(json);
            (ulong[] Tape, byte[] Strings, int Length) next = keep ? RunBuildNext<KeepNumberOffsets>(json) : RunBuildNext<NoNumberOffsets>(json);
            AssertSame(expected, next, $"{name}, BuildNext, offsets {keep}");
            if (NumberBatch.IsSupported || NumberBatchAvx2.IsSupported)
            {
                AssertSame(expected, keep ? RunDeferred<KeepNumberOffsets>(json, avx512: false) : RunDeferred<NoNumberOffsets>(json, avx512: false),
                    $"{name}, BuildDeferred, offsets {keep}");
                if (NumberBatch.IsSupported)
                {
                    AssertSame(expected, keep ? RunDeferred<KeepNumberOffsets>(json, avx512: true) : RunDeferred<NoNumberOffsets>(json, avx512: true),
                        $"{name}, BuildDeferred (AVX-512 batch), offsets {keep}");
                }
            }
        }
    }

    private static void AssertSame((ulong[] Tape, byte[] Strings, int Length) expected, (ulong[] Tape, byte[] Strings, int Length) actual, string what)
    {
        Assert.True(expected.Length == actual.Length, $"{what}: tape length {actual.Length}, expected {expected.Length}");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.True(expected.Tape[i] == actual.Tape[i], $"{what}: tape word {i} is 0x{actual.Tape[i]:X16}, expected 0x{expected.Tape[i]:X16}");
        }
        // The strings up to the end of the last one: past it, the buffer is slack that each builder fills with what its
        // vector copies wrote there.
        int used = UsedStrings(expected.Tape, expected.Length, expected.Strings);
        Assert.True(expected.Strings.AsSpan(0, used).SequenceEqual(actual.Strings.AsSpan(0, used)), $"{what}: the strings differ");
    }

    /// <summary>The bytes of the string buffer that the strings of the tape use.</summary>
    private static int UsedStrings(ulong[] tape, int length, byte[] strings)
    {
        int used = 0;
        for (int i = 1; i < length; i++)
        {
            byte type = (byte)(tape[i] >> 56);
            if (type is TapeType.String or TapeType.Key)
            {
                used = Math.Max(used, (int)(tape[i] & 0x7FFFFFFF) + StringLength(tape[i], strings));
            }
            else if (type is TapeType.Int64 or TapeType.UInt64 or TapeType.Double)
            {
                i++; // the number's value word
            }
        }
        return used;
    }

    private static int StringLength(ulong word, byte[] strings)
    {
        uint length = (uint)(word >> TapeType.StringLengthShift) & TapeType.LongString;
        return length == TapeType.LongString ? BitConverter.ToInt32(strings, (int)(word & 0x7FFFFFFF) - 4) : (int)length;
    }

    private static (ulong[] Tape, byte[] Strings) Buffers(byte[] json, int n, int extraWords = 0)
        => (new ulong[(int)Math.Min((long)json.Length + 3, 2L * n + 2) + 8 + extraWords], new byte[json.Length + 128]);

    private static (uint[] Index, int Count) Index(byte[] json)
    {
        uint[] idx = new uint[json.Length + Stage1.IndexSlack];
        Assert.Equal(SimdJsonError.None, Stage1.Run<ScalarClassifier>(json, idx, out int n));
        return (idx, n);
    }

    private static (ulong[], byte[], int) RunBuild<TOffsets>(byte[] json)
        where TOffsets : struct, INumberOffsets
    {
        (uint[] idx, int n) = Index(json);
        (ulong[] tape, byte[] strings) = Buffers(json, n);
        Assert.Equal(SimdJsonError.None, TapeBuilder.Build<TOffsets>(json, idx, n, tape, strings, MaxDepth, out int length));
        return (tape, strings, length);
    }

    // The structural characters, as stage 1 writes them for streams.
    private static byte[] Chars(byte[] json, uint[] idx)
    {
        var chars = new byte[idx.Length];
        for (int k = 0; k < idx.Length; k++)
        {
            chars[k] = idx[k] < (uint)json.Length ? json[(int)idx[k]] : (byte)0;
        }
        return chars;
    }

    private static (ulong[], byte[], int) RunBuildNext<TOffsets>(byte[] json)
        where TOffsets : struct, INumberOffsets
    {
        (uint[] idx, int n) = Index(json);
        (ulong[] tape, byte[] strings) = Buffers(json, n, TapeBuilder.BatchWords);
        Assert.Equal(n, TapeBuilder.BuildNext<TOffsets>(json, idx, Chars(json, idx), tape, strings, 0, n, MaxDepth));
        // The root word holds the length of the tape. Without the offsets, the closing root word holds the structural after
        // the document, where the next document of the call would start; Build writes 0 there.
        int length = (int)(uint)tape[0];
        if (!TOffsets.Keep)
        {
            Assert.Equal(TapeType.Make(TapeType.Root, (uint)n), tape[length - 1]);
            tape[length - 1] = TapeType.Make(TapeType.Root, 0);
        }
        return (tape, strings, length);
    }

    private static (ulong[], byte[], int) RunDeferred<TOffsets>(byte[] json, bool avx512)
        where TOffsets : struct, INumberOffsets
    {
        (uint[] idx, int n) = Index(json);
        (ulong[] tape, byte[] strings) = Buffers(json, n);
        Assert.Equal(SimdJsonError.None, TapeBuilder.BuildDeferred(json, idx, n, tape, strings, MaxDepth, out TapeCounts counts));
        if (counts.Numbers != 0)
        {
            ReadOnlySpan<uint> records = idx.AsSpan(0, 2 * counts.Numbers);
            Assert.Equal(SimdJsonError.None, avx512
                ? NumberBatch.Parse<TOffsets>(json, records, tape)
                : NumberBatchAvx2.Parse<TOffsets>(json, records, tape));
        }
        return (tape, strings, counts.TapeLength);
    }
}
