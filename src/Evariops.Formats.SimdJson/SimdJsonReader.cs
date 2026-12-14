using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>The kind of token a <see cref="SimdJsonReader"/> is positioned on.</summary>
public enum SimdJsonTokenType : byte
{
    /// <summary>No token: before the first <see cref="SimdJsonReader.Read"/> or after the last one.</summary>
    None,

    /// <summary>The start of an object.</summary>
    StartObject,

    /// <summary>The end of an object.</summary>
    EndObject,

    /// <summary>The start of an array.</summary>
    StartArray,

    /// <summary>The end of an array.</summary>
    EndArray,

    /// <summary>A property name; the next token is its value.</summary>
    PropertyName,

    /// <summary>A string value.</summary>
    String,

    /// <summary>A number.</summary>
    Number,

    /// <summary>The literal <c>true</c>.</summary>
    True,

    /// <summary>The literal <c>false</c>.</summary>
    False,

    /// <summary>The literal <c>null</c>.</summary>
    Null,
}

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
public ref struct SimdJsonReader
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

    // The first error of a typed read (see Fail): code, tape index, and what the message names.
    private SimdJsonError _error;
    private int _errorIndex;
    private SimdJsonTokenType _errorToken;
    private string? _errorDetail;

    internal SimdJsonReader(SimdJsonDocument doc, int start, int end, int generation)
        : this(doc, start, end, generation, default)
    {
    }

    internal SimdJsonReader(SimdJsonDocument doc, int start, int end, int generation, ReadOnlySpan<byte> input)
    {
        _doc = doc;
        _tape = doc.Tape.AsSpan(0, end);
        _strings = doc.Strings;
        _input = input;
        _generation = generation;
        _next = start;
        _current = -1;
    }

    /// <summary>The token the reader is positioned on.</summary>
    public readonly SimdJsonTokenType TokenType => _tokenType;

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

    /// <summary>The current string or property name as a new <see cref="string"/> (allocates).</summary>
    /// <exception cref="InvalidOperationException">The token is not a string or a property name.</exception>
    public readonly string GetString()
    {
        ReadOnlySpan<byte> utf8 = GetUtf8String();
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    /// <summary>The current string as a new <see cref="string"/> (allocates); false if the token is not a string.</summary>
    public readonly bool TryGetString([NotNullWhen(true)] out string? value)
    {
        if (_tokenType != SimdJsonTokenType.String)
        {
            value = null;
            return false;
        }
        ReadOnlySpan<byte> utf8 = CurrentString();
        value = utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
        return true;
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
            && Utf8Parser.TryParse(utf8, out value, out int consumed, 'D') && consumed == 36)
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
        // The lengths System.Text.Json accepts (it bounds the text as it appears in the input, up to six bytes per
        // character, so that leading zeros may make it longer than the longest canonical form).
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8) && utf8.Length is >= 1 and <= 156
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
        if (TryGetStringBytes(out ReadOnlySpan<byte> utf8) && utf8.Length is >= 3 and <= 96 && (uint)(utf8[0] - '0') <= 9)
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
    public readonly SimdJsonNumberType NumberType => SimdJsonElement.TypeOf(_word) switch
    {
        TapeType.Int64 when _tokenType == SimdJsonTokenType.Number => SimdJsonNumberType.Int64,
        TapeType.UInt64 when _tokenType == SimdJsonTokenType.Number => SimdJsonNumberType.UInt64,
        TapeType.Double when _tokenType == SimdJsonTokenType.Number => SimdJsonNumberType.Double,
        _ => SimdJsonNumberType.None,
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
        if (_tokenType != SimdJsonTokenType.Number)
        {
            value = 0;
            return false;
        }
        ulong raw = CurrentNumber();
        value = SimdJsonElement.TypeOf(_word) switch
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
        float f = (float)d;
        if ((double)f != d && (float.IsInfinity(f) || IsFloatMidpoint(d, f)) && TryGetNumberText(out ReadOnlySpan<byte> text))
        {
            f = float.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        value = f;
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
    {
        if (_tokenType != SimdJsonTokenType.Number)
        {
            value = 0;
            return false;
        }
        ulong raw = CurrentNumber();
        switch (SimdJsonElement.TypeOf(_word))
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
            return Utf8Parser.TryParse(text, out value, out int consumed) && consumed == text.Length;
        }
        Span<byte> shortest = stackalloc byte[DoubleFormatter.BufferLength];
        int length = DoubleFormatter.Format(BitConverter.UInt64BitsToDouble(raw), shortest);
        return Utf8Parser.TryParse(shortest.Slice(0, length), out value, out int read) && read == length;
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="long"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool TryGetInt64(out long value)
    {
        if (_tokenType == SimdJsonTokenType.Number && SimdJsonElement.TypeOf(_word) == TapeType.Int64)
        {
            value = (long)CurrentNumber();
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
        if (_tokenType == SimdJsonTokenType.Number)
        {
            byte type = SimdJsonElement.TypeOf(_word);
            ulong raw = CurrentNumber();
            if (type == TapeType.UInt64 || (type == TapeType.Int64 && (long)raw > 0) || (raw == 0 && type == TapeType.Int64 && !IsNegativeZero()))
            {
                value = raw;
                return true;
            }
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
        value = _tokenType == SimdJsonTokenType.True;
        return value || _tokenType == SimdJsonTokenType.False;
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
        CheckGeneration();
        return SimdJsonElement.StringAt(_strings, _word);
    }

    /// <summary>The value word of the current number, from the tape (checked: see <see cref="CheckGeneration"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ulong CurrentNumber()
    {
        CheckGeneration();
        return _tape[_current + 1];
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
        int start = (int)(_word & TapeType.NumberOffsetMask);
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
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStale() => throw new InvalidOperationException("The reader belongs to a document that has been replaced by a newer parse.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void ThrowWrongToken(string expected) => throw new InvalidOperationException($"The token is {_tokenType}, expected {expected}.");
}
