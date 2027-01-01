using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// A JSON value of a parsed document: a 16-byte handle into the buffers of the <see cref="SimdJsonParser"/> that
/// parsed it.
/// </summary>
/// <remarks>
/// An element is valid until its parser parses another document; after that, any access throws
/// <see cref="InvalidOperationException"/>. Strings are exposed as unescaped UTF-8 spans that point into the
/// parser's buffers: copy them if you need them after the next parse.
/// </remarks>
[DebuggerDisplay("{DebuggerDisplay,nq}")]
public readonly struct SimdJsonElement
{
    private readonly SimdJsonDocument? _doc;
    private readonly int _index;
    private readonly int _generation;

    internal SimdJsonElement(SimdJsonDocument doc, int index, int generation)
    {
        _doc = doc;
        _index = index;
        _generation = generation;
    }

    /// <summary>The kind of this value.</summary>
    public SimdJsonValueKind ValueKind
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            SimdJsonDocument? doc = _doc;
            if (doc is null)
            {
                return SimdJsonValueKind.Undefined;
            }
            if (doc.Generation != _generation)
            {
                ThrowStale(doc);
            }
            return KindOf(TypeOf(doc.Tape[_index]));
        }
    }

    /// <summary>How the number is stored, or <see cref="SimdJsonNumberType.None"/> if the value is not a number.</summary>
    public SimdJsonNumberType NumberType => TypeOf(Word(CheckedDocument(), _index)) switch
    {
        TapeType.Int64 => SimdJsonNumberType.Int64,
        TapeType.UInt64 => SimdJsonNumberType.UInt64,
        TapeType.Double => SimdJsonNumberType.Double,
        _ => SimdJsonNumberType.None,
    };

    /// <summary>Whether the value is the literal <c>null</c>.</summary>
    public bool IsNull => TypeOf(Word(CheckedDocument(), _index)) == TapeType.Null;

    // ------------------------------------------------------------------ scalars

    /// <summary>Gets a boolean.</summary>
    /// <exception cref="InvalidOperationException">The value is not <c>true</c> or <c>false</c>.</exception>
    public bool GetBoolean()
    {
        ulong word = Word(CheckedDocument(), _index);
        if (HasType(word, TapeType.True))
        {
            return true;
        }
        if (!HasType(word, TapeType.False))
        {
            ThrowWrongType(SimdJsonValueKind.True, TypeOf(word));
        }
        return false;
    }

    /// <summary>Gets a boolean without throwing.</summary>
    public bool TryGetBoolean(out bool value)
    {
        byte type = TypeOf(Word(CheckedDocument(), _index));
        value = type == TapeType.True;
        return value || type == TapeType.False;
    }

    /// <summary>Gets an integer that fits in an <see cref="long"/>.</summary>
    /// <exception cref="InvalidOperationException">The value is not an integer or is out of range.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long GetInt64()
    {
        ulong[] tape = CheckedDocument().Tape;
        if (!HasType(tape[_index], TapeType.Int64))
        {
            ThrowNumber("Int64");
        }
        return (long)tape[_index + 1];
    }

    /// <summary>Gets an integer that fits in an <see cref="long"/> without throwing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetInt64(out long value)
    {
        ulong[] tape = CheckedDocument().Tape;
        if (HasType(tape[_index], TapeType.Int64))
        {
            value = (long)tape[_index + 1];
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Gets an integer that fits in an <see cref="int"/>.</summary>
    public int GetInt32()
    {
        if (!TryGetInt32(out int value))
        {
            ThrowNumber("Int32");
        }
        return value;
    }

    /// <summary>Gets an integer that fits in an <see cref="int"/> without throwing.</summary>
    public bool TryGetInt32(out int value)
    {
        if (TryGetInt64(out long l) && l == (int)l)
        {
            value = (int)l;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Gets a non-negative integer that fits in an <see cref="ulong"/>.</summary>
    public ulong GetUInt64()
    {
        if (!TryGetUInt64(out ulong value))
        {
            ThrowNumber("UInt64");
        }
        return value;
    }

    /// <summary>Gets a non-negative integer that fits in an <see cref="ulong"/> without throwing.</summary>
    public bool TryGetUInt64(out ulong value)
    {
        SimdJsonDocument doc = CheckedDocument();
        byte type = TypeOf(Word(doc, _index));
        ulong raw = Word(doc, _index + 1);
        if (type == TapeType.UInt64 || (type == TapeType.Int64 && (long)raw >= 0))
        {
            value = raw;
            return true;
        }
        value = 0;
        return false;
    }

    /// <summary>Gets any number as a <see cref="double"/>.</summary>
    /// <exception cref="InvalidOperationException">The value is not a number.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double GetDouble()
    {
        ulong[] tape = CheckedDocument().Tape;
        byte type = TypeOf(tape[_index]);
        ulong raw = tape[_index + 1]; // in range: the final root word follows every value
        if (type == TapeType.Double)
        {
            return BitConverter.UInt64BitsToDouble(raw);
        }
        if (type == TapeType.Int64)
        {
            return (long)raw;
        }
        if (type != TapeType.UInt64)
        {
            ThrowNumber("Double");
        }
        return raw;
    }

    /// <summary>Gets any number as a <see cref="double"/> without throwing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetDouble(out double value)
    {
        ulong[] tape = CheckedDocument().Tape;
        byte type = TypeOf(tape[_index]);
        ulong raw = tape[_index + 1];
        switch (type)
        {
            case TapeType.Double:
                value = BitConverter.UInt64BitsToDouble(raw);
                return true;
            case TapeType.Int64:
                value = (long)raw;
                return true;
            case TapeType.UInt64:
                value = raw;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    // ------------------------------------------------------------------ strings

    /// <summary>Gets the unescaped UTF-8 bytes of a string, without copying.</summary>
    /// <remarks>The span points into the document and is overwritten by the next parse.</remarks>
    /// <exception cref="InvalidOperationException">The value is not a string.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetUtf8String()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.String))
        {
            ThrowWrongType(SimdJsonValueKind.String, TypeOf(word));
        }
        return StringAt(doc, word);
    }

    /// <summary>Gets the unescaped UTF-8 bytes of a string without throwing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetUtf8String(out ReadOnlySpan<byte> value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.String))
        {
            value = default;
            return false;
        }
        value = StringAt(doc, word);
        return true;
    }

    /// <summary>Gets a string as a new <see cref="string"/> (allocates).</summary>
    public string GetString()
    {
        ReadOnlySpan<byte> utf8 = GetUtf8String();
        return CheckedDocument().NewString(utf8);
    }

    /// <summary>Transcodes a string into <paramref name="destination"/> (UTF-16) without allocating.</summary>
    /// <returns>false if the value is not a string or <paramref name="destination"/> is too small.</returns>
    public bool TryCopyString(Span<char> destination, out int charsWritten)
    {
        if (!TryGetUtf8String(out ReadOnlySpan<byte> utf8))
        {
            charsWritten = 0;
            return false;
        }
        OperationStatus status = Utf8.ToUtf16(utf8, destination, out _, out charsWritten, replaceInvalidSequences: false, isFinalBlock: true);
        if (status != OperationStatus.Done)
        {
            charsWritten = 0;
            return false;
        }
        return true;
    }

    /// <summary>Whether the value is a string equal to <paramref name="utf8Text"/>.</summary>
    public bool ValueEquals(ReadOnlySpan<byte> utf8Text)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        return HasType(word, TapeType.String) && StringEquals(doc.Strings, word, utf8Text);
    }

    /// <summary>Whether the value is a string equal to <paramref name="text"/> (compared without allocating).</summary>
    public bool ValueEquals(ReadOnlySpan<char> text)
        => TryGetUtf8String(out ReadOnlySpan<byte> value) && TextHelpers.Utf8EqualsUtf16(value, text);

    // ------------------------------------------------------------------ arrays

    /// <summary>Number of elements of an array.</summary>
    /// <exception cref="InvalidOperationException">The value is not an array.</exception>
    public int GetArrayLength()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartArray))
        {
            ThrowWrongType(SimdJsonValueKind.Array, TypeOf(word));
        }
        return ContainerCount(doc, _index, word);
    }

    /// <summary>The element at <paramref name="index"/> of an array (linear scan).</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> is out of range.</exception>
    public SimdJsonElement this[int index]
    {
        get
        {
            if (!TryGetElement(index, out SimdJsonElement value))
            {
                ThrowIndexOutOfRange();
            }
            return value;
        }
    }

    /// <summary>Gets the element at <paramref name="index"/> of an array; false when it is out of range.</summary>
    /// <exception cref="InvalidOperationException">The value is not an array.</exception>
    public bool TryGetElement(int index, out SimdJsonElement value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartArray))
        {
            ThrowWrongType(SimdJsonValueKind.Array, TypeOf(word));
        }
        if (index >= 0)
        {
            int end = (int)(uint)word - 1;
            int i = _index + 1;
            while (i < end)
            {
                if (index-- == 0)
                {
                    value = new SimdJsonElement(doc, i, _generation);
                    return true;
                }
                i = NextIndex(doc, i);
            }
        }
        value = default;
        return false;
    }

    /// <summary>Enumerates the elements of an array.</summary>
    /// <exception cref="InvalidOperationException">The value is not an array.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SimdJsonArrayEnumerator EnumerateArray()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartArray))
        {
            ThrowWrongType(SimdJsonValueKind.Array, TypeOf(word));
        }
        return new SimdJsonArrayEnumerator(doc, _index + 1, (int)(uint)word - 1, _generation);
    }

    // ------------------------------------------------------------------ objects

    /// <summary>Number of properties of an object.</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    public int GetPropertyCount()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartObject))
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }
        return ContainerCount(doc, _index, word);
    }

    /// <summary>The value of a property (UTF-8 name, e.g. <c>root["id"u8]</c>).</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement this[ReadOnlySpan<byte> utf8PropertyName] => GetProperty(utf8PropertyName);

    /// <summary>The value of a property.</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement this[ReadOnlySpan<char> propertyName] => GetProperty(propertyName);

    /// <summary>The value of a property (linear scan). Of two properties with one name, the first; typed reads keep the last.</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement GetProperty(ReadOnlySpan<byte> utf8PropertyName)
    {
        if (!TryGetProperty(utf8PropertyName, out SimdJsonElement value))
        {
            ThrowKeyNotFound();
        }
        return value;
    }

    /// <summary>The value of a property (linear scan). Of two properties with one name, the first; typed reads keep the last.</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement GetProperty(ReadOnlySpan<char> propertyName)
    {
        if (!TryGetProperty(propertyName, out SimdJsonElement value))
        {
            ThrowKeyNotFound();
        }
        return value;
    }

    /// <summary>Looks up a property by UTF-8 name. Of two properties with one name, gives the first; typed reads keep the last.</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    public bool TryGetProperty(ReadOnlySpan<byte> utf8PropertyName, out SimdJsonElement value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartObject))
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }

        int end = (int)(uint)word - 1;
        int i = _index + 1;
        ulong[] tape = doc.Tape;
        byte[] strings = doc.Strings;
        // The length first, from the name's word: a name of another length is skipped without reading the strings.
        // A name of 32 MiB or more has the marker as its length (see TapeType), compared in full.
        uint length = Math.Min((uint)utf8PropertyName.Length, TapeType.LongString);
        while (i < end)
        {
            ulong key = tape[i];
            if (((uint)(key >> TapeType.StringLengthShift) & TapeType.LongString) == length && SameString(strings, key, utf8PropertyName))
            {
                value = new SimdJsonElement(doc, i + 1, _generation);
                return true;
            }
            i = NextIndex(tape, i + 1);
        }
        value = default;
        return false;
    }

    /// <summary>
    /// Looks up a property by name (compared to the UTF-8 keys without allocating). Of two properties with one name, gives
    /// the first; typed reads keep the last.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    public bool TryGetProperty(ReadOnlySpan<char> propertyName, out SimdJsonElement value)
    {
        // Once to UTF-8, then bytes are compared. Most names are short and ASCII: few bytes to clear, and one pass.
        var buffer = default(SixtyFourBytes);
        int quoted = JsonStringWriter.TryWriteAscii<MinimalEscapes>(propertyName, buffer);
        if (quoted != 0)
        {
            return TryGetProperty(((ReadOnlySpan<byte>)buffer).Slice(1, quoted - 2), out value);
        }
        return TryGetOtherProperty(propertyName, out value);
    }

    /// <summary>Looks up a property by a name that is long, or has characters that <see cref="JsonStringWriter"/> does not take.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool TryGetOtherProperty(ReadOnlySpan<char> propertyName, out SimdJsonElement value)
    {
        if (propertyName.Length <= 128)
        {
            Span<byte> utf8 = stackalloc byte[128 * 3];
            if (Utf8.FromUtf16(propertyName, utf8, out _, out int written, replaceInvalidSequences: false) == OperationStatus.Done)
            {
                return TryGetProperty(utf8[..written], out value);
            }
        }

        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartObject))
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }
        int end = (int)(uint)word - 1;
        int i = _index + 1;
        while (i < end)
        {
            if (TextHelpers.Utf8EqualsUtf16(StringAt(doc, Word(doc, i)), propertyName))
            {
                value = new SimdJsonElement(doc, i + 1, _generation);
                return true;
            }
            i = NextIndex(doc, i + 1);
        }
        value = default;
        return false;
    }

    /// <summary>Enumerates the properties of an object.</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public SimdJsonObjectEnumerator EnumerateObject()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (!HasType(word, TapeType.StartObject))
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }
        return new SimdJsonObjectEnumerator(doc, _index + 1, (int)(uint)word - 1, _generation);
    }

    // ------------------------------------------------------------------ forward reader

    /// <summary>A forward-only reader over this value: the fastest way to visit all of it (see <see cref="SimdJsonReader"/>).</summary>
    public SimdJsonReader CreateReader()
    {
        SimdJsonDocument doc = CheckedDocument();
        return new SimdJsonReader(doc, _index, NextIndex(doc.Tape, _index), _generation);
    }

    // ------------------------------------------------------------------ JSON pointer

    /// <summary>Resolves an RFC 6901 JSON pointer relative to this value (e.g. <c>"/statuses/0/id"u8</c>).</summary>
    /// <exception cref="KeyNotFoundException">The pointer does not resolve.</exception>
    public SimdJsonElement AtPointer(ReadOnlySpan<byte> utf8JsonPointer)
    {
        if (!TryAtPointer(utf8JsonPointer, out SimdJsonElement value))
        {
            ThrowKeyNotFound();
        }
        return value;
    }

    /// <summary>Resolves an RFC 6901 JSON pointer relative to this value.</summary>
    public bool TryAtPointer(ReadOnlySpan<byte> utf8JsonPointer, out SimdJsonElement value)
    {
        SimdJsonElement current = this;
        CheckedDocument();
        if (utf8JsonPointer.IsEmpty)
        {
            value = current;
            return true;
        }
        if (utf8JsonPointer[0] != (byte)'/')
        {
            value = default;
            return false;
        }

        ReadOnlySpan<byte> rest = utf8JsonPointer[1..];
        while (true)
        {
            int slash = rest.IndexOf((byte)'/');
            ReadOnlySpan<byte> token = slash < 0 ? rest : rest[..slash];
            if (!current.TryStep(token, out current))
            {
                value = default;
                return false;
            }
            if (slash < 0)
            {
                value = current;
                return true;
            }
            rest = rest[(slash + 1)..];
        }
    }

    /// <summary>Resolves an RFC 6901 JSON pointer relative to this value.</summary>
    public bool TryAtPointer(ReadOnlySpan<char> jsonPointer, out SimdJsonElement value)
    {
        int max = Encoding.UTF8.GetMaxByteCount(jsonPointer.Length);
        byte[]? rented = null;
        Span<byte> buffer = max <= 512 ? stackalloc byte[512] : (rented = ArrayPool<byte>.Shared.Rent(max));
        try
        {
            if (Utf8.FromUtf16(jsonPointer, buffer, out _, out int written, replaceInvalidSequences: false) != OperationStatus.Done)
            {
                value = default;
                return false;
            }
            return TryAtPointer(buffer[..written], out value);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private bool TryStep(ReadOnlySpan<byte> token, out SimdJsonElement next)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        byte type = TypeOf(word);
        int end = (int)(uint)word - 1;

        if (type == TapeType.StartObject)
        {
            for (int i = _index + 1; i < end; i = NextIndex(doc, i + 1))
            {
                if (TextHelpers.KeyEqualsPointerToken(StringAt(doc, Word(doc, i)), token))
                {
                    next = new SimdJsonElement(doc, i + 1, _generation);
                    return true;
                }
            }
        }
        else if (type == TapeType.StartArray && TextHelpers.TryParseArrayIndex(token, out int index))
        {
            return TryGetElement(index, out next);
        }

        next = default;
        return false;
    }

    // ------------------------------------------------------------------ serialization

    /// <summary>Writes this value as minified JSON (UTF-8).</summary>
    public void WriteTo(IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        SimdJsonDocument doc = CheckedDocument();
        var json = new SimdJsonWriter(writer);
        json.WriteTape(doc.Tape, doc.Strings, _index);
        json.Flush();
    }

    /// <summary>Writes this value as minified JSON with <paramref name="writer"/>, for code that writes a larger document.</summary>
    public void WriteTo(ref SimdJsonWriter writer)
    {
        SimdJsonDocument doc = CheckedDocument();
        writer.WriteTape(doc.Tape, doc.Strings, _index);
    }

    /// <summary>
    /// Writes this value as <see cref="WriteTo(ref SimdJsonWriter)"/> does, with the items of its arrays, at every depth, in another
    /// order: reversed, from the one after the last that was shown...
    /// </summary>
    /// <typeparam name="TOrder">What gives the order: a struct, so that the JIT inlines it.</typeparam>
    /// <param name="writer">The writer.</param>
    /// <param name="order">The order.</param>
    public void WriteTo<TOrder>(ref SimdJsonWriter writer, TOrder order)
        where TOrder : struct, ISimdJsonItemOrder
    {
        SimdJsonDocument doc = CheckedDocument();
        writer.WriteTape(doc.Tape, doc.Strings, _index, order);
    }

    /// <summary>This value as minified JSON (allocates).</summary>
    public string ToJsonString() => SimdJsonSerializer.WriteToString(CheckedDocument(), _index);

    /// <summary>The string value for strings, the minified JSON otherwise (allocates).</summary>
    public override string ToString()
    {
        if (_doc is null)
        {
            return string.Empty;
        }
        return ValueKind == SimdJsonValueKind.String ? GetString() : ToJsonString();
    }

    // Never throws, so a stale element shows as such in the debugger instead of an exception.
    private string DebuggerDisplay
    {
        get
        {
            if (_doc is null)
            {
                return "Undefined";
            }
            if (_doc.Generation != _generation)
            {
                return "<stale: the parser has parsed another document>";
            }
            string text = ToJsonString();
            if (text.Length > 120)
            {
                text = string.Concat(text.AsSpan(0, 117), "...");
            }
            return $"{ValueKind}: {text}";
        }
    }

    // ------------------------------------------------------------------ internals

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SimdJsonDocument CheckedDocument()
    {
        SimdJsonDocument? doc = _doc;
        if (doc is null || doc.Generation != _generation)
        {
            ThrowStale(doc);
        }
        return doc;
    }

    // Every read below is bounds-checked: even an element used concurrently with a parse (a misuse, but possible)
    // or kept across 2^32 parses (generation wrap) reads wrong data or throws, never outside the buffers.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Word(SimdJsonDocument doc, int index) => doc.Tape[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte TypeOf(ulong word) => (byte)(word >> 56);

    /// <summary>The value's tape index (tests).</summary>
    internal int TapeIndex => _index;

    /// <summary>Whether <paramref name="word"/> is of type <paramref name="type"/>: compared in 64 bits, the type needs no zero extension from a byte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasType(ulong word, byte type) => word >> 56 == type;

    /// <summary>Tape index of the value that follows the value at <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextIndex(SimdJsonDocument doc, int index) => NextIndex(doc.Tape, index);

    /// <summary>Tape index of the value that follows the value at <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextIndex(ulong[] tape, int index) => NextIndex(tape[index], index);

    /// <summary>Tape index of the value that follows the value at <paramref name="index"/>, whose word is <paramref name="word"/>.</summary>
    /// <remarks>
    /// Branches on the type rather than a table lookup: when they are predicted (the fields of a record come in the same
    /// order), the next index is the current one plus a constant, and a loop over the values of a container does not
    /// wait for the word, then for the table, at each value. With the table, a walk of the demo's records cost twice as
    /// many cycles. The low 5 bits of the types tell them apart: one bit per type, and one test each for the containers
    /// ('[' and '{'), whose word points past their end, and for the numbers ('d', 'l' and 'u'), of two words.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextIndex(ulong word, int index)
    {
        // The type, rotated to the low byte; a shift of a 32-bit value takes the low 5 bits of its count.
        uint bit = 1u << (int)BitOperations.RotateRight(word, 56);
        if ((bit & ContainerBits) != 0)
        {
            return (int)(uint)word;
        }
        if ((bit & NumberBits) != 0)
        {
            return index + 2;
        }
        return index + 1;
    }

    // The types of NextIndex, as bits of their low 5 bits: '[' and '{' share theirs, which no other type has, and
    // those of 'd', 'l' and 'u' differ from those of the others.
    private const uint ContainerBits = 1u << (TapeType.StartArray & 31);
    private const uint NumberBits = (1u << (TapeType.Double & 31)) | (1u << (TapeType.Int64 & 31)) | (1u << (TapeType.UInt64 & 31));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> StringAt(SimdJsonDocument doc, ulong word) => StringAt(doc.Strings, word);

    /// <summary>Whether the string of <paramref name="word"/> (a string or a name) equals <paramref name="utf8Text"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool StringEquals(byte[] strings, ulong word, ReadOnlySpan<byte> utf8Text)
        => ((uint)(word >> TapeType.StringLengthShift) & TapeType.LongString) == Math.Min((uint)utf8Text.Length, TapeType.LongString)
            && SameString(strings, word, utf8Text);

    /// <summary>
    /// Whether the string of <paramref name="word"/> equals <paramref name="utf8Text"/>, whose length the word's length field
    /// matches (see <see cref="StringEquals"/>).
    /// </summary>
    /// <remarks>
    /// Below the marker of long strings, that length is the text's: the span takes it from the text, a constant when the
    /// text is a literal, and the comparison then neither tests the lengths again nor loops.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool SameString(byte[] strings, ulong word, ReadOnlySpan<byte> utf8Text)
    {
        if ((uint)utf8Text.Length >= TapeType.LongString)
        {
            return StringAt(strings, word).SequenceEqual(utf8Text);
        }
        // As in StringAt: the length of the buffer first, and one range test.
        uint available = (uint)strings.Length;
        int offset = (int)(word & 0x7FFFFFFF);
        if ((ulong)(uint)offset + (uint)utf8Text.Length > available)
        {
            ThrowStringOutOfRange();
        }
        return new ReadOnlySpan<byte>(strings, offset, utf8Text.Length).SequenceEqual(utf8Text);
    }

    /// <summary>The unescaped bytes of the string whose tape word is <paramref name="word"/> (see <see cref="TapeType"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> StringAt(byte[] strings, ulong word)
    {
        // The length of the buffer first: the JIT then knows it is not null, and the span drops its null test.
        uint available = (uint)strings.Length;
        int offset = (int)(word & 0x7FFFFFFF);
        uint length = (uint)(word >> TapeType.StringLengthShift) & TapeType.LongString;
        if (length == TapeType.LongString)
        {
            // A string of 32 MiB or more: its length is in the 4 bytes before it. Inline, without a call: around one,
            // the JIT reloads the tape and tests the document's generation again after any name of a loop.
            length = BinaryPrimitives.ReadUInt32LittleEndian(strings.AsSpan(offset - 4, 4));
        }
        if ((ulong)(uint)offset + length > available)
        {
            ThrowStringOutOfRange();
        }
        return new ReadOnlySpan<byte>(strings, offset, (int)length);
    }

    [DoesNotReturn]
    private static void ThrowStringOutOfRange() => throw new ArgumentOutOfRangeException("word");

    private static int ContainerCount(SimdJsonDocument doc, int index, ulong word) => ContainerCount(doc.Tape, index, word);

    /// <summary>Elements of the array, or properties of the object, that opens at <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ContainerCount(ulong[] tape, int index, ulong word)
    {
        int count = (int)((word >> 32) & TapeType.MaxCount);
        return count < TapeType.MaxCount ? count : CountByWalking(tape, index, word);
    }

    /// <summary>The count of a container of 2^24 - 1 children or more (saturated in its tape word).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CountByWalking(ulong[] tape, int index, ulong word)
    {
        int end = (int)(uint)word - 1;
        bool isObject = HasType(word, TapeType.StartObject);
        int count = 0;
        for (int i = index + 1; i < end; count++)
        {
            i = isObject ? NextIndex(tape, i + 1) : NextIndex(tape, i);
        }
        return count;
    }

    /// <summary>Tape type character to <see cref="SimdJsonValueKind"/> (property names, 'k', map to String).</summary>
    private static ReadOnlySpan<byte> KindTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0,
        0, 0, 0, 0, 4, 0, 6, 0, 0, 0, 0, 3, 4, 0, 7, 0, 0, 0, 0, 0, 5, 4, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SimdJsonValueKind KindOf(byte type) => (SimdJsonValueKind)KindTable[type];

    [DoesNotReturn]
    private static void ThrowStale(SimdJsonDocument? doc) => throw new InvalidOperationException(doc is null
        ? "The element is not initialized."
        : "The element belongs to a document that has been replaced by a newer parse.");

    [DoesNotReturn]
    private static void ThrowWrongType(SimdJsonValueKind expected, byte actual)
        => throw new InvalidOperationException($"The value is {KindOf(actual)}, expected {expected}.");

    [DoesNotReturn]
    private static void ThrowNumber(string type)
        => throw new InvalidOperationException($"The value is not a number that fits in {type}.");

    [DoesNotReturn]
    private static void ThrowKeyNotFound() => throw new KeyNotFoundException("The property was not found.");

    [DoesNotReturn]
    private static void ThrowIndexOutOfRange() => throw new IndexOutOfRangeException();
}
