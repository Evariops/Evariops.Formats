using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>
/// Differential tests against System.Text.Json: real files into typed models on every kernel, corpora of edge cases for
/// every scalar type (both accept with the same value, or both reject), random instances and mutated documents.
/// </summary>
public class ParityTests
{
    private static readonly JsonSerializerOptions Snake = SerializationTests.Stj(JsonNamingPolicy.SnakeCaseLower);
    private static readonly JsonSerializerOptions Camel = SerializationTests.Stj(JsonNamingPolicy.CamelCase);
    private static readonly JsonSerializerOptions Plain = SerializationTests.Stj();

    /// <summary>For comparing values: also writes the infinities that a float beyond its range reads as.</summary>
    private static readonly JsonSerializerOptions Compare = new(SerializationTests.Stj())
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    // ------------------------------------------------------------------ reference files

    [Fact]
    public void Reference_files_read_into_the_same_objects_on_every_kernel()
    {
        TestData.Require();
        Check<TwitterRoot>("twitter.json", Snake);
        Check<CitmCatalog>("citm_catalog.json", Camel);
        Check<FeatureCollection>("canada.json", Camel);

        static void Check<T>(string file, JsonSerializerOptions options)
            where T : ISimdJsonSerializable<T>
        {
            byte[] json = File.ReadAllBytes(Path.Combine(TestData.JsonExamples, file));
            string expected = JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(json, options), options);
            foreach (SimdJsonImplementation kernel in Kernels.Supported)
            {
                var parser = new SimdJsonParser(kernel);
                T? value = parser.Deserialize<T>(json);
                Assert.Equal(expected, JsonSerializer.Serialize(value, options));

                // Written back: System.Text.Json reads the same objects from it.
                byte[] written = new SimdJsonSerializer().Serialize(value).ToArray();
                Assert.Equal(expected, JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(written, options), options));
            }
        }
    }

    // ------------------------------------------------------------------ scalars: both accept with the same value, or both reject

    private static readonly string[] Numbers =
    [
        "0", "-0", "1", "-1", "7", "127", "128", "-128", "-129", "255", "256", "32767", "32768", "-32768", "-32769", "65535",
        "65536", "2147483647", "2147483648", "-2147483648", "-2147483649", "4294967295", "4294967296", "9223372036854775807",
        "9223372036854775808", "-9223372036854775808", "-9223372036854775809", "18446744073709551615", "18446744073709551616",
        "1.0", "1.5", "-1.5", "0.1", "-0.0", "1e2", "1E2", "1e+2", "1e-2", "100e-2", "12.50", "0.30000000000000004",
        "123456789012345678901234567890", "79228162514264337593543950335", "79228162514264337593543950336",
        "-79228162514264337593543950335", "7.9228162514264337593543950335e28", "1e28", "1e29", "1e-28", "1e-29", "1e-30",
        "0.0000000000000000000000000001", "0.00000000000000000000000000001", "1.23456789012345678901234567890",
        "3.4028235e38", "3.4028236e38", "3.40282356779733661637539395458142568448e38", "3.40282356779733661637539395458142568447e38",
        "1e39", "-1e39", "1.00000005960464477539062500", "1.0000000596046448", "1.00000005960464477539062501",
        "16777217", "16777219", "9007199254740993", "1.401298464324817e-45", "7e-46", "8e-46", "1e-50", "0.000001",
        "1.7976931348623157e308", "2.2250738585072014e-308", "4.9e-324", "2e-324", "1e-320", "123456789", "1e15", "1e16",
        "1e21", "1e22", "1e23", "5e-324", "0.1e1", "10000000000000000000000",
    ];

    private static readonly string[] Targets = ["Byte", "SByte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "Decimal"];

    [Fact]
    public void Numbers_convert_as_System_Text_Json_converts_them()
    {
        var random = new Random(7);
        var corpus = new List<string>(Numbers);
        for (int i = 0; i < 2000; i++)
        {
            corpus.Add((random.NextDouble() * Math.Pow(10, random.Next(-30, 30)) * (random.Next(2) == 0 ? -1 : 1)).ToString("R", CultureInfo.InvariantCulture));
            corpus.Add(random.NextInt64().ToString(CultureInfo.InvariantCulture));
            corpus.Add(((decimal)random.NextDouble() * random.Next(1, 100000)).ToString(CultureInfo.InvariantCulture));
            corpus.Add(BitConverter.Int32BitsToSingle(random.Next()).ToString("R", CultureInfo.InvariantCulture).Replace("∞", "1e39", StringComparison.Ordinal));
        }
        var parsers = Kernels.Supported.Select(k => new SimdJsonParser(k)).ToArray();
        foreach (string number in corpus)
        {
            if (number.Contains("NaN", StringComparison.Ordinal) || number.Contains('∞'))
            {
                continue;
            }
            foreach (string target in Targets)
            {
                byte[] json = Encoding.UTF8.GetBytes($"{{\"{target}\":{number}}}");
                (bool ok, object? value) expected = Stj(json, target);
                foreach (SimdJsonParser parser in parsers)
                {
                    (bool ok, object? value) actual = Ours(parser, json, target);
                    Assert.True(expected.ok == actual.ok, $"{target} {number}: System.Text.Json {(expected.ok ? "reads " + Show(expected.value) : "rejects it")}, SimdJson {(actual.ok ? "reads " + Show(actual.value) : "rejects it")} ({parser.Implementation})");
                    if (expected.ok)
                    {
                        Assert.True(Show(expected.value) == Show(actual.value), $"{target} {number}: {Show(expected.value)} != {Show(actual.value)} ({parser.Implementation})");
                    }
                }
            }
        }

        static (bool, object?) Stj(byte[] json, string target)
        {
            try
            {
                return (true, Field(JsonSerializer.Deserialize<Primitives>(json, Plain)!, target));
            }
            catch (JsonException)
            {
                return (false, null);
            }
        }

        static (bool, object?) Ours(SimdJsonParser parser, byte[] json, string target)
            => parser.TryDeserialize(json, out Primitives? value) == SimdJsonError.None ? (true, Field(value!, target)) : (false, null);

        static object? Field(Primitives p, string target) => typeof(Primitives).GetProperty(target)!.GetValue(p);

        // Bits for floats (so -0 and 0 differ), the scale for decimals (12.50 and 12.5 differ).
        static string Show(object? value) => value switch
        {
            float f => $"{f.ToString("R", CultureInfo.InvariantCulture)} ({BitConverter.SingleToInt32Bits(f):X8})",
            double d => $"{d.ToString("R", CultureInfo.InvariantCulture)} ({BitConverter.DoubleToInt64Bits(d):X16})",
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
        };
    }

    private static readonly (string Target, string[] Values)[] Strings =
    [
        ("DateTime", [
            "2024-01-15", "2024-01-15T10:30", "2024-01-15T10:30:45", "2024-01-15T10:30:45.1", "2024-01-15T10:30:45.1234567",
            "2024-01-15T10:30:45.12345678", "2024-01-15T10:30:45.1234567890123456", "2024-01-15T10:30:45.12345678901234567",
            "2024-01-15T10:30:45Z", "2024-01-15T10:30:45.5Z", "2024-01-15T10:30Z", "2024-01-15T10:30:45+02:00",
            "2024-01-15T10:30:45-05:30", "2024-01-15T10:30:45+14:00", "2024-01-15T10:30:45+14:01", "2024-01-15T10:30:45+15:00",
            "2024-01-15T10:30:45+02", "2024-01-15T10:30:45+2", "2024-01-15T10:30:45+0200", "2024-01-15 10:30:45",
            "2024-01-15t10:30:45", "2024-01-15T10:30:45z", "2024-02-29", "2023-02-29", "2024-13-01", "2024-00-10", "2024-01-00",
            "2024-01-32", "0000-01-01", "0001-01-01", "9999-12-31T23:59:59.9999999", "9999-12-31T23:59:59.9999999+01:00",
            "0001-01-01T00:00:00-01:00", "2024-01-15T24:00:00", "2024-01-15T24:00", "2024-01-15T24:00:00.0000001", "2024-01-15T24:00Z", "2024-01-15T24:00+01:00", "9999-12-31T24:00", "2023-12-31T24:00:00Z", "2024-01-15T23:60", "2024-01-15T23:59:60", "2024-1-15",
            "24-01-15", "2024/01/15", "2024-01-15T10", "2024-01-15T10:30:45.", "2024-01-15T10:30:45.Z", " 2024-01-15",
            "2024-01-15 ", "", "x", "2024-01-15T10:30:45.123+01:00", "2024-01-15T10:30:45.000Z", "１９９９-01-01",
        ]),
        ("DateTimeOffset", [
            "2024-01-15", "2024-01-15T10:30:45", "2024-01-15T10:30:45Z", "2024-01-15T10:30:45+02:00", "2024-01-15T10:30:45-14:00",
            "0001-01-01T00:00:00+01:00", "9999-12-31T23:59:59-01:00", "2024-01-15T10:30:45.123456789-03:30", "2024-01-15T10:30+05",
        ]),
        ("DateOnly", ["2024-01-15", "2024-02-30", "2024-01-15T00:00", "0001-01-01", "9999-12-31", "2024-1-1", "20240115", ""]),
        ("TimeOnly", [
            "10:30", "10:30:45", "10:30:45.1234567", "23:59:59.9999999", "00:00", "24:00", "1:2", "1:02:03", "10:30:45.12345678",
            "1.02:03:04", "-10:30", "10", "10:60", " 10:30", "10:30:45.", "10:30:45.1234567Z", "0:0:0",
        ]),
        ("TimeSpan", [
            "10:30", "10:30:45", "1.02:03:04", "1.02:03:04.5", "-1.02:03:04", "10675199.02:48:05.4775807", "10675199.02:48:05.4775808",
            "-10675199.02:48:05.4775808", "1", "1.5", "00:00:00", "24:00:00", "1:60:00", " 10:30", "10:30:45.12345678", "+10:30", "P1D",
        ]),
        ("Guid", [
            "00000000-0000-0000-0000-000000000000", "0123abcd-4567-89ef-0123-456789ABCDEF", "{00000000-0000-0000-0000-000000000000}",
            "00000000000000000000000000000000", "00000000-0000-0000-0000-00000000000", "00000000-0000-0000-0000-0000000000000",
            "g0000000-0000-0000-0000-000000000000", " 00000000-0000-0000-0000-000000000000",
        ]),
        ("Char", ["a", "é", "日", "", "ab", "\\ud83d\\ude00", "\\u0000", "\\\""]),
        ("Bytes", ["", "AQID", "AQIDBA==", "AQIDBA", "AQID BA==", "AQ ID", "AQID\\nBA==", "!!!!", "AQIDBA=", "AQIDBA===", "_-_-"]),
        ("Uri", ["https://example.com/a?b=c#d", "relative/path", "", "http://[::1]:80/", "not a uri at all", "\\u0000"]),
        ("Color", ["Red", "red", "Blue"]),
        ("ColorName", ["Red", "red", "RED", " Green ", "1", "-1", "42", "Red, Blue", "Red,Green", "Purple", "", "0x1", "1.5"]),
        ("Shade", ["Light", "light", "Dark", "very-dark", "VERY-DARK", "VeryDark", "Default", "1", "3", "200", "Light, Dark", "x"]),
    ];

    [Fact]
    public void Strings_convert_as_System_Text_Json_converts_them()
    {
        var parser = new SimdJsonParser();
        foreach ((string target, string[] values) in Strings)
        {
            foreach (string text in values)
            {
                byte[] json = Encoding.UTF8.GetBytes($"{{\"{target}\":\"{text}\"}}");
                Check(json, $"\"{text}\"");
            }
        }
        // Enums also read numbers; strings refuse them.
        foreach (string json in new[] { "{\"Shade\":3}", "{\"Shade\":256}", "{\"ColorName\":2}", "{\"Color\":1}", "{\"Color\":1.5}", "{\"Color\":\"1\"}", "{\"String\":1}", "{\"Char\":1}", "{\"Guid\":null}", "{\"Uri\":null}", "{\"Bytes\":null}", "{\"Boolean\":0}", "{\"Boolean\":\"true\"}" })
        {
            Check(Encoding.UTF8.GetBytes(json), json);
        }

        void Check(byte[] json, string label)
        {
            string? expected;
            try
            {
                expected = JsonSerializer.Serialize(JsonSerializer.Deserialize<Primitives>(json, Plain), Plain);
            }
            catch (JsonException)
            {
                expected = null;
            }
            SimdJsonError error = parser.TryDeserialize(json, out Primitives? value);
            string? actual = error == SimdJsonError.None ? JsonSerializer.Serialize(value, Plain) : null;
            Assert.True(expected == actual, $"{label}: System.Text.Json {expected ?? "rejects it"}, SimdJson {actual ?? "rejects it (" + error + ")"}");
        }
    }

    [Fact]
    public void Decimals_round_a_29th_digit_as_System_Text_Json()
    {
        foreach (string number in new[] { "1.00000000000000000000000000005", "-1.00000000000000000000000000005", "1.000000000000000000000000000015", "0.000000000000000000000000000005", "1.5e-28", "12.50" })
        {
            byte[] json = Encoding.UTF8.GetBytes("{\"Decimal\":" + number + "}");
            decimal expected = JsonSerializer.Deserialize<Primitives>(json)!.Decimal;
            decimal actual = new SimdJsonParser().Deserialize<Primitives>(json)!.Decimal;
            Assert.Equal(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), actual.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Times_accept_the_lengths_System_Text_Json_accepts()
    {
        var parser = new SimdJsonParser();
        foreach ((string text, bool timeOnly) in new[]
        {
            ("019:43:33.7000414", true), (new string('0', 91) + "19:43", true), (new string('0', 92) + "19:43", true),
            (new string('0', 148) + "01:02:03", false), (new string('0', 149) + "01:02:03", false), ("00000001.02:03:04.1234567", false),
        })
        {
            byte[] json = Encoding.UTF8.GetBytes(timeOnly ? "{\"TimeOnly\":\"" + text + "\"}" : "{\"TimeSpan\":\"" + text + "\"}");
            Primitives? expected = null;
            try
            {
                expected = JsonSerializer.Deserialize<Primitives>(json);
            }
            catch (JsonException)
            {
            }
            SimdJsonError error = parser.TryDeserialize(json, out Primitives? actual);
            Assert.True((expected is null) == (error != SimdJsonError.None), $"{text.Length} characters: System.Text.Json {(expected is null ? "refuses" : "accepts")}, SimdJson {error}");
            if (expected is not null)
            {
                Assert.Equal(timeOnly ? (object)expected.TimeOnly : expected.TimeSpan, timeOnly ? actual!.TimeOnly : actual!.TimeSpan);
            }
        }
    }

    // ------------------------------------------------------------------ random instances

    [Fact]
    public void Random_instances_write_the_bytes_of_System_Text_Json_and_read_back()
    {
        var random = new Random(42);
        for (int i = 0; i < 300; i++)
        {
            SerializationTests.AssertSameAsStj(RandomPrimitives(random, safeText: true));
            SerializationTests.AssertSameAsStj(RandomCollections(random, safeText: true));
            SerializationTests.AssertSameAsStj(RandomNullables(random, safeText: true));
        }
    }

    [Fact]
    public void Random_instances_with_any_text_round_trip_through_System_Text_Json()
    {
        // Text that System.Text.Json escapes and SimdJson does not (U+007F to U+009F, U+2028, emoji...): different bytes,
        // the same values.
        var random = new Random(43);
        var parser = new SimdJsonParser();
        for (int i = 0; i < 300; i++)
        {
            RoundTrip(RandomPrimitives(random, safeText: false), parser);
            RoundTrip(RandomCollections(random, safeText: false), parser);
        }

        static void RoundTrip<T>(T value, SimdJsonParser parser)
            where T : ISimdJsonSerializable<T>
        {
            string expected = JsonSerializer.Serialize(value, Plain);
            byte[] ours = SimdJsonSerializer.SerializeToUtf8Bytes(value);
            Assert.Equal(expected, JsonSerializer.Serialize(JsonSerializer.Deserialize<T>(ours, Plain), Plain));
            Assert.Equal(expected, JsonSerializer.Serialize(parser.Deserialize<T>(ours), Plain));
        }
    }

    // ------------------------------------------------------------------ mutated documents

    [Fact]
    public void Mutated_documents_are_rejected_or_read_as_System_Text_Json_reads_them()
    {
        var random = new Random(44);
        var parser = new SimdJsonParser();
        var options = new JsonSerializerOptions(Plain) { MaxDepth = 1024 };
        byte[] alphabet = "{}[],:\"\\0123456789.-+eE tfnaluxr"u8.ToArray();
        int bothAccept = 0;
        for (int round = 0; round < 3000; round++)
        {
            byte[] json = round % 2 == 0
                ? SimdJsonSerializer.SerializeToUtf8Bytes(RandomCollections(random, safeText: true))
                : SimdJsonSerializer.SerializeToUtf8Bytes(RandomPrimitives(random, safeText: true));
            int mutations = 1 + random.Next(3);
            for (int m = 0; m < mutations; m++)
            {
                json[random.Next(json.Length)] = alphabet[random.Next(alphabet.Length)];
            }

            string? expected;
            try
            {
                expected = round % 2 == 0
                    ? JsonSerializer.Serialize(JsonSerializer.Deserialize<Collections>(json, options), Compare)
                    : JsonSerializer.Serialize(JsonSerializer.Deserialize<Primitives>(json, options), Compare);
            }
            catch (JsonException)
            {
                expected = null;
            }
            SimdJsonError error;
            string? actual = null;
            if (round % 2 == 0)
            {
                error = parser.TryDeserialize(json, out Collections? c);
                if (error == SimdJsonError.None)
                {
                    actual = JsonSerializer.Serialize(c, Compare);
                }
            }
            else
            {
                error = parser.TryDeserialize(json, out Primitives? p);
                if (error == SimdJsonError.None)
                {
                    actual = JsonSerializer.Serialize(p, Compare);
                }
            }
            // SimdJson is stricter, as documented: it validates the whole document, also the values of properties the type
            // does not have, which System.Text.Json skips (invalid UTF-8), and it rejects lone surrogates and numbers
            // beyond the double range anywhere.
            if (expected is not null && actual is null
                && error is SimdJsonError.InvalidEscape or SimdJsonError.InvalidNumber or SimdJsonError.InvalidUtf8)
            {
                continue;
            }
            Assert.True(expected == actual, $"{Encoding.UTF8.GetString(json)}: System.Text.Json {expected ?? "rejects it"}, SimdJson {actual ?? "rejects it (" + error + ")"}");
            if (actual is not null)
            {
                bothAccept++;
            }
        }
        Assert.True(bothAccept > 100, $"only {bothAccept} mutated documents were valid");
    }

    // ------------------------------------------------------------------ generators

    private const string SafeChars = "abcXYZ019 ~!éè日本";

    private static string RandomText(Random random, bool safe)
    {
        int length = random.Next(0, 12);
        var text = new StringBuilder();
        for (int i = 0; i < length; i++)
        {
            int kind = random.Next(10);
            text.Append(kind switch
            {
                0 => (char)random.Next(0, 0x20),         // control characters: escaped by both
                1 => "\"\\/"[random.Next(3)],
                2 => (char)random.Next(0xE0, 0x17F),     // Latin-1 supplement and extended
                3 => (char)random.Next(0x4E00, 0x4F00),  // CJK
                4 when !safe => (char)random.Next(0x7F, 0xA0),
                5 when !safe => "😀𝄞"[random.Next(2) * 2] + (random.Next(2) == 0 ? "\uDE00" : "\uDD1E"),
                6 when !safe => (char)0x2028,
                _ => (char)random.Next(0x20, 0x7F),
            });
        }
        string result = text.ToString();
        // Only well-formed UTF-16 (a stray surrogate is written as U+FFFD by both, but cannot be compared after reading).
        return safe ? result.Replace("<", "").Replace(">", "").Replace("&", "").Replace("'", "").Replace("+", "").Replace("`", "") : result.Normalize();
    }

    private static Primitives RandomPrimitives(Random random, bool safeText) => new()
    {
        Boolean = random.Next(2) == 0,
        Byte = (byte)random.Next(256),
        SByte = (sbyte)random.Next(-128, 128),
        Int16 = (short)random.Next(short.MinValue, short.MaxValue + 1),
        UInt16 = (ushort)random.Next(ushort.MaxValue + 1),
        Int32 = random.Next(int.MinValue, int.MaxValue),
        UInt32 = (uint)random.NextInt64(uint.MaxValue),
        Int64 = random.NextInt64(long.MinValue, long.MaxValue),
        UInt64 = (ulong)random.NextInt64() * 2,
        Single = BitConverter.Int32BitsToSingle(random.Next()) is float f && float.IsFinite(f) ? f : 1.5f,
        Double = BitConverter.Int64BitsToDouble(random.NextInt64()) is double d && double.IsFinite(d) ? d : 2.5,
        Decimal = new decimal(random.Next(), random.Next(), random.Next(), random.Next(2) == 0, (byte)random.Next(29)),
        Char = safeText ? SafeChars[random.Next(SafeChars.Length)] : (char)random.Next(0x20, 0xD7FF),
        String = random.Next(5) == 0 ? null : RandomText(random, safeText),
        DateTime = new DateTime(random.NextInt64(DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), (DateTimeKind)random.Next(2) == DateTimeKind.Unspecified ? DateTimeKind.Unspecified : DateTimeKind.Utc),
        DateTimeOffset = new DateTimeOffset(random.NextInt64(DateTime.MinValue.Ticks + TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay), TimeSpan.FromMinutes(random.Next(-14 * 60, 14 * 60 + 1))),
        DateOnly = DateOnly.FromDayNumber(random.Next(DateOnly.MaxValue.DayNumber)),
        TimeOnly = new TimeOnly(random.NextInt64(TimeSpan.TicksPerDay)),
        TimeSpan = new TimeSpan(random.NextInt64(long.MinValue + 1, long.MaxValue)),
        Guid = RandomGuid(random),
        Uri = random.Next(3) == 0 ? null : new Uri(random.Next(2) == 0 ? "https://example.com/" + random.Next() : "relative/" + random.Next(), UriKind.RelativeOrAbsolute),
        Bytes = random.Next(4) == 0 ? null : [.. Enumerable.Range(0, random.Next(10)).Select(_ => (byte)random.Next(256))],
        Color = (Color)random.Next(-1, 5),
        Shade = (Shade)random.Next(0, 5),
        Big = random.Next(2) == 0 ? Big.Small : Big.Large,
        ColorName = (Color)random.Next(0, 4),
    };

    private static Guid RandomGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }

    private static Nullables RandomNullables(Random random, bool safeText) => new()
    {
        Int32 = random.Next(2) == 0 ? null : random.Next(),
        Double = random.Next(2) == 0 ? null : random.NextDouble() * 1e10,
        Decimal = random.Next(2) == 0 ? null : (decimal)random.Next() / 100,
        DateTime = random.Next(2) == 0 ? null : new DateTime(random.NextInt64(DateTime.MaxValue.Ticks), DateTimeKind.Utc),
        Guid = random.Next(2) == 0 ? null : RandomGuid(random),
        Color = random.Next(2) == 0 ? null : (Color)random.Next(3),
        Shade = random.Next(2) == 0 ? null : (Shade)random.Next(1, 4),
        Point = random.Next(2) == 0 ? null : new Point { X = random.NextDouble(), Y = -random.NextDouble(), Z = random.Next() },
        String = random.Next(2) == 0 ? null : RandomText(random, safeText),
        Object = random.Next(3) == 0 ? RandomPrimitives(random, safeText) : null,
    };

    private static Collections RandomCollections(Random random, bool safeText)
    {
        List<T>? MaybeList<T>(Func<T> item) => random.Next(5) == 0 ? null : [.. Enumerable.Range(0, random.Next(5)).Select(_ => item())];
        Dictionary<string, T>? MaybeDictionary<T>(Func<T> item)
        {
            if (random.Next(5) == 0)
            {
                return null;
            }
            var dictionary = new Dictionary<string, T>();
            for (int i = random.Next(5); i > 0; i--)
            {
                dictionary[RandomText(random, safeText)] = item();
            }
            return dictionary;
        }
        Point RandomPoint() => new() { X = random.NextDouble() * 100, Y = random.Next(-5, 5), Z = BitConverter.Int64BitsToDouble(random.NextInt64(0x7FEFFFFFFFFFFFFF)) };

        return new Collections
        {
            Array = MaybeList(() => random.Next())?.ToArray(),
            List = MaybeList(() => random.Next(3) == 0 ? null : RandomText(random, safeText)),
            Points = MaybeList(RandomPoint),
            Enumerable = MaybeList(() => random.Next(-100, 100)),
            ReadOnly = MaybeList<int?>(() => random.Next(2) == 0 ? null : random.Next()),
            Colors = MaybeList(() => (Color)random.Next(3)),
            Shades = MaybeList(() => (Shade)random.Next(1, 4)),
            Dictionary = MaybeDictionary(() => random.Next()),
            Strings = MaybeDictionary(() => random.Next(3) == 0 ? null : RandomText(random, safeText)),
            PointsByName = MaybeDictionary(RandomPoint),
            Jagged = MaybeList(() => MaybeList(() => random.Next())?.ToArray() ?? [])?.ToArray(),
            Nested = MaybeList(() => MaybeList(() => random.Next()) ?? []),
            Blobs = MaybeList(() => Enumerable.Range(0, random.Next(4)).Select(_ => (byte)random.Next(256)).ToArray())?.ToArray(),
            Mixed = MaybeDictionary(() => MaybeList<Point?>(() => random.Next(2) == 0 ? null : RandomPoint()) ?? []),
        };
    }
}
