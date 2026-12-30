using System.Globalization;
using System.Text;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

[SimdJsonSerializable]
public sealed partial class OneMember
{
    public int Id { get; set; }
}

/// <summary>
/// Members that a type does not have are skipped, and checked: the read has to accept the documents that the parser accepts, no
/// other, and without the help of a tape, which would only cost time.
/// </summary>
public sealed class SkippedTextTests
{
    private readonly SimdJsonParser _parser = new();
    private readonly SimdJsonParser _reference = new();
    private int _valid;
    private int _invalid;

    /// <summary>Checks a value that is skipped: alone, then after 0 to 40 empty arrays, so that it is in each place of a block.</summary>
    private void Check(string value, bool everyPlace = false)
    {
        CheckDocument("{\"Skipped\":" + value + ",\"Id\":7}");
        if (everyPlace)
        {
            for (int before = 0; before < 40; before += 3)
            {
                CheckDocument("{\"Skipped\":[" + string.Concat(Enumerable.Repeat("[],", before)) + "0," + value + "],\"Id\":7}");
            }
        }
    }

    private void CheckDocument(string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        SimdJsonError expected = SimdJsonError.None;
        try
        {
            _reference.Parse(utf8);
        }
        catch (SimdJsonException e)
        {
            expected = e.Error;
        }
        int withoutTape = _parser.ReadsWithoutTape;
        SimdJsonError actual = _parser.TryDeserialize(utf8, out OneMember? value);
        Assert.True(expected == actual, $"{json}: {expected} expected, {actual} returned");
        if (expected == SimdJsonError.None)
        {
            Assert.Equal(7, value!.Id);
            Assert.True(_parser.ReadsWithoutTape == withoutTape + 1, json + ": read from a tape");
            _valid++;
        }
        else
        {
            _invalid++;
        }
    }

    [Fact]
    public void Every_sequence_of_tokens()
    {
        // In arrays and in objects, after few tokens and after enough for each place of a block of 32.
        foreach (string start in (ReadOnlySpan<string>)["", "[[],", "[1,2,3,4,5,", "{\"b\":[],", "{\"b\":1,\"c\":2,\"d\":3,\"e\":4,\"f\":5,"])
        {
            CheckEverySequence(start, start.StartsWith('[') ? "]" : start.Length == 0 ? "" : "}", 5);
        }
        for (int before = 0; before < 33; before++)
        {
            string filled = "[" + (before % 2 == 0 ? "" : "[],") + string.Concat(Enumerable.Repeat("0,", 8 + (before / 2)));
            CheckEverySequence(filled, "]", 3);
            CheckEverySequence(filled + "{\"b\":0,", "}]", 4);
        }
        Assert.True(_valid > 500 && _invalid > 100_000, $"{_valid} valid, {_invalid} not");

        void CheckEverySequence(string start, string end, int longest)
        {
            // The brackets, the separators, a string and a number, in every order.
            string[] tokens = ["{", "}", "[", "]", ":", ",", "\"a\"", "1"];
            for (int length = 1; length <= longest; length++)
            {
                int[] at = new int[length];
                int position;
                do
                {
                    CheckDocument("{\"Skipped\":" + start + string.Concat(at.Select(i => tokens[i])) + end + ",\"Id\":7}");
                    for (position = 0; position < length && ++at[position] == tokens.Length; position++)
                    {
                        at[position] = 0;
                    }
                }
                while (position < length);
            }
        }
    }

    [Fact]
    public void Every_short_number()
    {
        const string Characters = "01-.eE+";
        for (int length = 1; length <= 5; length++)
        {
            for (int n = 0; n < (int)Math.Pow(Characters.Length, length); n++)
            {
                string number = string.Concat(Enumerable.Range(0, length).Select(i => Characters[n / (int)Math.Pow(Characters.Length, i) % Characters.Length]));
                CheckDocument("{\"Skipped\":[" + number + "],\"Id\":7}");
                CheckDocument("{\"Skipped\":[[]," + number + " ],\"Id\":7}");
                CheckDocument("{\"Skipped\":" + number + ",\"Id\":7}");
            }
        }
        Assert.True(_valid > 500 && _invalid > 10_000, $"{_valid} valid, {_invalid} not");
    }

    [Fact]
    public void Numbers_of_every_length()
    {
        for (int length = 1; length <= 45; length++)
        {
            foreach (char digit in "19")
            {
                string digits = new(digit, length);
                foreach (string sign in (ReadOnlySpan<string>)["", "-"])
                {
                    Check("[" + sign + digits + "]");
                    Check(sign + digits);
                    Check("[[]," + sign + digits + "\n]");
                    for (int period = 0; period <= length; period++)
                    {
                        Check("[[]," + sign + digits[..period] + "." + digits[period..] + "]");
                        Check(sign + digits[..period] + "." + digits[period..]);
                        Check("[[]," + sign + digits[..period] + "." + digits[period..] + "e-5]");
                    }
                }
            }
        }
        foreach (string number in (ReadOnlySpan<string>)["9223372036854775807", "9223372036854775808", "-9223372036854775808", "-9223372036854775809", "18446744073709551615", "18446744073709551616", "1e308", "1e309", "-1e309", "1e-400", "0", "-0", "-0.0", "00", "-01", "1.", ".1", "1.2.3", "1..2", "--1", "1-", "0x1", "1a", "1.5f", "Infinity", "NaN", "\u0661"])
        {
            Check("[" + number + "]", everyPlace: true);
            Check("{\"a\":" + number + "}", everyPlace: true);
            Check(number);
        }
    }

    [Fact]
    public void Long_decimals_and_every_change_of_a_character()
    {
        for (int length = 12; length <= 36; length++)
        {
            foreach (int period in (ReadOnlySpan<int>)[1, 3, 14, 15, 16, 17])
            {
                foreach (string sign in (ReadOnlySpan<string>)["", "-"])
                {
                    string number = sign + new string('7', period) + "." + new string('3', length);
                    for (int i = 0; i < number.Length; i++)
                    {
                        foreach (char c in ".-0e/: \0")
                        {
                            CheckDocument("{\"Skipped\":[" + number[..i] + c + number[(i + 1)..] + "],\"Id\":7}");
                            CheckDocument("{\"Skipped\":" + number[..i] + c + number[(i + 1)..] + ",\"Id\":7}");
                        }
                    }
                }
            }
        }
        Assert.True(_valid > 5_000 && _invalid > 5_000, $"{_valid} valid, {_invalid} not");
    }

    [Fact]
    public void Literals_and_every_change_of_a_character()
    {
        foreach (string literal in (ReadOnlySpan<string>)["true", "false", "null"])
        {
            Check("[" + literal + "]", everyPlace: true);
            for (int i = 0; i <= literal.Length; i++)
            {
                for (char c = ' '; c < 0x7F; c++)
                {
                    Check("[[]," + literal[..i] + c + literal[Math.Min(i + 1, literal.Length)..] + "]");
                    Check("[" + literal[..i] + c + literal[i..] + "]");
                    Check(literal[..i] + c + literal[i..]);
                }
                Check("[[]," + literal[..i] + "]");
            }
        }
    }

    [Fact]
    public void Escapes_in_every_order()
    {
        string[] parts = ["x", "\\n", "\\\\", "\\\"", "\\/", "\\u0041", "\\u00e9", "\\ud83d", "\\ude00", "\\ud83d\\ude00", "\\u12", "\\x", "\\", "\u00e9", "\\uD8g0", "\\U0041"];
        for (int n = 0; n < parts.Length * parts.Length * parts.Length; n++)
        {
            string text = parts[n % parts.Length] + parts[n / parts.Length % parts.Length] + parts[n / parts.Length / parts.Length];
            CheckDocument("{\"Skipped\":[\"" + text + "\"],\"Id\":7}");
            CheckDocument("{\"Skipped\":{\"a\":[1,\"b\"],\"" + text + "\":\"" + new string('y', n % 70) + "\"},\"Id\":7}");
            CheckDocument("{\"Skipped\":\"" + text + "\",\"Id\":7}");
        }
        Assert.True(_valid > 1000 && _invalid > 1000, $"{_valid} valid, {_invalid} not");
    }

    [Fact]
    public void Containers_as_deep_as_allowed()
    {
        for (int depth = 1; depth <= 70; depth++)
        {
            foreach ((string open, string close) in (ReadOnlySpan<(string, string)>)[("[", "]"), ("{\"a\":", "}"), ("[1,{\"b\":2,\"a\":", "}]")])
            {
                string json = "{\"Skipped\":" + string.Concat(Enumerable.Repeat(open, depth)) + "0" + string.Concat(Enumerable.Repeat(close, depth)) + ",\"Id\":7}";
                byte[] utf8 = Encoding.UTF8.GetBytes(json);
                int levels = 1 + (depth * (open.Length > 5 ? 2 : 1));
                foreach (int maxDepth in (ReadOnlySpan<int>)[1, 2, 3, 33, 64, 65, 66, 70, 200])
                {
                    SimdJsonError error = new SimdJsonParser(deserializeMaxDepth: maxDepth).TryDeserialize(utf8, out OneMember? value);
                    SimdJsonError expected = SimdJsonError.None;
                    try
                    {
                        new SimdJsonParser(maxDepth).Parse(utf8);
                    }
                    catch (SimdJsonException e)
                    {
                        expected = e.Error;
                    }
                    Assert.True(error == expected && (expected != SimdJsonError.None || value!.Id == 7), $"{levels} levels, {maxDepth} allowed: {error}");
                }
            }
        }
    }

    [Fact]
    public void Documents_with_every_byte_changed()
    {
        string document = """
            {"Skipped":{"a":[1,2.5,{"b":null}],"c":"d\u00e9\n","e":{},"f":[[],[{}],true,false],"g":-12.75e2,"h":{"i":{"j":[{"k":"l"},{"k":"m"}]}}}, "Other" : [ 1 , "2" , { "x" : 3 } ] , "Id":7}
            """;
        for (int i = 0; i < document.Length; i++)
        {
            CheckChanged(document.Remove(i, 1));
            foreach (char c in "{}[]:,\"\\0-.e ant\n\u0001\u00e9")
            {
                CheckChanged(document[..i] + c + document[(i + 1)..]);
                CheckChanged(document[..i] + c + document[i..]);
            }
        }

        // Id may be another member once changed: only the error counts, unless its own value is at fault.
        void CheckChanged(string json)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json);
            SimdJsonError expected = SimdJsonError.None;
            try
            {
                _reference.Parse(utf8);
            }
            catch (SimdJsonException e)
            {
                expected = e.Error;
            }
            SimdJsonError actual = _parser.TryDeserialize(utf8, out OneMember? _);
            Assert.True(expected == actual || (expected == SimdJsonError.None && actual is SimdJsonError.UnexpectedType or SimdJsonError.NumberOutOfRange),
                string.Create(CultureInfo.InvariantCulture, $"{json}: {expected} expected, {actual} returned"));
        }
    }
}
