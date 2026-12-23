using System.Globalization;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// The tape builder exists four times: <see cref="TapeBuilder.Build{TOffsets}"/>, <see cref="TapeBuilder.BuildDeferred"/>
/// (numbers parsed afterwards by a batch), <see cref="TapeBuilder.BuildNext{TOffsets}"/> (the documents of a stream) and
/// <see cref="TapeBuilder.BuildInPlace"/> (strings left in the copy of the input), copies of one state machine kept apart
/// for the register allocator. These tests run the four on the same documents and compare the tapes word for word, and the
/// strings byte for byte, so that a fix made to one copy and not to the others fails here.
/// </summary>
public class TapeBuilderCopiesTests
{
    private const int MaxDepth = 1024;

    [Fact]
    public void The_builders_write_the_same_tape_for_random_documents()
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
    public void The_builders_write_the_same_tape_for_number_heavy_documents()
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
    public void The_builders_write_the_same_tape_for_the_reference_files()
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

    /// <summary>Both know the end of the document and check the same things in the same order: the error codes are equal.</summary>
    [Fact]
    public void Build_and_BuildInPlace_report_the_same_errors()
    {
        var random = new RandomJson(81);
        var mutate = new Random(82);
        byte[] alphabet = "{}[],:\"\\0123456789.-+eE tfnaluxr"u8.ToArray();
        var seen = new Dictionary<SimdJsonError, int>();
        for (int i = 0; i < 12000; i++)
        {
            byte[] json = random.Document(maxDepth: 1 + i % 5, maxWidth: 1 + i % 8);
            for (int k = i % 3; k >= 0; k--)
            {
                json[mutate.Next(json.Length)] = alphabet[mutate.Next(alphabet.Length)];
            }
            int maxDepth = i % 7 == 0 ? 2 : MaxDepth;
            uint[] idx = new uint[json.Length + Stage1.IndexSlack];
            if (Stage1.Run<ScalarClassifier>(json, idx, out int n) != SimdJsonError.None || json[(int)idx[0]] is not ((byte)'{' or (byte)'['))
            {
                continue; // stage 2 does not see it
            }
            (ulong[] tape, byte[] strings) = Buffers(json, n);
            SimdJsonError expected = TapeBuilder.Build<NoNumberOffsets>(json, idx, n, tape, strings, maxDepth, out int length);
            (SimdJsonError error, ulong[] inPlace, InPlaceState state) = RunBuildInPlace(json, maxDepth);
            string text = $"#{i}: {Encoding.UTF8.GetString(json)}";
            Assert.True(expected == error, $"Build {expected}, BuildInPlace {error}, {text}");
            seen[error] = seen.GetValueOrDefault(error) + 1;
            if (error == SimdJsonError.None)
            {
                AssertSameInPlace((tape, strings, length), inPlace, state, text);
            }
        }
        foreach (SimdJsonError error in new[] { SimdJsonError.None, SimdJsonError.InvalidStructure, SimdJsonError.InvalidEscape,
            SimdJsonError.InvalidNumber, SimdJsonError.DepthExceeded, SimdJsonError.IncompleteArrayOrObject, SimdJsonError.TrailingContent })
        {
            Assert.True(seen.GetValueOrDefault(error) > 5, $"{error}: {seen.GetValueOrDefault(error)}");
        }
    }

    /// <summary>Builds <paramref name="json"/> with each copy, with and without number offsets, and compares the results.</summary>
    private static void Compare(byte[] json, string name)
    {
        (SimdJsonError error, ulong[] inPlace, InPlaceState state) = RunBuildInPlace(json, MaxDepth);
        Assert.Equal(SimdJsonError.None, error);
        AssertSameInPlace(RunBuild<NoNumberOffsets>(json), inPlace, state, $"{name}, BuildInPlace");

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

    /// <summary>The same words, and for the strings, whose offsets differ, the same type, length and bytes.</summary>
    private static void AssertSameInPlace((ulong[] Tape, byte[] Strings, int Length) expected, ulong[] tape, InPlaceState state, string what)
    {
        Assert.True(expected.Length == state.TapeLength, $"{what}: tape length {state.TapeLength}, expected {expected.Length}");
        for (int i = 0; i < expected.Length; i++)
        {
            ulong word = expected.Tape[i], actual = tape[i];
            byte type = (byte)(word >> 56);
            bool isString = type is TapeType.String or TapeType.Key;
            Assert.True(isString ? (word >> TapeType.StringLengthShift) == (actual >> TapeType.StringLengthShift) : word == actual,
                $"{what}: tape word {i} is 0x{actual:X16}, expected 0x{word:X16}");
            if (isString)
            {
                int length = StringLength(word, expected.Strings);
                Assert.True(expected.Strings.AsSpan((int)(word & 0x7FFFFFFF), length).SequenceEqual(state.Strings.AsSpan((int)(actual & 0x7FFFFFFF), length)),
                    $"{what}: string {i} differs");
            }
            else if (type is TapeType.Int64 or TapeType.UInt64 or TapeType.Double)
            {
                i++;
                Assert.True(expected.Tape[i] == tape[i], $"{what}: number {i} is 0x{tape[i]:X16}, expected 0x{expected.Tape[i]:X16}");
            }
        }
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

    private static (SimdJsonError Error, ulong[] Tape, InPlaceState State) RunBuildInPlace(byte[] json, int maxDepth)
    {
        uint[] idx = new uint[json.Length + Stage1.IndexSlack];
        var state = new InPlaceState { MaxDepth = maxDepth, Strings = new byte[json.Length + 128], Escapes = new ulong[(json.Length + 63) / 64] };
        state.Reset(state.Escapes.Length);
        Assert.Equal(SimdJsonError.None, Stage1.RunWithCopy<ScalarClassifier>(json, idx, state.Strings, state.Escapes, out int n, out _));
        ulong[] tape = Buffers(json, n).Tape;
        // What the parser checks before and after, for one document.
        if (json[(int)idx[n - 1]] != json[(int)idx[0]] + 2)
        {
            return (SimdJsonError.IncompleteArrayOrObject, tape, state);
        }
        state.Bound = n;
        int end = TapeBuilder.BuildInPlace(json, idx, tape, state);
        if (end != n)
        {
            return (end < 0 ? (SimdJsonError)(-end) : SimdJsonError.TrailingContent, tape, state);
        }
        Assert.Equal(TapeType.Make(TapeType.Root, (uint)n), tape[state.TapeLength - 1]);
        tape[state.TapeLength - 1] = TapeType.Make(TapeType.Root, 0);
        return (SimdJsonError.None, tape, state);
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
