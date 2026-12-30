using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

// Reading without a tape. A typed read visits a document once, in order, and knows what it expects: the offsets that
// stage 1 found are enough, and the tape would only be written to be read once. The members of this file read them; the
// getters of SimdJsonReader.cs start with the test of the mode.
//
// What the tape builder checks for a whole document is checked here as the read advances: the separators and the depth by
// ReadProperty and ReadElement, the literals when the reader moves to one, numbers and escapes by the getters and Skip.
// Nothing here says why a document is refused: the read stops (Stop), returns false, and the parser reads the
// document again from a tape, which gives the error, its message and its path.
public ref partial struct SimdJsonReader
{
    /// <summary>The structurals that <see cref="GetCountHint"/> looks at.</summary>
    private const int CountWindow = 64;

    /// <summary>Where <see cref="Unescape"/> writes: <see cref="Utf8Text"/> looks at the 3 bytes before a text.</summary>
    private const int UnescapeStart = 3;

    /// <summary>A reader without a tape, on the array or object at structural <paramref name="start"/>.</summary>
    /// <param name="input">The text.</param>
    /// <param name="index">The structurals of <paramref name="input"/>, ended by <see cref="EndIndex"/>.</param>
    /// <param name="start">The first structural of the value, an opening bracket.</param>
    /// <param name="count">The number of structurals.</param>
    /// <param name="strings">Room to unescape a string: as many bytes as the text, and the slack of <see cref="StringParser"/>.</param>
    /// <param name="maxDepth">The largest depth accepted.</param>
    /// <param name="mayEscape">Whether the text may have a backslash: false spares a look at each string.</param>
    /// <param name="text">What makes the strings; this reader alone uses it.</param>
    /// <param name="numbers">The buffers to parse arrays of numbers eight at a time; <c>null</c> when the CPU cannot.</param>
    /// <param name="skipSkippable">What <see cref="SkipSkippableMembers"/> is.</param>
    internal SimdJsonReader(ReadOnlySpan<byte> input, uint[] index, int start, int count, byte[] strings, int maxDepth, bool mayEscape, Utf8Text text, NumberScratch? numbers, bool skipSkippable)
    {
        _doc = null!;
        _strings = strings;
        _input = input;
        _index = index;
        _count = count;
        _maxDepth = maxDepth;
        _mayEscape = mayEscape;
        _text = text;
        _numbers = numbers;
        _skipSkippable = skipSkippable;
        _position = start;
        _at = (int)index[start];
        _tokenType = input[_at] == (byte)'{' ? SimdJsonTokenType.StartObject : SimdJsonTokenType.StartArray;
    }

    /// <summary>
    /// Writes the four entries that a reader without a tape may read past the last structural: they point to the closing
    /// bracket at structural <paramref name="bracket"/>, which is no separator, no name and no value. Read as the end of a
    /// container, it is refused by its position.
    /// </summary>
    internal static void EndIndex(uint[] index, int count, int bracket) => index.AsSpan(count, 4).Fill(index[bracket]);

    /// <summary>Whether the reader has no tape: its value is read once, in order.</summary>
    internal readonly bool IsWithoutTape => _index is not null;

    /// <summary>
    /// Where the reader is in a typed read that goes through the text once: its value at the start of an array is what
    /// <see cref="GrowList"/> and <see cref="GrowArray"/> ask for.
    /// </summary>
    public readonly int Position => _position;

    /// <summary>Whether the read stopped at a type that reads only from a tape (<see cref="ISimdJsonSerializable{TSelf}.ReadsWithoutTape"/>).</summary>
    internal readonly bool NeedsTape => _needsTape;

    // ------------------------------------------------------------------ moving

    /// <summary>
    /// Moves to the value of the next property of an object, from the start of the object or from the end of the value of
    /// the property before.
    /// </summary>
    /// <param name="name">The unescaped UTF-8 bytes of the property's name, valid until the next call on the reader.</param>
    /// <returns>
    /// true on the value of a property; false otherwise, and <see cref="TokenType"/> is then
    /// <see cref="SimdJsonTokenType.EndObject"/> at the end of the object. When it is anything else, the read cannot go on:
    /// return false.
    /// </returns>
    /// <remarks>
    /// <para>Shorter and faster than <see cref="Read"/> on the name, then on the value:</para>
    /// <code>
    /// while (reader.ReadProperty(out ReadOnlySpan&lt;byte&gt; name))
    /// {
    ///     // Read the value, or Skip it.
    /// }
    /// if (reader.TokenType != SimdJsonTokenType.EndObject) return false;
    /// </code>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadProperty(out ReadOnlySpan<byte> name)
    {
        uint[]? index = _index;
        if (index is null)
        {
            return ReadPropertyFromTape(out name);
        }
        // One range check for the four entries: a comma, a name, a colon and a value.
        int position = _position + 1;
        ReadOnlySpan<uint> next = new(index, position, 4);
        int at = (int)next[0];
        int colon;
        int value;
        if (_tokenType != SimdJsonTokenType.StartObject)
        {
            if (_input[at] != (byte)',')
            {
                name = default;
                return End(position, at, SimdJsonTokenType.EndObject);
            }
            at = (int)next[1];
            colon = (int)next[2];
            value = (int)next[3];
            position += 3;
        }
        else
        {
            if (!Enter())
            {
                name = default;
                return false;
            }
            colon = (int)next[1];
            value = (int)next[2];
            position += 2;
        }
        if (_input[at] != (byte)'"' || _input[colon] != (byte)':')
        {
            name = default;
            return EndOfEmptyObject();
        }
        name = Text(at, colon);
        if (_mayEscape && HasBackslash(at + 1, name))
        {
            name = Unescape(at + 1);
            if (name.IsEmpty)
            {
                return Stop();
            }
        }
        return MoveTo(position, value);
    }

    /// <summary>
    /// <see cref="ReadProperty(out ReadOnlySpan{byte})"/> with the name as a new <see cref="string"/>, for the keys of a dictionary.
    /// </summary>
    /// <param name="key">The property's name.</param>
    /// <returns>true on the value of a property; false otherwise (see <see cref="ReadProperty(out ReadOnlySpan{byte})"/>).</returns>
    public bool ReadProperty([NotNullWhen(true)] out string? key)
    {
        if (ReadProperty(out ReadOnlySpan<byte> name))
        {
            key = NewString(name);
            return true;
        }
        key = null;
        return false;
    }

    /// <summary>
    /// <see cref="ReadProperty(out string)"/> for names that come again and again, those of labels for instance: the
    /// <see cref="string"/> of the last time if it is still known, otherwise a new one (see <see cref="SimdJsonRepeatedAttribute"/>).
    /// </summary>
    /// <param name="key">The property's name.</param>
    /// <returns>true on the value of a property; false otherwise (see <see cref="ReadProperty(out ReadOnlySpan{byte})"/>).</returns>
    public bool ReadRepeatedProperty([NotNullWhen(true)] out string? key)
    {
        if (ReadProperty(out ReadOnlySpan<byte> name))
        {
            key = NewRepeatedString(name);
            return true;
        }
        key = null;
        return false;
    }

    /// <summary>
    /// After the value of a property, moves to the value of the next one if it is the one expected: a shortcut for documents
    /// that give the properties in a known order. Use <see cref="ReadProperty(out ReadOnlySpan{byte})"/> when it returns false.
    /// </summary>
    /// <param name="nameAndColon">The name as JSON writes it, quotes included, and the colon: <c>"\"id\":"u8</c>.</param>
    /// <returns>
    /// true on the value; false otherwise, for <see cref="ReadProperty(out ReadOnlySpan{byte})"/> to go on from there: the next
    /// property is another one or is written differently, there is none, or the document is parsed.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadProperty(ReadOnlySpan<byte> nameAndColon)
    {
        uint[]? index = _index;
        if (index is null)
        {
            return false;
        }
        int position = _position + 1;
        ReadOnlySpan<uint> next = new(index, position, 4);
        // The name ends with its quote, so that the colon is the next structural.
        return _input[(int)next[0]] == (byte)',' && _input.Slice((int)next[1]).StartsWith(nameAndColon) && MoveTo(position + 3, (int)next[3]);
    }

    /// <summary>
    /// Moves to the next element of an array, from the start of the array or from the end of the element before.
    /// </summary>
    /// <returns>
    /// true on an element; false otherwise, and <see cref="TokenType"/> is then <see cref="SimdJsonTokenType.EndArray"/> at the
    /// end of the array. When it is anything else, the read cannot go on: return false.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ReadElement()
    {
        uint[]? index = _index;
        if (index is null)
        {
            return Read() && _tokenType != SimdJsonTokenType.EndArray;
        }
        int position = _position + 1;
        ReadOnlySpan<uint> next = new(index, position, 2);
        int at = (int)next[0];
        bool end;
        if (_tokenType != SimdJsonTokenType.StartArray)
        {
            end = _input[at] != (byte)',';
            if (!end)
            {
                at = (int)next[1];
                position++;
            }
        }
        else
        {
            if (!Enter())
            {
                return false;
            }
            end = _input[at] == (byte)']';
        }
        return end ? End(position, at, SimdJsonTokenType.EndArray) : MoveTo(position, at);
    }

    /// <summary>Reads the current value with the implementation of its type, <typeparamref name="T"/>, and checks that it read all of it.</summary>
    /// <param name="value">The value; <c>null</c> for a JSON <c>null</c> when <typeparamref name="T"/> is a class.</param>
    /// <returns>true on success, on the last token of the value; false when it does not fit: return false in turn.</returns>
    public bool TryReadValue<T>(out T? value)
        where T : ISimdJsonSerializable<T>
    {
        if (_index is not null)
        {
            if (!T.ReadsWithoutTape)
            {
                value = default;
                _needsTape = true;
                return Stop();
            }
            int depth = _depth;
            bool container = _tokenType is SimdJsonTokenType.StartObject or SimdJsonTokenType.StartArray;
            return T.TryReadJson(ref this, out value)
                && ((_depth == depth && (_tokenType is SimdJsonTokenType.EndObject or SimdJsonTokenType.EndArray) == container) || Stop());
        }
        int last = SimdJsonElement.NextIndex(_word, _current);
        last -= _tokenType == SimdJsonTokenType.Number ? 2 : 1;
        if (!T.TryReadJson(ref this, out value))
        {
            return false;
        }
        // Before the end of its value, the implementation would leave the rest of it to the caller, as other values.
        return _current == last || Fail(SimdJsonError.InvalidValue, typeof(T).Name + " (its TryReadJson returned before the end of its value)");
    }

    /// <summary>
    /// Reads the current value as JSON, whatever it is: to keep a value whose shape is not known, pass it on
    /// (<see cref="SimdJsonWriter.WriteRaw(ReadOnlySpan{byte})"/>) or read it later.
    /// </summary>
    /// <param name="utf8Json">
    /// The value as the document has it, with its whitespace, its escapes and every digit of its numbers. It points into the text
    /// given to the parser: copy it to keep it longer.
    /// </param>
    /// <returns>true on success, on the last token of the value; false when it is not valid JSON: return false in turn.</returns>
    /// <remarks>
    /// A reader from <see cref="SimdJsonElement.CreateReader"/> has no text. It gives the value written again, in a new array, as
    /// <see cref="SimdJsonElement.WriteTo(IBufferWriter{byte})"/> writes it: without whitespace, and with the shortest form of its numbers.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The token is not the start of a value.</exception>
    public bool TryReadRawValue(out ReadOnlySpan<byte> utf8Json)
    {
        if (_tokenType is SimdJsonTokenType.None or SimdJsonTokenType.EndObject or SimdJsonTokenType.EndArray or SimdJsonTokenType.PropertyName)
        {
            ThrowWrongToken("the start of a value");
        }
        if (_index is null)
        {
            utf8Json = ReadRawValueFromTape();
            return true;
        }
        int start = _at;
        SkipText();
        switch (_tokenType)
        {
            case SimdJsonTokenType.None:
                utf8Json = default;
                return false;
            case SimdJsonTokenType.String:
                utf8Json = TryGetNext(out int next) ? _input.Slice(start, Text(start, next).Length + 2) : default;
                return !utf8Json.IsEmpty;
            case SimdJsonTokenType.EndObject:
            case SimdJsonTokenType.EndArray:
                utf8Json = _input.Slice(start, _at + 1 - start);
                return true;
            default:
                utf8Json = _input.Slice(start, ScalarLength(start));
                return true;
        }
    }

    /// <summary>
    /// The number of elements of the array, or of properties of the object, that the reader is at the start of, to size what
    /// will hold them: 0 when it is not known. Exact when the document is parsed; a typed read that goes through the text once
    /// knows it only for a few strings, numbers and literals.
    /// </summary>
    /// <exception cref="InvalidOperationException">The token is not the start of an array or of an object.</exception>
    public readonly int GetCountHint()
    {
        if (_tokenType is not (SimdJsonTokenType.StartArray or SimdJsonTokenType.StartObject))
        {
            ThrowWrongToken("the start of an array or of an object");
        }
        uint[]? index = _index;
        if (index is null)
        {
            CheckGeneration();
            return SimdJsonElement.ContainerCount(_doc.Tape, _current, _word);
        }
        // Without a tape, only values that are one structural each are counted: a separator follows each of them.
        ReadOnlySpan<uint> window = index.AsSpan(_position + 1, Math.Min(CountWindow, _count - _position - 1));
        if (window.IsEmpty || _input[(int)window[0]] is (byte)']' or (byte)'}')
        {
            return 0;
        }
        int step = _tokenType == SimdJsonTokenType.StartArray ? 2 : 4; // a value and a comma; a name, a colon, a value and a comma
        int count = 0;
        for (int i = step - 1; i < window.Length; i += step)
        {
            byte c = _input[(int)window[i]];
            if (c != (byte)',')
            {
                // The end, unless it is that of an empty container, itself a value.
                return c is (byte)']' or (byte)'}' && _input[(int)window[i - 1]] is not ((byte)'[' or (byte)'{') ? count + 1 : 0;
            }
            count++;
        }
        return 0;
    }

    /// <summary>
    /// Makes room in a list that is full, whose length <see cref="GetCountHint"/> did not know: for all the elements of the
    /// array when they are made like those read, for as many as the text is likely to hold otherwise.
    /// </summary>
    /// <param name="list">The elements read before the current one, which the reader is at the end of.</param>
    /// <param name="start">The <see cref="Position"/> of the start of the array.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly void GrowList<T>(List<T> list, int start) => list.Capacity = GetCapacity(list.Count, start, out _);

    /// <summary>
    /// Makes room in an array that is full, as <see cref="GrowList"/> does, until <see cref="TrimArray"/>. Unless the number of
    /// elements is found, they go to an array of the shared pool.
    /// </summary>
    /// <param name="array">A new array, or the one of the call before, full of the elements read before the current one.</param>
    /// <param name="start">The <see cref="Position"/> of the start of the array.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public readonly void GrowArray<T>(ref T[] array, int start)
    {
        int capacity = GetCapacity(array.Length, start, out bool exact);
        T[] larger = exact ? new T[capacity] : ArrayPool<T>.Shared.Rent(Math.Max(16, capacity));
        array.CopyTo(larger, 0);
        ReturnArray(array);
        array = larger;
    }

    /// <summary>The room for an array of which <paramref name="count"/> elements are read, and the current one.</summary>
    /// <param name="count">The number of elements before the current one, which the reader is at the end of.</param>
    /// <param name="start">The structural of the start of the array.</param>
    /// <param name="exact">Whether it is the number of elements: only a hint too, since what follows is not checked yet.</param>
    /// <returns>More than <paramref name="count"/>.</returns>
    private readonly int GetCapacity(int count, int start, out bool exact)
    {
        exact = false;
        int doubled = Math.Max(4, 2 * count), known = count + 1;
        uint[]? index = _index;
        int stride = (_position + 1 - start) / known;   // the structurals of an element and of the comma after it
        if (index is null || stride <= 0 || _position >= _count - 1)
        {
            return doubled;
        }
        // From the end of an element to that of the next, as long as it ends with the same bracket and a separator follows.
        ReadOnlySpan<uint> left = index.AsSpan(_position, _count - _position);
        byte last = _input[(int)left[0]];
        bool brackets = last is (byte)'}' or (byte)']';
        int more = (left.Length - 2) / stride, end = 1 + (more * stride);
        if (more <= CountWindow && _input[(int)left[end]] == (byte)']' && (!brackets || _input[(int)left[end - 1]] == last))
        {
            exact = true;   // the array goes to the end of the text, but for less than an element
            return known + more;
        }
        for (int i = 1, steps = 0; i < left.Length && steps < CountWindow; i += stride, steps++, known++)
        {
            byte c = _input[(int)left[i]];
            if (brackets && _input[(int)left[i - 1]] != last)
            {
                break;
            }
            if (c != (byte)',')
            {
                exact = c == (byte)']';
                if (exact)
                {
                    return known;
                }
                break;
            }
        }
        // They are not all alike, or they are many: as many as the rest of the text has room for, if that is likely.
        int most = count + 1 + more;
        return most <= 16 * known ? most + (most / 8) : Math.Max(doubled, known);
    }

    /// <summary>Replaces an array that <see cref="GrowArray"/> made larger than its elements by one of their number.</summary>
    /// <param name="array">The array, whose first <paramref name="count"/> elements are kept.</param>
    /// <param name="count">The number of elements.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TrimArray<T>(ref T[] array, int count)
    {
        T[] exact = array.AsSpan(0, count).ToArray();
        ReturnArray(array);
        array = exact;
    }

    /// <summary>
    /// Gives an array to the pool if it has a length of the pool. It comes from there, or it is a new one that nothing else
    /// holds: either way it is the caller's to give.
    /// </summary>
    private static void ReturnArray<T>(T[] array)
    {
        if (array.Length >= 16 && BitOperations.IsPow2(array.Length))
        {
            ArrayPool<T>.Shared.Return(array, clearArray: RuntimeHelpers.IsReferenceOrContainsReferences<T>());
        }
    }

    // ------------------------------------------------------------------ raw values from a tape

    private ReadOnlySpan<byte> ReadRawValueFromTape()
    {
        CheckGeneration();
        if (_input.IsEmpty)
        {
            var written = new ArrayBufferWriter<byte>();
            GetElement().WriteTo(written);
            Skip();
            return written.WrittenSpan;
        }
        int start = FindText(_current);
        Skip(); // to the closing bracket of a container
        return _input[start..EndOfText(FindText(_current), _word)];
    }

    /// <summary>
    /// Where the token at <paramref name="index"/> on the tape starts in the text. The tape says it for numbers only, so the
    /// tokens are followed in both, from the last one found: the raw values of a document go through its text once, all together.
    /// </summary>
    private int FindText(int index)
    {
        int at = _textAt;
        int i = _textIndex;
        while (true)
        {
            while (_input[at] is (byte)' ' or (byte)'\n' or (byte)'\r' or (byte)'\t' or (byte)',' or (byte)':')
            {
                at++;
            }
            if (i >= index)
            {
                _textAt = at;
                _textIndex = i;
                return at;
            }
            ulong word = _tape[i];
            at = EndOfText(at, word);
            i += TokenTable[(byte)(word >> 56)] == (byte)SimdJsonTokenType.Number ? 2 : 1;
        }
    }

    /// <summary>Where the token of <paramref name="word"/>, which starts at <paramref name="at"/>, ends in the text.</summary>
    private readonly int EndOfText(int at, ulong word)
    {
        switch ((SimdJsonTokenType)TokenTable[(byte)(word >> 56)])
        {
            case SimdJsonTokenType.String:
            case SimdJsonTokenType.PropertyName:
                at++;
                while (true)
                {
                    at += _input.Slice(at).IndexOfAny((byte)'"', (byte)'\\');
                    if (_input[at] == (byte)'"')
                    {
                        return at + 1;
                    }
                    at += 2; // the backslash, and what it escapes
                }
            case SimdJsonTokenType.Number:
            case SimdJsonTokenType.True:
            case SimdJsonTokenType.False:
            case SimdJsonTokenType.Null:
                return at + ScalarLength(at);
            default:
                return at + 1;
        }
    }

    /// <summary>The length of the number or of the literal at <paramref name="at"/>, which is valid.</summary>
    private readonly int ScalarLength(int at)
    {
        ReadOnlySpan<byte> text = _input.Slice(at);
        int length = 1;
        while (length < text.Length && !CharTables.IsStructuralOrWhitespace(text[length]))
        {
            length++;
        }
        return length;
    }

    // ------------------------------------------------------------------ without a tape

    private bool ReadPropertyFromTape(out ReadOnlySpan<byte> name)
    {
        if (!Read() || _tokenType != SimdJsonTokenType.PropertyName)
        {
            name = default;
            return false;
        }
        name = CurrentString();
        return Read();
    }

    /// <summary>
    /// Moves to the value at <paramref name="at"/>, structural <paramref name="position"/>. A literal is checked here, so that
    /// <see cref="TokenType"/> tells it: the generated code tests <c>null</c> on it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MoveTo(int position, int at)
    {
        SimdJsonTokenType type = (SimdJsonTokenType)ValueTable[_input[at]];
        _position = position;
        _at = at;
        _tokenType = type;
        // One test for None and the literals.
        return (uint)type - 1 <= (uint)SimdJsonTokenType.Number - 1 || IsLiteral(type);
    }

    /// <summary>Whether the literal that starts like <paramref name="type"/> is that one, followed by what may follow a value.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool IsLiteral(SimdJsonTokenType type)
    {
        if (type != SimdJsonTokenType.None)
        {
            // The four last characters: of "false", "alse". No branch on which of the three it is, since Booleans look random.
            int skip = type == SimdJsonTokenType.False ? 1 : 0;
            uint word = LiteralWords[(int)type];
            ReadOnlySpan<byte> text = _input.Slice(_at + skip);
            if (text.Length > 4 && BinaryPrimitives.ReadUInt32LittleEndian(text) == word && CharTables.IsStructuralOrWhitespace(text[4]))
            {
                return true;
            }
        }
        return Stop();
    }

    /// <summary>Counts a container that the read enters.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Enter()
    {
        int depth = _depth;
        _depth = depth + 1;
        return depth < _maxDepth || Stop();
    }

    /// <summary>
    /// Moves to the closing bracket that <paramref name="end"/> says, if it is at <paramref name="at"/>, structural
    /// <paramref name="position"/>. Returns false.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool End(int position, int at, SimdJsonTokenType end)
    {
        if (_input[at] != (end == SimdJsonTokenType.EndObject ? (byte)'}' : (byte)']') || position >= _count)
        {
            return Stop();
        }
        _position = position;
        _at = at;
        _tokenType = end;
        _depth--;
        return false;
    }

    /// <summary><see cref="End"/> after a name or a colon was not found: right only for an object without properties.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool EndOfEmptyObject()
        => _tokenType == SimdJsonTokenType.StartObject ? End(_position + 1, (int)_index![_position + 1], SimdJsonTokenType.EndObject) : Stop();

    /// <summary>
    /// Ends the read: no value here, and no property or element from here, since the entries after the last structural are
    /// neither separators nor, by their position, the end of a container. Returns false.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool Stop()
    {
        _position = _count - 1;
        _tokenType = SimdJsonTokenType.None;
        return false;
    }

    /// <summary>
    /// Whether the current value is a string, a number or a literal with nothing left to check, as most members that a type does not
    /// have are: a string without a backslash, whose bytes stage 1 has checked, or a literal, which <see cref="MoveTo"/> has. A number
    /// is checked here, and not converted.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool IsCheckedScalar() => _tokenType switch
    {
        SimdJsonTokenType.String => TryGetNext(out int next) && !(_mayEscape && HasBackslash(_at + 1, Text(_at, next))),
        SimdJsonTokenType.Number => SkippedText.IsSupported && TryGetNext(out _) && SkippedText.IsScalar(_input, _at),
        SimdJsonTokenType.True or SimdJsonTokenType.False or SimdJsonTokenType.Null => true,
        _ => false,
    };

    /// <summary>
    /// <see cref="Skip"/> without a tape: reads the current value to its end, checked as the tape builder checks it, since the
    /// document has to be valid as a whole.
    /// </summary>
    private void SkipText()
    {
        if (SkippedText.IsSupported && _tokenType is SimdJsonTokenType.StartObject or SimdJsonTokenType.StartArray)
        {
            if (SkippedText.TryFindEnd(_input, _index.AsSpan(_position, _count - _position), _maxDepth - _depth, _mayEscape, out int end))
            {
                _position += end;
                _at = (int)_index![_position];
                _tokenType = _tokenType == SimdJsonTokenType.StartObject ? SimdJsonTokenType.EndObject : SimdJsonTokenType.EndArray;
            }
            else
            {
                Stop();
            }
            return;
        }
        ulong arrays = 0;   // the containers open, one bit each: whether it is an array
        int open = 0;
        while (true)
        {
            switch (_tokenType)
            {
                case SimdJsonTokenType.String:
                    if (!TryGetText(out _))
                    {
                        Stop();
                        return;
                    }
                    break;
                case SimdJsonTokenType.Number:
                    if (!TryParseNumber(out _, out _))
                    {
                        Stop();
                        return;
                    }
                    break;
                case SimdJsonTokenType.StartObject:
                case SimdJsonTokenType.StartArray:
                    if (open == 64)
                    {
                        Stop(); // deeper than the bits: from a tape
                        return;
                    }
                    arrays = (arrays << 1) | (_tokenType == SimdJsonTokenType.StartArray ? 1UL : 0);
                    open++;
                    break;
            }
            while (true)
            {
                if (open == 0 || ((arrays & 1) != 0 ? ReadElement() : ReadProperty(out ReadOnlySpan<byte> _)))
                {
                    break;
                }
                if (_tokenType == SimdJsonTokenType.None)
                {
                    return;
                }
                arrays >>= 1;
                open--;
            }
            if (open == 0)
            {
                return;
            }
        }
    }

    // ------------------------------------------------------------------ texts

    /// <summary>
    /// The text between the quotes of the string at <paramref name="at"/>, which only whitespace separates from the structural
    /// at <paramref name="next"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly ReadOnlySpan<byte> Text(int at, int next)
    {
        int end = next - 1;
        if (_input[end] != (byte)'"')
        {
            end = ClosingQuote(end);
        }
        return _input.Slice(at + 1, end - at - 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly int ClosingQuote(int end)
    {
        while (_input[end] != (byte)'"')
        {
            end--;
        }
        return end;
    }

    /// <summary>The offset of the structural after the current one; false when there is none, for the last value of a truncated text.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryGetNext(out int next)
    {
        next = (int)_index![_position + 1];
        return next > _at;
    }

    /// <summary>Whether <paramref name="text"/>, at <paramref name="start"/> in the input, has a backslash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool HasBackslash(int start, ReadOnlySpan<byte> text)
    {
        if (Vector256.IsHardwareAccelerated && text.Length <= 32 && start + 32 <= _input.Length)
        {
            uint backslashes = Vector256.Equals(Vector256.Create(_input.Slice(start, 32)), Vector256.Create((byte)'\\')).ExtractMostSignificantBits();
            return (backslashes & LowBits(text.Length)) != 0;
        }
        if (AdvSimd.IsSupported && (uint)(text.Length - 1) < 16 && start + 16 <= _input.Length)
        {
            Vector128<byte> bytes = Vector128.Create(_input.Slice(start, 16));
            return (ByteMask.Of(Vector128.Equals(bytes, Vector128.Create((byte)'\\'))) & ByteMask.FirstBytes(text.Length)) != 0;
        }
        if (AdvSimd.IsSupported && (uint)(text.Length - 16) <= 16)
        {
            // The first 16 bytes and the last 16, some of which are in both.
            Vector128<byte> backslash = Vector128.Create((byte)'\\');
            return (Vector128.Equals(Vector128.Create(text), backslash) | Vector128.Equals(Vector128.Create(text.Slice(text.Length - 16)), backslash)) != Vector128<byte>.Zero;
        }
        return ContainsBackslash(text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool ContainsBackslash(ReadOnlySpan<byte> text) => text.Contains((byte)'\\');

    /// <summary>A bit for each of the first <paramref name="count"/> bytes, 32 at most.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LowBits(int count) => (uint)((1UL << count) - 1);

    /// <summary>
    /// Unescapes the string whose text starts at <paramref name="start"/> and has a backslash; valid until the next one. Empty
    /// when an escape is invalid: a valid one gives a byte at least.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly ReadOnlySpan<byte> Unescape(int start)
    {
        _strings.AsSpan(0, UnescapeStart).Clear();
        int end = StringParser.Parse(_input, start, _strings, UnescapeStart);
        return end < 0 ? default : _strings.AsSpan(UnescapeStart, end - UnescapeStart);
    }

    /// <summary>The bytes of the current string, unescaped; false when an escape is invalid.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private readonly bool TryGetText(out ReadOnlySpan<byte> text)
    {
        if (!TryGetNext(out int next))
        {
            text = default;
            return false;
        }
        text = Text(_at, next);
        if (_mayEscape && HasBackslash(_at + 1, text))
        {
            text = Unescape(_at + 1);
            return !text.IsEmpty;
        }
        return true;
    }

    /// <summary><see cref="TryGetText"/> for the getters that cannot fail: the read ends on the exception, and starts again from a tape.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly ReadOnlySpan<byte> CurrentText()
        => TryGetText(out ReadOnlySpan<byte> text) ? text : throw new InvalidOperationException("The string has an invalid escape.");

    /// <summary>The current string as a new <see cref="string"/>; <c>null</c> when an escape is invalid.</summary>
    private readonly string? NewCurrentString()
    {
        if (!TryGetNext(out int next))
        {
            return null;
        }
        int start = _at + 1;
        ReadOnlySpan<byte> text = Text(_at, next);
        if (Vector256.IsHardwareAccelerated && text.Length <= 32 && start + 32 <= _input.Length)
        {
            // One look at the bytes tells both a backslash and a character that is not ASCII.
            Vector256<byte> bytes = Vector256.Create(_input.Slice(start, 32));
            uint mask = LowBits(text.Length);
            if (!_mayEscape || (Vector256.Equals(bytes, Vector256.Create((byte)'\\')).ExtractMostSignificantBits() & mask) == 0)
            {
                return (bytes.ExtractMostSignificantBits() & mask) == 0 ? Encoding.Latin1.GetString(text) : _text!.NewString(_input, start, text.Length);
            }
        }
        else if (AdvSimd.IsSupported && (uint)(text.Length - 1) < 16 && start + 16 <= _input.Length)
        {
            Vector128<byte> bytes = Vector128.Create(_input.Slice(start, 16));
            ulong mask = ByteMask.FirstBytes(text.Length);
            if (!_mayEscape || (ByteMask.Of(Vector128.Equals(bytes, Vector128.Create((byte)'\\'))) & mask) == 0)
            {
                return (ByteMask.Of(Vector128.GreaterThanOrEqual(bytes, Vector128.Create((byte)0x80))) & mask) == 0
                    ? Encoding.Latin1.GetString(text)
                    : _text!.NewString(_input, start, text.Length);
            }
        }
        else if (AdvSimd.IsSupported && (uint)(text.Length - 16) <= 16)
        {
            // The first 16 bytes and the last 16, some of which are in both.
            Vector128<byte> first = Vector128.Create(text), last = Vector128.Create(text.Slice(text.Length - 16)), backslash = Vector128.Create((byte)'\\');
            if (!_mayEscape || (Vector128.Equals(first, backslash) | Vector128.Equals(last, backslash)) == Vector128<byte>.Zero)
            {
                return ((first | last) & Vector128.Create((byte)0x80)) == Vector128<byte>.Zero ? Encoding.Latin1.GetString(text) : _text!.NewString(_input, start, text.Length);
            }
        }
        else if (!_mayEscape || !ContainsBackslash(text))
        {
            return NewString(text);
        }
        text = Unescape(start);
        return text.IsEmpty ? null : NewString(text);
    }

    /// <summary>
    /// A new string of the current string or property name: a string of the document, or, without a tape, a text of the input
    /// or one that <see cref="Unescape"/> made. ASCII, as most are, is only widened.
    /// </summary>
    private readonly string NewString(ReadOnlySpan<byte> text)
        => Ascii.IsValid(text) ? Encoding.Latin1.GetString(text)
            : _index is null ? _doc.Text.NewStringShared(_strings, text)
            : _input.Overlaps(text, out int start) ? _text!.NewString(_input, start, text.Length)
            : _text!.NewString(_strings, UnescapeStart, text.Length);

    /// <summary>The string of <paramref name="text"/> that the table of repeated ones has, or takes; a new one if it does not keep such a text.</summary>
    private readonly string NewRepeatedString(ReadOnlySpan<byte> text) => RepeatedStrings.Get(text) ?? NewString(text);

    // ------------------------------------------------------------------ numbers

    /// <summary>Parses the current number into what the tape would hold: its type and its value; false when it is invalid.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly bool TryParseNumber(out byte type, out ulong raw)
    {
        if (TryGetNext(out int next) && NumberParser.TryParseShort(_input, _at, next, out ulong word, out raw))
        {
            type = SimdJsonElement.TypeOf(word);
            return true;
        }
        return TryParseOtherNumber(out type, out raw);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly bool TryParseOtherNumber(out byte type, out ulong raw)
    {
        if (TryGetNext(out int next)
            && (NumberParser.TryParseLong(_input, _at, next, out ulong word, out raw)
                || NumberParser.Parse(_input, _at, out word, out raw) == SimdJsonError.None))
        {
            type = SimdJsonElement.TypeOf(word);
            return true;
        }
        type = 0;
        raw = 0;
        return false;
    }

    /// <summary>The characters to look for in a literal, by token.</summary>
    private static ReadOnlySpan<uint> LiteralWords => [0, 0, 0, 0, 0, 0, 0, 0, 0x65757274, 0x65736C61, 0x6C6C756E];

    /// <summary>The first byte of a value to its token, which its other bytes may contradict; <see cref="SimdJsonTokenType.None"/> for the others.</summary>
    private static ReadOnlySpan<byte> ValueTable =>
    [
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 7, 0, 0, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 9, 0, 0, 0, 0, 0, 0, 0, 10, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];
}
