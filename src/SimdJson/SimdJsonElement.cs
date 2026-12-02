using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using SimdJson.Internal;

namespace SimdJson;

/// <summary>
/// A JSON value inside a <see cref="SimdJsonDocument"/>: a 16-byte handle (document, tape index, generation).
/// </summary>
/// <remarks>
/// An element is valid until its parser parses another document; after that, any access throws
/// <see cref="InvalidOperationException"/>. Strings are exposed as unescaped UTF-8 spans that point into the
/// document: copy them if you need them after the next parse.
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
        get
        {
            if (_doc is null)
            {
                return SimdJsonValueKind.Undefined;
            }
            return KindOf(TypeOf(Word(CheckedDocument(), _index)));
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
        byte type = TypeOf(Word(CheckedDocument(), _index));
        if (type == TapeType.True)
        {
            return true;
        }
        if (type != TapeType.False)
        {
            ThrowWrongType(SimdJsonValueKind.True, type);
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
    public long GetInt64()
    {
        if (!TryGetInt64(out long value))
        {
            ThrowNumber("Int64");
        }
        return value;
    }

    /// <summary>Gets an integer that fits in an <see cref="long"/> without throwing.</summary>
    public bool TryGetInt64(out long value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) == TapeType.Int64)
        {
            value = (long)Word(doc, _index + 1);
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
    public double GetDouble()
    {
        if (!TryGetDouble(out double value))
        {
            ThrowNumber("Double");
        }
        return value;
    }

    /// <summary>Gets any number as a <see cref="double"/> without throwing.</summary>
    public bool TryGetDouble(out double value)
    {
        SimdJsonDocument doc = CheckedDocument();
        byte type = TypeOf(Word(doc, _index));
        ulong raw = Word(doc, _index + 1);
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
    public ReadOnlySpan<byte> GetUtf8String()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) != TapeType.String)
        {
            ThrowWrongType(SimdJsonValueKind.String, TypeOf(word));
        }
        return StringAt(doc, word);
    }

    /// <summary>Gets the unescaped UTF-8 bytes of a string without throwing.</summary>
    public bool TryGetUtf8String(out ReadOnlySpan<byte> value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) != TapeType.String)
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
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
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
        => TryGetUtf8String(out ReadOnlySpan<byte> value) && value.SequenceEqual(utf8Text);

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
        if (TypeOf(word) != TapeType.StartArray)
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
        if (TypeOf(word) != TapeType.StartArray)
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
    public SimdJsonArrayEnumerator EnumerateArray()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) != TapeType.StartArray)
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
        if (TypeOf(word) != TapeType.StartObject)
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

    /// <summary>The value of a property (first match, linear scan).</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement GetProperty(ReadOnlySpan<byte> utf8PropertyName)
    {
        if (!TryGetProperty(utf8PropertyName, out SimdJsonElement value))
        {
            ThrowKeyNotFound();
        }
        return value;
    }

    /// <summary>The value of a property (first match, linear scan).</summary>
    /// <exception cref="KeyNotFoundException">The object has no such property.</exception>
    public SimdJsonElement GetProperty(ReadOnlySpan<char> propertyName)
    {
        if (!TryGetProperty(propertyName, out SimdJsonElement value))
        {
            ThrowKeyNotFound();
        }
        return value;
    }

    /// <summary>Looks up a property by UTF-8 name.</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    public bool TryGetProperty(ReadOnlySpan<byte> utf8PropertyName, out SimdJsonElement value)
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) != TapeType.StartObject)
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }

        int end = (int)(uint)word - 1;
        int i = _index + 1;
        ref byte strings = ref MemoryMarshal.GetArrayDataReference(doc.Strings);
        while (i < end)
        {
            int offset = (int)(Word(doc, i) & TapeType.PayloadMask);
            int length = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref strings, offset));
            if (length == utf8PropertyName.Length
                && MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref strings, offset + 4), length).SequenceEqual(utf8PropertyName))
            {
                value = new SimdJsonElement(doc, i + 1, _generation);
                return true;
            }
            i = NextIndex(doc, i + 1);
        }
        value = default;
        return false;
    }

    /// <summary>Looks up a property by name (compared to the UTF-8 keys without allocating).</summary>
    /// <exception cref="InvalidOperationException">The value is not an object.</exception>
    public bool TryGetProperty(ReadOnlySpan<char> propertyName, out SimdJsonElement value)
    {
        // Short names: transcode once to UTF-8 on the stack, then compare bytes.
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
        if (TypeOf(word) != TapeType.StartObject)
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
    public SimdJsonObjectEnumerator EnumerateObject()
    {
        SimdJsonDocument doc = CheckedDocument();
        ulong word = Word(doc, _index);
        if (TypeOf(word) != TapeType.StartObject)
        {
            ThrowWrongType(SimdJsonValueKind.Object, TypeOf(word));
        }
        return new SimdJsonObjectEnumerator(doc, _index + 1, (int)(uint)word - 1, _generation);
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
        TapeJsonWriter.Write(doc, _index, writer);
    }

    /// <summary>This value as minified JSON (allocates).</summary>
    public string ToJsonString()
    {
        var buffer = new ArrayBufferWriter<byte>();
        WriteTo(buffer);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Word(SimdJsonDocument doc, int index)
        => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(doc.Tape), index);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte TypeOf(ulong word) => (byte)(word >> 56);

    /// <summary>Tape index of the value that follows the value at <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextIndex(SimdJsonDocument doc, int index)
    {
        ulong word = Word(doc, index);
        byte type = TypeOf(word);
        if (type == TapeType.StartObject || type == TapeType.StartArray)
        {
            return (int)(uint)word;
        }
        return type is TapeType.Int64 or TapeType.UInt64 or TapeType.Double ? index + 2 : index + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<byte> StringAt(SimdJsonDocument doc, ulong word)
    {
        int offset = (int)(word & TapeType.PayloadMask);
        ref byte strings = ref MemoryMarshal.GetArrayDataReference(doc.Strings);
        int length = Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref strings, offset));
        return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref strings, offset + 4), length);
    }

    private static int ContainerCount(SimdJsonDocument doc, int index, ulong word)
    {
        int count = (int)((word >> 32) & TapeType.MaxCount);
        if (count < TapeType.MaxCount)
        {
            return count;
        }

        // Saturated: count by walking.
        int end = (int)(uint)word - 1;
        bool isObject = TypeOf(word) == TapeType.StartObject;
        count = 0;
        for (int i = index + 1; i < end; count++)
        {
            i = isObject ? NextIndex(doc, i + 1) : NextIndex(doc, i);
        }
        return count;
    }

    internal static SimdJsonValueKind KindOf(byte type) => type switch
    {
        TapeType.StartObject => SimdJsonValueKind.Object,
        TapeType.StartArray => SimdJsonValueKind.Array,
        TapeType.String => SimdJsonValueKind.String,
        TapeType.Int64 or TapeType.UInt64 or TapeType.Double => SimdJsonValueKind.Number,
        TapeType.True => SimdJsonValueKind.True,
        TapeType.False => SimdJsonValueKind.False,
        TapeType.Null => SimdJsonValueKind.Null,
        _ => SimdJsonValueKind.Undefined,
    };

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStale(SimdJsonDocument? doc) => throw new InvalidOperationException(doc is null
        ? "The element is not initialized."
        : "The element belongs to a document that has been replaced by a newer parse.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowWrongType(SimdJsonValueKind expected, byte actual)
        => throw new InvalidOperationException($"The value is {KindOf(actual)}, expected {expected}.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNumber(string type)
        => throw new InvalidOperationException($"The value is not a number that fits in {type}.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowKeyNotFound() => throw new KeyNotFoundException("The property was not found.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowIndexOutOfRange() => throw new IndexOutOfRangeException();
}
