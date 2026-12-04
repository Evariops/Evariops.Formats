using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using SimdJson.Internal;

namespace SimdJson;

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
/// allocation and without recursion. It is the fastest way to visit every value of a document.
/// </summary>
/// <remarks>
/// The reader reads the parser's buffers directly (see <see cref="SimdJsonElement.CreateReader"/>). Like elements, it
/// belongs to one parse: once the parser parses another document, <see cref="Read"/> throws
/// <see cref="InvalidOperationException"/>.
/// </remarks>
public ref struct SimdJsonReader
{
    private readonly SimdJsonDocument _doc;
    private readonly ReadOnlySpan<ulong> _tape;   // the document tape, up to the end of the value being read
    private readonly byte[] _strings;
    private readonly int _generation;
    private int _next;
    private int _current;
    private ulong _word;
    private SimdJsonTokenType _tokenType;

    internal SimdJsonReader(SimdJsonDocument doc, int start, int end, int generation)
    {
        _doc = doc;
        _tape = doc.Tape.AsSpan(0, end);
        _strings = doc.Strings;
        _generation = generation;
        _next = start;
        _current = -1;
    }

    /// <summary>The token the reader is positioned on.</summary>
    public readonly SimdJsonTokenType TokenType => _tokenType;

    /// <summary>Advances to the next token.</summary>
    /// <returns>false when the value has been read entirely.</returns>
    /// <exception cref="InvalidOperationException">The parser has parsed another document.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Read()
    {
        if (_doc.Generation != _generation)
        {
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

    // ------------------------------------------------------------------ values

    /// <summary>The unescaped UTF-8 bytes of the current string or property name (points into the document).</summary>
    /// <exception cref="InvalidOperationException">The token is not a string or a property name.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ReadOnlySpan<byte> GetUtf8String()
    {
        if (_tokenType is not (SimdJsonTokenType.String or SimdJsonTokenType.PropertyName))
        {
            ThrowWrongToken("a string or a property name");
        }
        return SimdJsonElement.StringAt(_strings, _word);
    }

    /// <summary>The current string or property name as a new <see cref="string"/> (allocates).</summary>
    public readonly string GetString()
    {
        ReadOnlySpan<byte> utf8 = GetUtf8String();
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    /// <summary>Whether the current string or property name equals <paramref name="utf8Text"/>.</summary>
    public readonly bool ValueEquals(ReadOnlySpan<byte> utf8Text)
        => _tokenType is SimdJsonTokenType.String or SimdJsonTokenType.PropertyName
            && SimdJsonElement.StringAt(_strings, _word).SequenceEqual(utf8Text);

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
        if (_tokenType != SimdJsonTokenType.Number)
        {
            ThrowWrongToken("a number");
        }
        ulong raw = _tape[_current + 1];
        return SimdJsonElement.TypeOf(_word) switch
        {
            TapeType.Double => BitConverter.UInt64BitsToDouble(raw),
            TapeType.Int64 => (long)raw,
            _ => raw,
        };
    }

    /// <summary>The current number, if it is an integer that fits in a <see cref="long"/>.</summary>
    public readonly bool TryGetInt64(out long value)
    {
        if (_tokenType == SimdJsonTokenType.Number && SimdJsonElement.TypeOf(_word) == TapeType.Int64)
        {
            value = (long)_tape[_current + 1];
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
    public readonly bool TryGetUInt64(out ulong value)
    {
        if (_tokenType == SimdJsonTokenType.Number)
        {
            byte type = SimdJsonElement.TypeOf(_word);
            ulong raw = _tape[_current + 1];
            if (type == TapeType.UInt64 || (type == TapeType.Int64 && (long)raw >= 0))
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

    /// <summary>The current boolean.</summary>
    /// <exception cref="InvalidOperationException">The token is not <c>true</c> or <c>false</c>.</exception>
    public readonly bool GetBoolean()
    {
        if (_tokenType is not (SimdJsonTokenType.True or SimdJsonTokenType.False))
        {
            ThrowWrongToken("a boolean");
        }
        return _tokenType == SimdJsonTokenType.True;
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
