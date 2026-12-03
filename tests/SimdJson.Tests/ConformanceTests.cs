using System.Text;
using System.Text.Json;
using SimdJson.Internal;

namespace SimdJson.Tests;

public class ConformanceTests
{
    public static TheoryData<string> TestSuiteFiles
    {
        get
        {
            var data = new TheoryData<string>();
            if (TestData.Available)
            {
                foreach (string file in Directory.GetFiles(TestData.JsonTestSuite, "*.json").Select(Path.GetFileName).Order()!)
                {
                    data.Add(file!);
                }
            }
            return data;
        }
    }

    public static TheoryData<string> ExampleFiles
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (string file in TestData.ExampleFiles)
            {
                data.Add(file);
            }
            return data;
        }
    }

    /// <summary>JSONTestSuite: y_ must be accepted, n_ rejected, i_ (implementation-defined) must not crash.</summary>
    [Theory]
    [MemberData(nameof(TestSuiteFiles))]
    public void JsonTestSuite(string file)
    {
        byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonTestSuite, file));
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            SimdJsonError error = parser.TryParse(json, out SimdJsonDocument doc);
            if (file.StartsWith("y_", StringComparison.Ordinal))
            {
                Assert.True(error == SimdJsonError.None, $"{kernel}: {file} rejected with {error}");
                using var expected = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2048 });
                DomComparer.AssertEqual(doc.Root, expected.RootElement);
            }
            else if (file.StartsWith("n_", StringComparison.Ordinal))
            {
                Assert.True(error != SimdJsonError.None, $"{kernel}: {file} accepted");
            }
            else if (error == SimdJsonError.None)
            {
                _ = doc.Root.ToJsonString();
            }
        }
    }

    /// <summary>Real-world files: same tree as System.Text.Json, with every kernel.</summary>
    [Theory]
    [MemberData(nameof(ExampleFiles))]
    public void Matches_System_Text_Json_on_real_files(string file)
    {
        byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file));
        using var expected = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2048 });
        foreach (SimdJsonImplementation kernel in Kernels.Supported)
        {
            var parser = new SimdJsonParser(kernel);
            SimdJsonDocument doc = parser.Parse(json);
            DomComparer.AssertEqual(doc.Root, expected.RootElement);
            Assert.True(doc.TapeWordCount <= json.Length + 3);
        }
    }

    [Fact]
    public void Data_directory_is_available()
    {
        Assert.True(TestData.Available, $"Test data not found in '{TestData.Directory}' (set SIMDJSON_DATA_DIR or -p:SimdJsonDataDir=...).");
    }

    /// <summary>Random valid documents: identical results with every kernel and with System.Text.Json.</summary>
    [Fact]
    public void Random_documents_match_System_Text_Json()
    {
        var parsers = Kernels.Supported.Select(k => new SimdJsonParser(k)).ToArray();
        var random = new RandomJson(12345);
        for (int i = 0; i < 3000; i++)
        {
            byte[] json = random.Document(maxDepth: 1 + i % 6, maxWidth: 1 + i % 10);
            using var expected = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2048 });
            foreach (SimdJsonParser parser in parsers)
            {
                SimdJsonError error = parser.TryParse(json, out SimdJsonDocument doc);
                Assert.True(error == SimdJsonError.None, $"{parser.Implementation}: {error} on {Encoding.UTF8.GetString(json)}");
                DomComparer.AssertEqual(doc.Root, expected.RootElement);
                Assert.True(doc.TapeWordCount <= json.Length + 3);
            }
        }
    }

    /// <summary>
    /// Mutation fuzzing: corrupt valid documents byte by byte. All kernels must agree on success and on the result,
    /// and anything accepted must be accepted by System.Text.Json with the same value.
    /// </summary>
    [Fact]
    public void Mutated_documents_agree_across_kernels_and_with_System_Text_Json()
    {
        var parsers = Kernels.Supported.Select(k => new SimdJsonParser(k)).ToArray();
        var random = new RandomJson(999);
        var rng = new Random(4242);
        byte[] interesting = "{}[]:,\"\\ \t\n\r0123456789-+.eEtrufalsn"u8.ToArray();
        int accepted = 0;

        for (int i = 0; i < 20000; i++)
        {
            byte[] json = random.Document(maxDepth: 1 + i % 4, maxWidth: 1 + i % 5);
            int mutations = 1 + rng.Next(3);
            for (int m = 0; m < mutations; m++)
            {
                int pos = rng.Next(json.Length);
                json[pos] = rng.Next(4) switch
                {
                    0 => (byte)rng.Next(256),
                    _ => interesting[rng.Next(interesting.Length)],
                };
            }

            string? reference = null;
            SimdJsonError referenceError = SimdJsonError.None;
            foreach (SimdJsonParser parser in parsers)
            {
                SimdJsonError error = parser.TryParse(json, out SimdJsonDocument doc);
                string? result = error == SimdJsonError.None ? doc.Root.ToJsonString() : null;
                if (parser == parsers[0])
                {
                    reference = result;
                    referenceError = error;
                }
                else
                {
                    Assert.True((error == SimdJsonError.None) == (referenceError == SimdJsonError.None),
                        $"{parser.Implementation}: {error} vs {parsers[0].Implementation}: {referenceError} on {Convert.ToHexString(json)}");
                    Assert.Equal(reference, result);
                }
            }

            if (referenceError == SimdJsonError.None)
            {
                accepted++;
                using var expected = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2048 });
                parsers[0].TryParse(json, out SimdJsonDocument doc);
                DomComparer.AssertEqual(doc.Root, expected.RootElement);
            }
        }

        Assert.True(accepted > 100, $"only {accepted} mutated documents were valid");
    }

    /// <summary>Stage 1 of every SIMD kernel produces exactly the structural indices of the scalar kernel.</summary>
    [Fact]
    public void Structural_indices_match_scalar_kernel()
    {
        var rng = new Random(77);
        // Characters that stress escapes, quotes, whitespace and operators; 0x0C/0x1A are excluded because
        // the x86 kernels treat them as operators (they are rejected in stage 2 either way).
        byte[] alphabet = "\\\\\\\\\"\"\"\"   \t\n\r{}[]:,abc123-.eé"u8.ToArray();
        // Operator-dense inputs reach 64 structurals per block (every flattening branch, compress included).
        byte[] operators = "{}[]:,"u8.ToArray();
        var lengths = new[] { 1, 2, 15, 16, 17, 31, 32, 33, 63, 64, 65, 127, 128, 129, 191, 192, 193, 500, 1000 };
        uint[] expected = new uint[1000 + Stage1.IndexSlack];
        uint[] actual = new uint[1000 + Stage1.IndexSlack];

        for (int iteration = 0; iteration < 6000; iteration++)
        {
            int len = lengths[iteration % lengths.Length];
            byte[] source = iteration % 3 == 2 ? operators : alphabet;
            byte[] input = new byte[len];
            for (int i = 0; i < len; i++)
            {
                input[i] = source[rng.Next(source.Length)];
            }

            SimdJsonError expectedError = Stage1.Run(new ScalarClassifier(true), input, expected, out int expectedCount);
            foreach (SimdJsonImplementation kernel in Kernels.Supported)
            {
                int count;
                SimdJsonError error = kernel switch
                {
                    SimdJsonImplementation.Avx512 => Stage1.Run(new Avx512Classifier(), input, actual, out count),
                    SimdJsonImplementation.Avx2 => Stage1.Run(new Avx2Classifier(), input, actual, out count),
                    SimdJsonImplementation.Vector128 => Stage1.Run(new Vector128Classifier(), input, actual, out count),
                    _ => Stage1.Run(new ScalarClassifier(true), input, actual, out count),
                };
                // The alphabet contains "é" split arbitrarily, so UTF-8 errors are expected; compare the rest.
                if (error != SimdJsonError.Utf8Error)
                {
                    Assert.True(expectedError == error, $"{kernel}: {error} vs {expectedError}");
                }
                Assert.Equal(expectedCount, count);
                Assert.True(expected.AsSpan(0, count).SequenceEqual(actual.AsSpan(0, count)), $"{kernel}: indices differ for {Encoding.UTF8.GetString(input)}");
            }
        }
    }

    /// <summary>The SIMD UTF-8 validation agrees with <see cref="System.Text.Unicode.Utf8.IsValid"/>.</summary>
    [Fact]
    public void Utf8_validation_matches_the_BCL()
    {
        var rng = new Random(2024);
        var parsers = Kernels.Supported.Select(k => new SimdJsonParser(k)).ToArray();
        byte[][] pieces =
        [
            "a"u8.ToArray(), "é"u8.ToArray(), "€"u8.ToArray(), "😀"u8.ToArray(),
            [0x80], [0xBF], [0xC0], [0xC1], [0xC2], [0xDF], [0xE0], [0xE0, 0x80], [0xE0, 0xA0], [0xED], [0xED, 0xA0],
            [0xEF], [0xF0], [0xF0, 0x80], [0xF0, 0x90], [0xF4], [0xF4, 0x90], [0xF5], [0xFF],
        ];

        for (int i = 0; i < 20000; i++)
        {
            var body = new List<byte>();
            int target = rng.Next(10) == 0 ? rng.Next(300) : rng.Next(70);
            while (body.Count < target)
            {
                byte[] piece = pieces[rng.Next(pieces.Length)];
                if (rng.Next(3) != 0)
                {
                    piece = pieces[rng.Next(4)]; // mostly valid text
                }
                body.AddRange(piece);
            }

            byte[] json = [(byte)'"', .. body, (byte)'"'];
            bool valid = System.Text.Unicode.Utf8.IsValid(json);
            foreach (SimdJsonParser parser in parsers)
            {
                SimdJsonError error = parser.TryParse(json, out SimdJsonDocument doc);
                Assert.True(valid == (error != SimdJsonError.Utf8Error), $"{parser.Implementation}: {error} on {Convert.ToHexString(json)}");
                if (valid)
                {
                    Assert.Equal(SimdJsonError.None, error);
                    Assert.True(doc.Root.GetUtf8String().SequenceEqual(body.ToArray()));
                }
            }
        }
    }
}
