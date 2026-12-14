using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Evariops.Formats.SimdJson.Tests;

internal static class TestData
{
    /// <summary>Data directory: SIMDJSON_DATA_DIR, else the SimdJsonDataDir MSBuild property (.data at the root of the repository by default).</summary>
    public static string Directory { get; } =
        Environment.GetEnvironmentVariable("SIMDJSON_DATA_DIR")
        ?? typeof(TestData).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == "SimdJsonDataDir").Value!;

    public static string JsonExamples => Path.Combine(Directory, "jsonexamples");

    public static string JsonTestSuite => Path.Combine(Directory, "JSONTestSuite", "test_parsing");

    public static bool Available => System.IO.Directory.Exists(JsonExamples) && System.IO.Directory.Exists(JsonTestSuite);

    public static IEnumerable<string> ExampleFiles =>
        Available ? System.IO.Directory.GetFiles(JsonExamples, "*.json").Select(Path.GetFileName).Order()! : [NoData];

    /// <summary>The one case of a theory over the data files when there are none, so that it skips rather than fails.</summary>
    public const string NoData = "(no test data)";

    /// <summary>
    /// Skips the calling test when the data is missing, so that a fresh clone runs the others (fetch the data with
    /// tools/fetch-test-data.sh). Under CI (<c>SIMDJSON_REQUIRE_DATA=1</c>) missing data fails instead: a test cannot
    /// pass there by skipping.
    /// </summary>
    public static void Require()
    {
        if (Available)
        {
            return;
        }
        string message = $"Test data not found in '{Directory}' (run tools/fetch-test-data.sh, then set SIMDJSON_DATA_DIR or -p:SimdJsonDataDir=...).";
        if (Environment.GetEnvironmentVariable("SIMDJSON_REQUIRE_DATA") == "1")
        {
            Assert.Fail(message);
        }
        Assert.Skip(message);
    }
}

internal static class Kernels
{
    public static SimdJsonImplementation[] Supported { get; } =
        Enum.GetValues<SimdJsonImplementation>()
            .Where(k => k != SimdJsonImplementation.Auto && SimdJsonParser.IsSupported(k))
            .ToArray();

    /// <summary>
    /// Names of the supported kernels, one theory case each. Names rather than values: a public test method cannot take
    /// the internal <see cref="SimdJsonImplementation"/> as a parameter.
    /// </summary>
    public static TheoryData<string> All
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (SimdJsonImplementation k in Supported)
            {
                data.Add(k.ToString());
            }
            return data;
        }
    }

    /// <summary>A parser using the kernel named by a case of <see cref="All"/>.</summary>
    public static SimdJsonParser CreateParser(string kernel) => new(Enum.Parse<SimdJsonImplementation>(kernel));
}

internal static class TapeChecks
{
    /// <summary>
    /// Parses <paramref name="utf8Json"/> again with the number offsets kept, as typed reads do, and checks them; checks
    /// first that the plain parse left the number words as they were (no offset).
    /// </summary>
    public static void AssertNumberOffsets(SimdJsonParser parser, byte[] utf8Json)
    {
        AssertNoNumberOffsets(parser);
        Assert.Equal(SimdJsonError.None, parser.TryParseKeepingNumberOffsets(utf8Json, out _));
        AssertNumberOffsets(parser, utf8Json, 1, -1);
    }

    /// <summary>
    /// Asserts that the number words of the last parse hold no input offset (plain parsing), except a root scalar, which
    /// always keeps it (a cold path, with no cost to save).
    /// </summary>
    public static void AssertNoNumberOffsets(SimdJsonParser parser, int start = 1, int end = -1)
    {
        ulong[] tape = parser.Document.Tape;
        if (end < 0)
        {
            end = parser.Document.TapeLength;
        }
        byte root = (byte)(tape[start] >> 56);
        if (root is not ((byte)'{' or (byte)'['))
        {
            return;
        }
        for (int i = start; i < end; i++)
        {
            byte type = (byte)(tape[i] >> 56);
            if (type is (byte)'l' or (byte)'u' or (byte)'d')
            {
                Assert.Equal(0UL, tape[i] & Internal.TapeType.PayloadMask);
                i++;
            }
        }
    }

    /// <summary>
    /// Asserts that every number on the tape of the last parse points to its own text: the type word holds the input
    /// offset of the number's first byte, and the text from there parses to the value on the tape.
    /// </summary>
    public static void AssertNumberOffsets(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, int start, int end)
    {
        ulong[] tape = parser.Document.Tape;
        if (end < 0)
        {
            end = parser.Document.TapeLength;
        }
        for (int i = start; i < end; i++)
        {
            ulong word = tape[i];
            byte type = (byte)(word >> 56);
            if (type is not ((byte)'l' or (byte)'u' or (byte)'d'))
            {
                continue;
            }
            int offset = (int)(word & Internal.TapeType.NumberOffsetMask);
            int length = 0;
            while (offset + length < utf8Json.Length && "+-.0123456789eE"u8.Contains(utf8Json[offset + length]))
            {
                length++;
            }
            ReadOnlySpan<byte> text = utf8Json.Slice(offset, length);
            Assert.True(length > 0 && (text[0] == (byte)'-' || char.IsAsciiDigit((char)text[0])), $"tape {i}: offset {offset} is not the start of a number");
            ulong bits = tape[i + 1];
            switch (type)
            {
                case (byte)'l':
                    Assert.Equal(long.Parse(text, CultureInfo.InvariantCulture), (long)bits);
                    break;
                case (byte)'u':
                    Assert.Equal(ulong.Parse(text, CultureInfo.InvariantCulture), bits);
                    break;
                default:
                    Assert.Equal(BitConverter.DoubleToUInt64Bits(double.Parse(text, CultureInfo.InvariantCulture)), bits);
                    break;
            }
            i++;
        }
    }
}

internal static class DomComparer
{
    /// <summary>Asserts that a SimdJson element and a System.Text.Json element hold the same value.</summary>
    public static void AssertEqual(SimdJsonElement actual, JsonElement expected, string path = "$")
    {
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                Assert.True(actual.ValueKind == SimdJsonValueKind.Object, $"{path}: expected object, got {actual.ValueKind}");
                Assert.True(expected.EnumerateObject().Count() == actual.GetPropertyCount(), $"{path}: property count");
                using (var e = expected.EnumerateObject().GetEnumerator())
                {
                    foreach (SimdJsonProperty property in actual.EnumerateObject())
                    {
                        Assert.True(e.MoveNext());
                        Assert.True(e.Current.Name == property.Name, $"{path}: key '{property.Name}' vs '{e.Current.Name}'");
                        AssertEqual(property.Value, e.Current.Value, path + "." + property.Name);
                    }
                }
                break;
            case JsonValueKind.Array:
                Assert.True(actual.ValueKind == SimdJsonValueKind.Array, $"{path}: expected array, got {actual.ValueKind}");
                Assert.True(expected.GetArrayLength() == actual.GetArrayLength(), $"{path}: array length");
                int i = 0;
                using (var e = expected.EnumerateArray().GetEnumerator())
                {
                    foreach (SimdJsonElement item in actual.EnumerateArray())
                    {
                        Assert.True(e.MoveNext());
                        AssertEqual(item, e.Current, $"{path}[{i++}]");
                    }
                }
                break;
            case JsonValueKind.String:
                Assert.True(actual.ValueKind == SimdJsonValueKind.String, $"{path}: expected string, got {actual.ValueKind}");
                Assert.True(expected.GetString() == actual.GetString(), $"{path}: string value");
                break;
            case JsonValueKind.Number:
                Assert.True(actual.ValueKind == SimdJsonValueKind.Number, $"{path}: expected number, got {actual.ValueKind}");
                switch (actual.NumberType)
                {
                    case SimdJsonNumberType.Int64:
                        Assert.True(expected.TryGetInt64(out long l), $"{path}: {expected.GetRawText()} should be an int64");
                        Assert.Equal(l, actual.GetInt64());
                        break;
                    case SimdJsonNumberType.UInt64:
                        Assert.True(expected.TryGetUInt64(out ulong u), $"{path}: {expected.GetRawText()} should be a uint64");
                        Assert.Equal(u, actual.GetUInt64());
                        break;
                    default:
                        double d = double.Parse(expected.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);
                        Assert.True(
                            BitConverter.DoubleToInt64Bits(d) == BitConverter.DoubleToInt64Bits(actual.GetDouble()),
                            $"{path}: {expected.GetRawText()} parsed as {actual.GetDouble():R}, expected {d:R}");
                        break;
                }
                break;
            case JsonValueKind.True:
                Assert.Equal(SimdJsonValueKind.True, actual.ValueKind);
                break;
            case JsonValueKind.False:
                Assert.Equal(SimdJsonValueKind.False, actual.ValueKind);
                break;
            case JsonValueKind.Null:
                Assert.Equal(SimdJsonValueKind.Null, actual.ValueKind);
                break;
            default:
                Assert.Fail($"{path}: unexpected kind {expected.ValueKind}");
                break;
        }
    }
}

/// <summary>Generates random valid JSON documents (with escapes, unicode, all number shapes, random whitespace).</summary>
internal sealed class RandomJson(int seed)
{
    private readonly Random _rng = new(seed);

    public byte[] Document(int maxDepth = 6, int maxWidth = 8)
    {
        var sb = new StringBuilder();
        Value(sb, maxDepth, maxWidth);
        Ws(sb);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    private void Ws(StringBuilder sb)
    {
        int n = _rng.Next(10) < 7 ? 0 : _rng.Next(1, 4);
        for (int i = 0; i < n; i++)
        {
            sb.Append(" \t\r\n"[_rng.Next(4)]);
        }
    }

    private void Value(StringBuilder sb, int depth, int width)
    {
        Ws(sb);
        int kind = depth <= 0 ? _rng.Next(2, 8) : _rng.Next(8);
        switch (kind)
        {
            case 0:
                sb.Append('{');
                int nprops = _rng.Next(width + 1);
                for (int i = 0; i < nprops; i++)
                {
                    if (i > 0)
                    {
                        Ws(sb);
                        sb.Append(',');
                    }
                    Ws(sb);
                    String(sb);
                    Ws(sb);
                    sb.Append(':');
                    Value(sb, depth - 1, width);
                }
                Ws(sb);
                sb.Append('}');
                break;
            case 1:
                sb.Append('[');
                int nitems = _rng.Next(width + 1);
                for (int i = 0; i < nitems; i++)
                {
                    if (i > 0)
                    {
                        Ws(sb);
                        sb.Append(',');
                    }
                    Value(sb, depth - 1, width);
                }
                Ws(sb);
                sb.Append(']');
                break;
            case 2:
            case 3:
                String(sb);
                break;
            case 4:
            case 5:
                Number(sb);
                break;
            case 6:
                sb.Append(_rng.Next(2) == 0 ? "true" : "false");
                break;
            default:
                sb.Append("null");
                break;
        }
    }

    public void String(StringBuilder sb)
    {
        sb.Append('"');
        int len = _rng.Next(10) == 0 ? _rng.Next(200) : _rng.Next(16);
        for (int i = 0; i < len; i++)
        {
            int r = _rng.Next(100);
            if (r < 60)
            {
                char c = (char)_rng.Next(0x20, 0x7F);
                sb.Append(c is '"' or '\\' ? 'x' : c);
            }
            else if (r < 75)
            {
                sb.Append(@"\""|\\|\/|\b|\f|\n|\r|\t".Split('|')[_rng.Next(8)]);
            }
            else if (r < 85)
            {
                // BMP character, raw or escaped (no surrogates).
                int cp = _rng.Next(0x80, 0xD800);
                if (_rng.Next(2) == 0)
                {
                    sb.Append((char)cp);
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\\u{cp:X4}");
                }
            }
            else if (r < 92)
            {
                // Supplementary character, raw or as an escaped surrogate pair.
                string s = char.ConvertFromUtf32(_rng.Next(0x10000, 0x110000));
                if (_rng.Next(2) == 0)
                {
                    sb.Append(s);
                }
                else
                {
                    sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)s[0]:x4}\\u{(int)s[1]:X4}");
                }
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"\\u{_rng.Next(0, 0x20):x4}");
            }
        }
        sb.Append('"');
    }

    public void Number(StringBuilder sb)
    {
        switch (_rng.Next(8))
        {
            case 0:
                sb.Append(_rng.NextInt64(long.MinValue, long.MaxValue).ToString(CultureInfo.InvariantCulture));
                break;
            case 1:
                sb.Append(((ulong)_rng.NextInt64() * 2 + (ulong)_rng.Next(2)).ToString(CultureInfo.InvariantCulture));
                break;
            case 2:
                sb.Append(_rng.Next(-1000, 1000).ToString(CultureInfo.InvariantCulture));
                break;
            case 3:
                double d = BitConverter.Int64BitsToDouble(_rng.NextInt64());
                if (!double.IsFinite(d))
                {
                    d = 1.5;
                }
                sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
                break;
            case 4:
                sb.Append((_rng.NextDouble() * 1000 - 500).ToString("R", CultureInfo.InvariantCulture));
                break;
            case 5:
                // Long mantissa (slow path) or big integer.
                if (_rng.Next(2) == 0)
                {
                    sb.Append('-');
                }
                sb.Append(_rng.Next(1, 10));
                int digits = _rng.Next(15, 40);
                for (int i = 0; i < digits; i++)
                {
                    sb.Append(_rng.Next(10));
                }
                if (_rng.Next(2) == 0)
                {
                    sb.Append('.').Append(_rng.Next(1000));
                }
                break;
            case 6:
                sb.Append(_rng.Next(10)).Append('.').Append(_rng.Next(100000)).Append("eE"[_rng.Next(2)])
                  .Append(_rng.Next(3) switch { 0 => "-", 1 => "+", _ => "" }).Append(_rng.Next(300));
                break;
            default:
                sb.Append("0.").Append(new string('0', _rng.Next(10))).Append(_rng.Next(1, 1000000));
                break;
        }
    }
}
