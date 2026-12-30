using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Forward-only reader over a parsed value: one token per <see cref="Read"/>, in document order, without
/// allocation and without recursion. It is the fastest way to visit every value of a document, and what the code
/// generated for <see cref="ISimdJsonSerializable{TSelf}"/> reads with.
/// </summary>
/// <remarks>
/// <para>
/// The reader reads the parser's buffers directly (see <see cref="SimdJsonElement.CreateReader"/>). Like elements, it
/// belongs to one parse: once the parser parses another document, <see cref="Read"/> throws
/// <see cref="InvalidOperationException"/>.
/// </para>
/// <para>
/// A typed read that only goes forward does not need the document parsed first: <see cref="ReadProperty(out ReadOnlySpan{byte})"/>
/// and <see cref="ReadElement"/> then move through the text itself, and a value is parsed when it is read. The types that
/// say so (<see cref="ISimdJsonSerializable{TSelf}.ReadsWithoutTape"/>), those of the source generator among them, are read
/// this way when it is faster.
/// </para>
/// <para>
/// The <c>TryGet</c> methods convert the current value as System.Text.Json does, and return false when it does not fit
/// the type. A reader created by <see cref="SimdJsonParser.Deserialize{T}"/> also has the input text, which
/// <see cref="TryGetDecimal"/> and <see cref="TryGetSingle"/> read for exact results; a reader from
/// <see cref="SimdJsonElement.CreateReader"/> does not (see those methods).
/// </para>
/// <para>
/// Typed reads report why a value does not fit with <see cref="Fail(SimdJsonValueKind, string)"/>, which records the error
/// and the position, and returns false for the caller to return in turn.
/// </para>
/// </remarks>
public ref partial struct SimdJsonReader
{
    private readonly SimdJsonDocument _doc;
    private readonly ReadOnlySpan<ulong> _tape;   // the document tape, up to the end of the value being read
    private readonly byte[] _strings;
    private readonly ReadOnlySpan<byte> _input;   // the parsed text, for the exact number readers (empty: not available)
    private readonly int _generation;
    private int _next;
    private int _current;
    private ulong _word;
    private SimdJsonTokenType _tokenType;
    private readonly bool _skipSkippable;

    // For the raw values read from a tape: a token of it, and where it starts in the input (see FindText).
    private int _textAt;
    private int _textIndex;

    // The first error of a typed read (see Fail): code, tape index, and what the message names.
    private SimdJsonError _error;
    private int _errorIndex;
    private SimdJsonTokenType _errorToken;
    private string? _errorDetail;

    // Reading without a tape (SimdJsonReader.WithoutTape.cs).
    private readonly uint[]? _index;   // the offsets of the structurals; null for a reader over a tape
    private readonly int _count;       // their number; the four entries after them point to a closing bracket (see EndIndex)
    private readonly int _maxDepth;
    private readonly bool _mayEscape;  // whether the text has a backslash
    private readonly Utf8Text? _text;  // what makes the strings, which this reader alone uses
    private readonly NumberScratch? _numbers; // to parse the arrays of numbers eight at a time, where the CPU can
    private int _position;             // the structural of the current token
    private int _at;                   // its offset in the input
    private int _depth;                // the containers entered
    private bool _needsTape;

    internal SimdJsonReader(SimdJsonDocument doc, int start, int end, int generation)
        : this(doc, start, end, generation, default, 0)
    {
    }

    /// <param name="doc">The document.</param>
    /// <param name="start">The tape index of the value to read.</param>
    /// <param name="end">The tape index after it.</param>
    /// <param name="generation">The generation of the document.</param>
    /// <param name="input">The text that the document was parsed from, empty when it is not known.</param>
    /// <param name="inputStart">Where the value starts in it, or the whitespace before.</param>
    internal SimdJsonReader(SimdJsonDocument doc, int start, int end, int generation, ReadOnlySpan<byte> input, int inputStart)
    {
        _doc = doc;
        _tape = doc.Tape.AsSpan(0, end);
        _strings = doc.Strings;
        _input = input;
        _generation = generation;
        _next = start;
        _current = -1;
        _skipSkippable = doc.SkipSkippableMembers;
        _textAt = inputStart;
        _textIndex = start;
    }

    /// <summary>The token the reader is positioned on.</summary>
    public readonly SimdJsonTokenType TokenType => _tokenType;

    /// <summary>
    /// Whether to <see cref="Skip"/> the members marked <see cref="SimdJsonSkippableAttribute"/>: what the parser says
    /// (<see cref="SimdJsonParser.SkipSkippableMembers"/>). The generated code follows it; so may an implementation by hand.
    /// </summary>
    public readonly bool SkipSkippableMembers => _skipSkippable;

    /// <summary>Advances to the next token.</summary>
    /// <returns>false when the value has been read entirely, and for a <c>default</c> reader.</returns>
    /// <exception cref="InvalidOperationException">The parser has parsed another document.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Read()
    {
        SimdJsonDocument doc = _doc;
        if (doc is null || doc.Generation != _generation)
        {
            if (doc is null)
            {
                if (_index is not null)
                {
                    ThrowWithoutTape(nameof(Read));
                }
                return false; // a default reader reads nothing
            }
            ThrowStale();
        }
        int i = _next;
        if ((uint)i >= (uint)_tape.Length)
        {
            _tokenType = SimdJsonTokenType.None;
            return false;
        }
        ulong word = _tape[i];
        SimdJsonTokenType type = (SimdJsonTokenType)TokenTable[(byte)(word >> 56)];
        _current = i;
        _word = word;
        _tokenType = type;
        _next = type == SimdJsonTokenType.Number ? i + 2 : i + 1;
        return true;
    }

    /// <summary>
    /// Skips the children of the current token: on <see cref="SimdJsonTokenType.StartObject"/> or
    /// <see cref="SimdJsonTokenType.StartArray"/>, moves to the matching end token; on a
    /// <see cref="SimdJsonTokenType.PropertyName"/>, moves past its value (to the end token if it is a container).
    /// Does nothing on other tokens.
    /// </summary>
    public void Skip()
    {
        if (_index is not null)
        {
            if (!IsCheckedScalar())
            {
                SkipText();
            }
            return;
        }
        if (_tokenType == SimdJsonTokenType.PropertyName)
        {
            Read();
        }
        if (_tokenType is SimdJsonTokenType.StartObject or SimdJsonTokenType.StartArray)
        {
            // The opening word points one past the matching close word.
            _next = (int)(uint)_word - 1;
            Read();
        }
    }

    // ------------------------------------------------------------------ strings

    /// <summary>The unescaped UTF-8 bytes of the current string or property name (points into the document).</summary>
    /// <exception cref="InvalidOperationException">The token is not a string or a property name.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ReadOnlySpan<byte> GetUtf8String()
    {
        if (_tokenType is not (SimdJsonTokenType.String or SimdJsonTokenType.PropertyName))
        {
            ThrowWrongToken("a string or a property name");
        }
        return CurrentString();
    }

    /// <summary>The unescaped UTF-8 bytes of the current string (points into the document); false if the token is not a string.</summary>
    public readonly bool TryGetUtf8String(out ReadOnlySpan<byte> utf8) => TryGetStringBytes(out utf8);

    /// <summary>The current string or property name as a new <see cref="string"/> (allocates).</summary>
    /// <exception cref="InvalidOperationException">The token is not a string or a property name.</exception>
    public readonly string GetString()
    {
        ReadOnlySpan<byte> utf8 = GetUtf8String();
        return NewString(utf8);
    }

    /// <summary>The current string as a new <see cref="string"/> (allocates); false if the token is not a string.</summary>
    public readonly bool TryGetString([NotNullWhen(true)] out string? value)
    {
        if (_tokenType != SimdJsonTokenType.String)
        {
            value = null;
            return false;
        }
        if (_index is not null)
        {
            value = NewCurrentString();
            return value is not null;
        }
        value = GetString();
        return true;
    }

    /// <summary>
    /// The current string, for a value that comes again and again: the <see cref="string"/> of the last time if it is still
    /// known, otherwise a new one (see <see cref="SimdJsonRepeatedAttribute"/>, which says when to use it). False if the token
    /// is not a string.
    /// </summary>
    public readonly bool TryGetRepeatedString([NotNullWhen(true)] out string? value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            value = NewRepeatedString(utf8);
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>Whether the current string or property name equals <paramref name="utf8Text"/>.</summary>
    public readonly bool ValueEquals(ReadOnlySpan<byte> utf8Text)
        => _tokenType is SimdJsonTokenType.String or SimdJsonTokenType.PropertyName
            && CurrentString().SequenceEqual(utf8Text);

    /// <summary>The current string, if it is exactly one UTF-16 character.</summary>
    public readonly bool TryGetChar(out char value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8) && utf8.Length is >= 1 and <= 3)
        {
            Span<char> chars = stackalloc char[2];
            if (Utf8.ToUtf16(utf8, chars, out _, out int written) == OperationStatus.Done && written == 1)
            {
                value = chars[0];
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>The current string as a <see cref="Guid"/> in the <c>"D"</c> format (<c>00000000-0000-0000-0000-000000000000</c>), as System.Text.Json.</summary>
    public readonly bool TryGetGuid(out Guid value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8) && utf8.Length == 36
            && (ValueParser.TryGuid(utf8, out value) || (Utf8Parser.TryParse(utf8, out value, out int consumed, 'D') && consumed == 36)))
        {
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>The current string as an ISO 8601 <see cref="DateTime"/>, as System.Text.Json reads it.</summary>
    public readonly bool TryGetDateTime(out DateTime value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            return Iso8601.TryParse(utf8, out value);
        }
        value = default;
        return false;
    }

    /// <summary>The current string as an ISO 8601 <see cref="DateTimeOffset"/>, as System.Text.Json reads it.</summary>
    public readonly bool TryGetDateTimeOffset(out DateTimeOffset value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            return Iso8601.TryParse(utf8, out value);
        }
        value = default;
        return false;
    }

    /// <summary>The current string as a <see cref="DateOnly"/> (<c>yyyy-MM-dd</c>).</summary>
    public readonly bool TryGetDateOnly(out DateOnly value)
    {
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            return Iso8601.TryParse(utf8, out value);
        }
        value = default;
        return false;
    }

    /// <summary>The current string as a <see cref="TimeSpan"/> in the constant format (<c>[-][d.]hh:mm[:ss[.fffffff]]</c>), as System.Text.Json.</summary>
    public readonly bool TryGetTimeSpan(out TimeSpan value)
    {
        if (!TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            value = default;
            return false;
        }
        if (Iso8601.TryParseUsualTime(utf8, out long ticks))
        {
            value = new TimeSpan(ticks);
            return true;
        }
        // The lengths System.Text.Json accepts (it bounds the text as it appears in the input, up to six bytes per
        // character, so that leading zeros may make it longer than the longest canonical form).
        if (utf8.Length is >= 1 and <= 156
            && ((uint)(utf8[0] - '0') <= 9 || utf8[0] == (byte)'-')
            && Utf8Parser.TryParse(utf8, out value, out int consumed, 'c') && consumed == utf8.Length)
        {
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>The current string as a <see cref="TimeOnly"/> (<c>HH:mm[:ss[.fffffff]]</c>), as System.Text.Json.</summary>
    public readonly bool TryGetTimeOnly(out TimeOnly value)
    {
        if (!TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            value = default;
            return false;
        }
        if (Iso8601.TryParseUsualTime(utf8, out long ticks))
        {
            value = new TimeOnly(ticks);
            return true;
        }
        if (utf8.Length is >= 3 and <= 96 && (uint)(utf8[0] - '0') <= 9)
        {
            // No days and no sign: the first separator is a colon.
            int separator = utf8.IndexOfAny((byte)'.', (byte)':');
            if (separator > 0 && utf8[separator] == (byte)':'
                && Utf8Parser.TryParse(utf8, out TimeSpan time, out int consumed, 'c') && consumed == utf8.Length
                && time.Ticks >= 0 && time.Ticks < TimeSpan.TicksPerDay)
            {
                value = new TimeOnly(time.Ticks);
                return true;
            }
        }
        value = default;
        return false;
    }

    /// <summary>The current string as a <see cref="Uri"/>, relative or absolute.</summary>
    public readonly bool TryGetUri([NotNullWhen(true)] out Uri? value)
    {
        if (TryGetString(out string? text) && Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out value))
        {
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>The current string decoded from Base64 (standard alphabet, with padding), into a new array.</summary>
    public readonly bool TryGetBytesFromBase64([NotNullWhen(true)] out byte[]? value)
    {
        if (!TryGetStringBytes(out ReadOnlySpan<byte> utf8))
        {
            value = null;
            return false;
        }
        // Without white space, which the decoder skips, the length and the padding give the size of the array.
        if ((utf8.Length & 3) == 0 && utf8.Length != 0)
        {
            int padding = utf8[^1] != (byte)'=' ? 0 : utf8[^2] != (byte)'=' ? 1 : 2;
            byte[] exact = GC.AllocateUninitializedArray<byte>((utf8.Length / 4 * 3) - padding);
            if (Base64.DecodeFromUtf8(utf8, exact, out _, out int count) == OperationStatus.Done && count == exact.Length)
            {
                value = exact;
                return true;
            }
        }
        int max = Base64.GetMaxDecodedFromUtf8Length(utf8.Length);
        byte[]? rented = null;
        Span<byte> buffer = max <= 256 ? stackalloc byte[256] : (rented = ArrayPool<byte>.Shared.Rent(max));
        try
        {
            if (Base64.DecodeFromUtf8(utf8, buffer, out _, out int written) == OperationStatus.Done)
            {
                value = buffer.Slice(0, written).ToArray();
                return true;
            }
            value = null;
            return false;
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    // ------------------------------------------------------------------ numbers and literals

    /// <summary>How the current number is stored, or <see cref="SimdJsonNumberType.None"/> if the token is not a number.</summary>
    public readonly SimdJsonNumberType NumberType => !TryGetNumber(out byte type, out _) ? SimdJsonNumberType.None : type switch
    {
        TapeType.Int64 => SimdJsonNumberType.Int64,
        TapeType.UInt64 => SimdJsonNumberType.UInt64,
        _ => SimdJsonNumberType.Double,
    };

    /// <summary>The current number as a <see cref="double"/>.</summary>
    /// <exception cref="InvalidOperationException">The token is not a number.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly double GetDouble()
    {
        if (!TryGetDouble(out double value))
        {
            ThrowWrongToken("a number");
        }
        return value;
    }

    /// <summary>The current number as a <see cref="double"/>; false if the token is not a number.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetDouble(out double value)
    {
        if (!TryGetNumber(out byte type, out ulong raw))
        {
            value = 0;
            return false;
        }
        value = type switch
        {
            TapeType.Double => BitConverter.UInt64BitsToDouble(raw),
            // "-0" is the integer 0 on the tape; read as a double it is -0.0 (when the reader has the text).
            TapeType.Int64 => raw != 0 || !IsNegativeZero() ? (long)raw : -0.0,
            _ => raw,
        };
        return true;
    }

    /// <summary>
    /// The current number as the nearest <see cref="float"/> (an infinity beyond its range, as System.Text.Json reads it);
    /// false if the token is not a number.
    /// </summary>
    /// <remarks>
    /// The number is on the tape as a <see cref="double"/>. Rounding that double again to a float gives the float nearest
    /// to the number, except when the double falls exactly halfway between two floats: then this method reads the number's
    /// text, when the reader has it (see the remarks of <see cref="SimdJsonReader"/>).
    /// </remarks>
    public readonly bool TryGetSingle(out float value)
    {
        if (!TryGetDouble(out double d))
        {
            value = 0;
            return false;
        }
        // The test first: a conversion before it, whose double lives on, takes 50 cycles more in a loop.
        value = MayRoundTwice(BitConverter.DoubleToUInt64Bits(d)) ? RoundFromText(d) : (float)d;
        return true;
    }

    /// <summary>
    /// The current number as a <see cref="decimal"/>, with its scale (<c>12.50</c> stays <c>12.50</c>); false if the token
    /// is not a number or the number is beyond the range of <see cref="decimal"/>.
    /// </summary>
    /// <remarks>
    /// Integers are exact. Other numbers are read from their text, when the reader has it (a reader created by
    /// <see cref="SimdJsonParser.Deserialize{T}"/>); otherwise from the shortest text of the <see cref="double"/> on the
    /// tape, which keeps 15 to 17 significant digits and not the scale.
    /// </remarks>
    public readonly bool TryGetDecimal(out decimal value)
        => (_index is not null && _tokenType == SimdJsonTokenType.Number && TryGetNext(out int next)
            && NumberParser.TryParseShortDecimal(_input, _at, next, out value)) || TryGetOtherDecimal(out value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly bool TryGetOtherDecimal(out decimal value)
    {
        if (_index is not null && _tokenType == SimdJsonTokenType.Number && TryGetNumberText(out ReadOnlySpan<byte> number)
            && ValueParser.IsPlainDecimal(number, _input, _at) && ValueParser.TryDecimal(number, out value))
        {
            return true; // without the double that a tape would hold
        }
        if (!TryGetNumber(out byte type, out ulong raw))
        {
            value = 0;
            return false;
        }
        switch (type)
        {
            case TapeType.Int64:
                value = (long)raw;
                return true;
            case TapeType.UInt64:
                value = raw;
                return true;
        }
        if (TryGetNumberText(out ReadOnlySpan<byte> text))
        {
            // As System.Text.Json reads it: Utf8Parser rounds a 29th digit half up, where decimal.TryParse rounds it half to even.
            return ValueParser.TryDecimal(text, out value) || (Utf8Parser.TryParse(text, out value, out int consumed) && consumed == text.Length);
        }
        Span<byte> shortest = stackalloc byte[DoubleFormatter.BufferLength];
        int length = DoubleFormatter.Format(BitConverter.UInt64BitsToDouble(raw), shortest);
        return Utf8Parser.TryParse(shortest.Slice(0, length), out value, out int read) && read == length;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="long"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetInt64(out long value)
    {
        if (TryGetNumber(out byte type, out ulong raw) && type == TapeType.Int64)
        {
            value = (long)raw;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number as a <see cref="long"/>.</summary>
    /// <exception cref="InvalidOperationException">The token is not an integer that fits in a <see cref="long"/>.</exception>
    public readonly long GetInt64()
    {
        if (!TryGetInt64(out long value))
        {
            ThrowWrongToken("an integer that fits in Int64");
        }
        return value;
    }

    /// <summary>The current number, if it is a non-negative integer that fits in a <see cref="ulong"/>.</summary>
    /// <remarks>
    /// <c>-0</c> does not fit an unsigned type, as System.Text.Json reads it, when the reader has the text (see the remarks
    /// of <see cref="SimdJsonReader"/>); otherwise it is 0. The same holds for the smaller unsigned types.
    /// </remarks>
    public readonly bool TryGetUInt64(out ulong value)
    {
        if (TryGetNumber(out byte type, out ulong raw)
            && (type == TapeType.UInt64 || (type == TapeType.Int64 && ((long)raw > 0 || (raw == 0 && !IsNegativeZero())))))
        {
            value = raw;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number as a <see cref="ulong"/>.</summary>
    /// <exception cref="InvalidOperationException">The token is not a non-negative integer that fits in a <see cref="ulong"/>.</exception>
    public readonly ulong GetUInt64()
    {
        if (!TryGetUInt64(out ulong value))
        {
            ThrowWrongToken("an integer that fits in UInt64");
        }
        return value;
    }

    /// <summary>The current number, if it is an integer that fits in an <see cref="int"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetInt32(out int value)
    {
        if (TryGetInt64(out long l) && l == (int)l)
        {
            value = (int)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="uint"/> (see <see cref="TryGetUInt64"/> for <c>-0</c>).</summary>
    public readonly bool TryGetUInt32(out uint value)
    {
        if (TryGetInt64(out long l) && (ulong)l <= uint.MaxValue && (l != 0 || !IsNegativeZero()))
        {
            value = (uint)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="short"/>.</summary>
    public readonly bool TryGetInt16(out short value)
    {
        if (TryGetInt64(out long l) && l == (short)l)
        {
            value = (short)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="ushort"/> (see <see cref="TryGetUInt64"/> for <c>-0</c>).</summary>
    public readonly bool TryGetUInt16(out ushort value)
    {
        if (TryGetInt64(out long l) && (ulong)l <= ushort.MaxValue && (l != 0 || !IsNegativeZero()))
        {
            value = (ushort)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="byte"/> (see <see cref="TryGetUInt64"/> for <c>-0</c>).</summary>
    public readonly bool TryGetByte(out byte value)
    {
        if (TryGetInt64(out long l) && (ulong)l <= byte.MaxValue && (l != 0 || !IsNegativeZero()))
        {
            value = (byte)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current number, if it is an integer that fits in an <see cref="sbyte"/>.</summary>
    public readonly bool TryGetSByte(out sbyte value)
    {
        if (TryGetInt64(out long l) && l == (sbyte)l)
        {
            value = (sbyte)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>The current boolean.</summary>
    /// <exception cref="InvalidOperationException">The token is not <c>true</c> or <c>false</c>.</exception>
    public readonly bool GetBoolean()
    {
        if (!TryGetBoolean(out bool value))
        {
            ThrowWrongToken("a boolean");
        }
        return value;
    }

    /// <summary>The current boolean; false if the token is not <c>true</c> or <c>false</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetBoolean(out bool value)
    {
        SimdJsonTokenType type = _tokenType;
        value = type == SimdJsonTokenType.True;
        return (uint)type - (uint)SimdJsonTokenType.True <= SimdJsonTokenType.False - SimdJsonTokenType.True;   // one test for both
    }

    // ------------------------------------------------------------------ containers

    /// <summary>The number of elements of the array the reader is positioned on (it starts there).</summary>
    /// <exception cref="InvalidOperationException">The token is not <see cref="SimdJsonTokenType.StartArray"/>.</exception>
    public readonly int GetArrayLength()
    {
        if (_tokenType != SimdJsonTokenType.StartArray)
        {
            ThrowWrongToken("the start of an array");
        }
        if (_index is not null)
        {
            ThrowWithoutTape(nameof(GetArrayLength));
        }
        CheckGeneration();
        return SimdJsonElement.ContainerCount(_doc.Tape, _current, _word);
    }

    /// <summary>The number of properties of the object the reader is positioned on (it starts there).</summary>
    /// <exception cref="InvalidOperationException">The token is not <see cref="SimdJsonTokenType.StartObject"/>.</exception>
    public readonly int GetPropertyCount()
    {
        if (_tokenType != SimdJsonTokenType.StartObject)
        {
            ThrowWrongToken("the start of an object");
        }
        if (_index is not null)
        {
            ThrowWithoutTape(nameof(GetPropertyCount));
        }
        CheckGeneration();
        return SimdJsonElement.ContainerCount(_doc.Tape, _current, _word);
    }

    /// <summary>The current value as an element, to use the random-access API from here.</summary>
    /// <exception cref="InvalidOperationException">The token is not the start of a value.</exception>
    public readonly SimdJsonElement GetElement()
    {
        if (_tokenType is SimdJsonTokenType.None or SimdJsonTokenType.EndObject or SimdJsonTokenType.EndArray or SimdJsonTokenType.PropertyName)
        {
            ThrowWrongToken("the start of a value");
        }
        if (_index is not null)
        {
            ThrowWithoutTape(nameof(GetElement));
        }
        return new SimdJsonElement(_doc, _current, _generation);
    }

    // ------------------------------------------------------------------ typed-read errors

    /// <summary>
    /// Records that the current value does not fit <paramref name="targetType"/>, and returns false, for a typed read
    /// (<see cref="ISimdJsonSerializable{TSelf}.TryReadJson"/>) to return in turn.
    /// </summary>
    /// <param name="expected">
    /// The kind of value the target reads (<see cref="SimdJsonValueKind.True"/> for a boolean). When the current value is of
    /// that kind, the error is <see cref="SimdJsonError.NumberOutOfRange"/> for a number and
    /// <see cref="SimdJsonError.InvalidValue"/> otherwise; else <see cref="SimdJsonError.UnexpectedType"/>.
    /// </param>
    /// <param name="targetType">The name of the target type, for the message.</param>
    /// <returns>false.</returns>
    public bool Fail(SimdJsonValueKind expected, string targetType)
    {
        SimdJsonValueKind actual = KindOf(_tokenType);
        bool sameKind = actual == expected
            || (actual is SimdJsonValueKind.True or SimdJsonValueKind.False && expected is SimdJsonValueKind.True or SimdJsonValueKind.False);
        SimdJsonError error = !sameKind ? SimdJsonError.UnexpectedType
            : expected == SimdJsonValueKind.Number ? SimdJsonError.NumberOutOfRange
            : SimdJsonError.InvalidValue;
        return Fail(error, targetType);
    }

    /// <summary>
    /// Records an error at the current token, and returns false, for a typed read to return in turn:
    /// <see cref="SimdJsonError.MissingRequiredProperty"/> (<paramref name="detail"/>: the property name) or
    /// <see cref="SimdJsonError.UnknownProperty"/> (<paramref name="detail"/>: the target type) for instance.
    /// </summary>
    /// <returns>false.</returns>
    public bool Fail(SimdJsonError error, string? detail)
    {
        _error = error == SimdJsonError.None ? SimdJsonError.InvalidValue : error;
        _errorIndex = _current;
        _errorToken = _tokenType;
        _errorDetail = detail;
        return false;
    }

    /// <summary>The error recorded by <see cref="Fail(SimdJsonError, string?)"/>, <see cref="SimdJsonError.None"/> if none.</summary>
    internal readonly SimdJsonError Error => _error;

    /// <summary>The exception for the recorded error, with the JSON path of the value at fault.</summary>
    internal readonly SimdJsonException CreateException()
    {
        SimdJsonError error = _error == SimdJsonError.None ? SimdJsonError.InvalidValue : _error;
        string path = TapePath.Build(_doc.Tape, _strings, _errorIndex);
        string detail = _errorDetail ?? "the target type";
        string message = error switch
        {
            SimdJsonError.UnexpectedType => $"The JSON value is {Describe(_errorToken)}, which cannot be converted to {detail}.",
            SimdJsonError.NumberOutOfRange => $"The JSON number {NumberText()} does not fit in {detail}.",
            SimdJsonError.InvalidValue => $"The JSON value is not a valid {detail}.",
            SimdJsonError.MissingRequiredProperty => $"The required property '{detail}' is missing.",
            SimdJsonError.UnknownProperty => $"The property is not a member of {detail}, which does not allow unknown properties.",
            SimdJsonError.DepthExceeded => $"The document is nested too deeply for the stack of the current thread (reading {detail}).",
            _ => SimdJsonException.GetMessage(error),
        };
        return new SimdJsonException(error, path, $"{message} Path: {path}.");
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// Throws if the parser has parsed another document since this reader was created: its buffers then hold that other
    /// document. <see cref="Read"/> checks it for every token, and the getters that read the buffers check it again,
    /// since a parse can happen between a <see cref="Read"/> and a getter.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly void CheckGeneration()
    {
        if (_doc.Generation != _generation)
        {
            ThrowStale();
        }
    }

    /// <summary>The bytes of the current string or property name, from the parser's buffers (checked: see <see cref="CheckGeneration"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ReadOnlySpan<byte> CurrentString()
    {
        if (_index is not null)
        {
            return CurrentText();
        }
        CheckGeneration();
        return SimdJsonElement.StringAt(_strings, _word);
    }

    /// <summary>
    /// The type and the value of the current number, from the tape (checked: see <see cref="CheckGeneration"/>) or parsed
    /// here without one; false if the token is not a number, or, without a tape, if it is an invalid one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryGetNumber(out byte type, out ulong raw)
    {
        if (_tokenType != SimdJsonTokenType.Number)
        {
            type = 0;
            raw = 0;
            return false;
        }
        if (_index is not null)
        {
            return TryParseNumber(out type, out raw);
        }
        CheckGeneration();
        type = SimdJsonElement.TypeOf(_word);
        raw = _tape[_current + 1];
        return true;
    }

    /// <summary>The bytes of the current string; false if the token is not a string.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryGetStringBytes(out ReadOnlySpan<byte> utf8)
    {
        if (_tokenType != SimdJsonTokenType.String)
        {
            utf8 = default;
            return false;
        }
        if (_index is not null)
        {
            return TryGetText(out utf8);
        }
        utf8 = CurrentString();
        return true;
    }

    /// <summary>The text of the current number in the input; false when the reader has no input or the token is not a number.</summary>
    internal readonly bool TryGetNumberText(out ReadOnlySpan<byte> text)
    {
        if (_input.IsEmpty || _tokenType != SimdJsonTokenType.Number)
        {
            text = default;
            return false;
        }
        int start = _index is null ? (int)(_word & TapeType.NumberOffsetMask) : _at;
        int end = start;
        while (end < _input.Length && IsNumberByte(_input[end]))
        {
            end++;
        }
        text = _input.Slice(start, end - start);
        return true;

        static bool IsNumberByte(byte c) => (uint)(c - '0') <= 9 || c is (byte)'-' or (byte)'+' or (byte)'.' or (byte)'e' or (byte)'E';
    }

    /// <summary>Whether the current number, an integer 0 on the tape, was written <c>-0</c> (false without the text).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly bool IsNegativeZero() => TryGetNumberText(out ReadOnlySpan<byte> text) && text.Length > 0 && text[0] == (byte)'-';

    /// <summary>
    /// Whether the float of a double may not be the one nearest to the number that the double comes from: the double is
    /// halfway between two floats (the 29 bits that a float does not have are a one and zeros), or it is not in the range
    /// of normal floats, where the bits say nothing or the float is an infinity. Zero is not such a double.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool MayRoundTwice(ulong bits)
    {
        const uint Smallest = 1023 - 126, Largest = 1023 + 126; // the exponents of a float, but for the last one
        uint exponent = (uint)(bits >> 52) & 0x7FF;
        return (bits & 0x1FFFFFFF) == 0x10000000 | exponent - 1 < Smallest - 1 | exponent > Largest;
    }

    /// <summary>The float nearest to the current number, <paramref name="d"/> once parsed, from its text if it takes it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly float RoundFromText(double d)
    {
        float f = (float)d;
        return (double)f != d && (float.IsInfinity(f) || IsFloatMidpoint(d, f)) && TryGetNumberText(out ReadOnlySpan<byte> text)
            ? float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)
            : f;
    }

    /// <summary>Whether <paramref name="d"/>, which rounds to <paramref name="f"/>, lies exactly halfway between two floats.</summary>
    private static bool IsFloatMidpoint(double d, float f)
    {
        double near = f;
        double other = d > near ? MathF.BitIncrement(f) : MathF.BitDecrement(f);
        return Math.Abs(d - near) == Math.Abs(other - d);
    }

    private readonly string NumberText()
    {
        if (_errorToken != SimdJsonTokenType.Number || (uint)(_errorIndex + 1) >= (uint)_doc.Tape.Length)
        {
            return "value";
        }
        ulong raw = _doc.Tape[_errorIndex + 1];
        return SimdJsonElement.TypeOf(_doc.Tape[_errorIndex]) switch
        {
            TapeType.Int64 => ((long)raw).ToString(CultureInfo.InvariantCulture),
            TapeType.UInt64 => raw.ToString(CultureInfo.InvariantCulture),
            _ => BitConverter.UInt64BitsToDouble(raw).ToString(CultureInfo.InvariantCulture),
        };
    }

    private static string Describe(SimdJsonTokenType token) => token switch
    {
        SimdJsonTokenType.StartObject => "an object",
        SimdJsonTokenType.StartArray => "an array",
        SimdJsonTokenType.String or SimdJsonTokenType.PropertyName => "a string",
        SimdJsonTokenType.Number => "a number",
        SimdJsonTokenType.True or SimdJsonTokenType.False => "a boolean",
        SimdJsonTokenType.Null => "null",
        _ => "missing",
    };

    private static SimdJsonValueKind KindOf(SimdJsonTokenType token) => token switch
    {
        SimdJsonTokenType.StartObject => SimdJsonValueKind.Object,
        SimdJsonTokenType.StartArray => SimdJsonValueKind.Array,
        SimdJsonTokenType.String or SimdJsonTokenType.PropertyName => SimdJsonValueKind.String,
        SimdJsonTokenType.Number => SimdJsonValueKind.Number,
        SimdJsonTokenType.True => SimdJsonValueKind.True,
        SimdJsonTokenType.False => SimdJsonValueKind.False,
        SimdJsonTokenType.Null => SimdJsonValueKind.Null,
        _ => SimdJsonValueKind.Undefined,
    };

    /// <summary>Tape type character to <see cref="SimdJsonTokenType"/>.</summary>
    private static ReadOnlySpan<byte> TokenTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 4, 0, 0,
        0, 0, 0, 0, 7, 0, 9, 0, 0, 0, 0, 5, 7, 0, 10, 0, 0, 0, 0, 0, 8, 7, 0, 0, 0, 0, 0, 1, 0, 2, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    [DoesNotReturn]
    internal static void ThrowStale() => throw new InvalidOperationException("The reader belongs to a document that has been replaced by a newer parse.");

    [DoesNotReturn]
    private static void ThrowWithoutTape(string member) => throw new InvalidOperationException(
        $"{member} needs a parsed document, and this reader reads the text once, in order: the type's {nameof(ISimdJsonSerializable<>.ReadsWithoutTape)} must be false.");

    [DoesNotReturn]
    private readonly void ThrowWrongToken(string expected) => throw new InvalidOperationException($"The token is {_tokenType}, expected {expected}.");
}
