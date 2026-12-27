using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

public sealed partial class SimdJsonParser
{
    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON, with the code generated for it
    /// (<see cref="SimdJsonSerializableAttribute"/>).
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <returns>The value; <c>null</c> for a JSON <c>null</c> when <typeparamref name="T"/> is a class.</returns>
    /// <exception cref="SimdJsonException">
    /// The input is not valid JSON, or it does not fit <typeparamref name="T"/>: then <see cref="SimdJsonException.Path"/>
    /// tells where (<c>$.statuses[3].user.id</c>).
    /// </exception>
    /// <remarks>
    /// The whole document is validated as <see cref="Parse(ReadOnlySpan{byte})"/> validates it (strict JSON, UTF-8), and the
    /// result holds no reference to the parser. Most documents are read straight into the objects: constructors and
    /// setters may then run before an error further on is found, and run again for it.
    /// </remarks>
    public T? Deserialize<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
        => ReadOrThrow<OneValue<T>, T>(utf8Json);

    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON (see <see cref="Deserialize{T}"/>), without
    /// throwing: invalid JSON and JSON that does not fit the type are both reported by the error code.
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The value on success, <c>default</c> otherwise.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value)
        where T : ISimdJsonSerializable<T>
        => TryRead<OneValue<T>, T>(utf8Json, out value);

    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON (see <see cref="Deserialize{T}"/>), and on failure
    /// gives the exception that <see cref="Deserialize{T}"/> would throw, without throwing it: its code, its message and,
    /// for JSON that does not fit the type, its <see cref="SimdJsonException.Path"/>.
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The value on success, <c>default</c> otherwise.</param>
    /// <param name="exception">On failure, what went wrong and where; <c>null</c> on success.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    /// <remarks>
    /// For input that is often invalid, such as request bodies from anyone: a failure costs an exception object, not the
    /// unwinding of a throw. Success costs what <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T)"/> costs.
    /// </remarks>
    public SimdJsonError TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value, out SimdJsonException? exception)
        where T : ISimdJsonSerializable<T>
        => TryRead<OneValue<T>, T>(utf8Json, out value, out exception);

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new array; <c>null</c> for a JSON <c>null</c>.</summary>
    /// <exception cref="SimdJsonException">The input is not valid JSON, or it does not fit (<see cref="SimdJsonException.Path"/> tells where).</exception>
    public T?[]? DeserializeArray<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
        => ReadOrThrow<ArrayOf<T>, T?[]>(utf8Json);

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new array (see <see cref="DeserializeArray{T}"/>), without throwing.</summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The array on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeArray<T>(ReadOnlySpan<byte> utf8Json, out T?[]? value)
        where T : ISimdJsonSerializable<T>
        => TryRead<ArrayOf<T>, T?[]>(utf8Json, out value);

    /// <summary>
    /// Reads a JSON array of <typeparamref name="T"/> values into a new array, and on failure gives the exception that
    /// <see cref="DeserializeArray{T}"/> would throw, without throwing it (see
    /// <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T, out SimdJsonException)"/>).
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The array on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <param name="exception">On failure, what went wrong and where; <c>null</c> on success.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeArray<T>(ReadOnlySpan<byte> utf8Json, out T?[]? value, out SimdJsonException? exception)
        where T : ISimdJsonSerializable<T>
        => TryRead<ArrayOf<T>, T?[]>(utf8Json, out value, out exception);

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new list; <c>null</c> for a JSON <c>null</c>.</summary>
    /// <exception cref="SimdJsonException">The input is not valid JSON, or it does not fit (<see cref="SimdJsonException.Path"/> tells where).</exception>
    public List<T?>? DeserializeList<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
        => ReadOrThrow<ListOf<T>, List<T?>>(utf8Json);

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new list (see <see cref="DeserializeList{T}"/>), without throwing.</summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The list on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeList<T>(ReadOnlySpan<byte> utf8Json, out List<T?>? value)
        where T : ISimdJsonSerializable<T>
        => TryRead<ListOf<T>, List<T?>>(utf8Json, out value);

    /// <summary>
    /// Reads a JSON array of <typeparamref name="T"/> values into a new list, and on failure gives the exception that
    /// <see cref="DeserializeList{T}"/> would throw, without throwing it (see
    /// <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T, out SimdJsonException)"/>).
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The list on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <param name="exception">On failure, what went wrong and where; <c>null</c> on success.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeList<T>(ReadOnlySpan<byte> utf8Json, out List<T?>? value, out SimdJsonException? exception)
        where T : ISimdJsonSerializable<T>
        => TryRead<ListOf<T>, List<T?>>(utf8Json, out value, out exception);

    /// <summary>
    /// Reads a sequence of JSON documents (NDJSON, JSON Lines, concatenated JSON) as values of type
    /// <typeparamref name="T"/>, one at a time as the stream advances (see <see cref="ParseMany"/>).
    /// </summary>
    /// <param name="utf8Json">The documents, at most 2^30 - 1 bytes in all (a leading UTF-8 byte order mark is skipped).</param>
    public SimdJsonDocumentStream<T> DeserializeMany<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonDocumentStream documents = StartStream(utf8Json, copy: false);
        documents.KeepNumberOffsets();
        documents.EndIndex();
        return new SimdJsonDocumentStream<T>(documents);
    }

    // ------------------------------------------------------------------ internals

    /// <summary><see cref="TryParse"/> with the input offsets of the numbers on the tape, as typed reads parse (tests).</summary>
    internal SimdJsonError TryParseKeepingNumberOffsets(ReadOnlySpan<byte> utf8Json, out SimdJsonElement root)
        => TryParseCore<KeepNumberOffsets>(utf8Json, out root);

    /// <summary><see cref="ParseMany"/> with the input offsets of the numbers on the tape, as typed reads parse (tests).</summary>
    internal SimdJsonDocumentStream ParseManyKeepingNumberOffsets(ReadOnlySpan<byte> utf8Json)
    {
        SimdJsonDocumentStream documents = StartStream(utf8Json, copy: false);
        documents.KeepNumberOffsets();
        return documents;
    }

    /// <summary>Skips one byte order mark, as every parse does, so that a reader reads the input the parse read.</summary>
    private static ReadOnlySpan<byte> SkipByteOrderMark(ReadOnlySpan<byte> utf8Json)
        => utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF ? utf8Json.Slice(3) : utf8Json;

    /// <summary>What a typed read takes at the root: a value, or an array of values into an array or a list.</summary>
    private interface IRoot<TResult>
    {
        /// <summary>Whether the types say that they can (<see cref="ISimdJsonSerializable{TSelf}.ReadsWithoutTape"/>).</summary>
        static abstract bool ReadsWithoutTape { get; }

        static abstract bool TryRead(ref SimdJsonReader reader, out TResult? value);
    }

    private readonly struct OneValue<T> : IRoot<T>
        where T : ISimdJsonSerializable<T>
    {
        public static bool ReadsWithoutTape => T.ReadsWithoutTape;

        public static bool TryRead(ref SimdJsonReader reader, out T? value) => T.TryReadJson(ref reader, out value);
    }

    private readonly struct ArrayOf<T> : IRoot<T?[]>
        where T : ISimdJsonSerializable<T>
    {
        public static bool ReadsWithoutTape => T.ReadsWithoutTape;

        public static bool TryRead(ref SimdJsonReader reader, out T?[]? value) => TryReadArray(ref reader, out value);
    }

    private readonly struct ListOf<T> : IRoot<List<T?>>
        where T : ISimdJsonSerializable<T>
    {
        public static bool ReadsWithoutTape => T.ReadsWithoutTape;

        public static bool TryRead(ref SimdJsonReader reader, out List<T?>? value) => TryReadList(ref reader, out value);
    }

    /// <summary>
    /// Whether a read of <typeparamref name="TRoot"/> met a type that needs a tape inside it: the next ones start with the
    /// tape. The types that a type holds are not known from here, and one with such a type may hold it only at times.
    /// </summary>
    private static class NeedsTape<TRoot>
    {
        internal static bool Value;
    }

    /// <summary>
    /// Reads the root into <paramref name="value"/>: straight from the text when that is faster, otherwise from a tape. When
    /// it fails, the tape has said why: the error is that of an invalid document, or that of <paramref name="reader"/> for a
    /// document that does not fit (then the method returns <see cref="SimdJsonError.None"/> and <paramref name="read"/> is false).
    /// </summary>
    private SimdJsonError ReadRoot<TRoot, TResult>(ReadOnlySpan<byte> utf8Json, out TResult? value, out bool read, out SimdJsonReader reader)
        where TRoot : struct, IRoot<TResult>
    {
        reader = default;
        read = false;
        value = default;
        utf8Json = SkipByteOrderMark(utf8Json);
        SimdJsonError error = FindStructurals(utf8Json, copy: false, out int n);
        if (error != SimdJsonError.None)
        {
            return error;
        }
        bool longNumbers = false;
        if (WithoutTape && TRoot.ReadsWithoutTape && !NeedsTape<TRoot>.Value && IsWholeContainer(utf8Json, n)
            && !(longNumbers = _numberBatches && n >= MinBatchStructurals && ManyLongNumbers(utf8Json, _structurals, n)))
        {
            SimdJsonReader.EndIndex(_structurals, n, n - 1);
            if (TryReadWithoutTape<TRoot, TResult>(utf8Json, 0, n, out int end, out value) && end == n)
            {
                ReadsWithoutTape++;
                read = true;
                return SimdJsonError.None;
            }
            value = default;
        }

        error = BuildTape<KeepNumberOffsets>(utf8Json, n, longNumbers);
        if (error != SimdJsonError.None)
        {
            return error;
        }
        reader = new SimdJsonReader(_document, 1, SimdJsonElement.NextIndex(_document.Tape, 1), _document.Generation, utf8Json, 0);
        reader.Read();
        read = TRoot.TryRead(ref reader, out value);
        if (!read)
        {
            value = default;
        }
        return SimdJsonError.None;
    }

    /// <summary>
    /// The bytes from which a number is long: more than the vector of <see cref="NumberParser.TryParseShort"/>. A text with many
    /// of them, coordinates of 17 digits for instance, is read from a tape: parsed eight at a time (<see cref="NumberBatch"/>),
    /// they gain more than the tape costs. Shorter ones, and all of them on a CPU without batches, are read faster one by one, as
    /// they come.
    /// </summary>
    private const int LongNumber = 17;

    /// <summary>Whether typed reads may do without the tape; false for the tests that compare both.</summary>
    internal bool WithoutTape { get; set; } = true;

    /// <summary>The documents read without a tape (tests).</summary>
    internal int ReadsWithoutTape { get; private set; }

    /// <summary>
    /// Whether the document starts with the bracket that ends it: every value in it is then followed by a structural, which
    /// bounds it. The other documents are scalars, or invalid.
    /// </summary>
    private bool IsWholeContainer(ReadOnlySpan<byte> utf8Json, int n)
    {
        byte first = utf8Json[(int)_structurals[0]];
        return first is (byte)'{' or (byte)'[' && utf8Json[(int)_structurals[n - 1]] == first + 2; // '}' is '{' + 2, ']' is '[' + 2
    }

    /// <summary>Reads the array or object at structural <paramref name="start"/> straight from the text.</summary>
    /// <param name="utf8Json">The text, whose <paramref name="count"/> structurals are ended by <see cref="SimdJsonReader.EndIndex"/>.</param>
    /// <param name="start">The structural of the opening bracket.</param>
    /// <param name="count">The number of structurals.</param>
    /// <param name="end">The structural after the closing bracket.</param>
    /// <param name="value">The value read.</param>
    /// <returns>false when something is wrong, whatever it is: the read is then to be done again from a tape.</returns>
    /// <exception cref="InvalidOperationException">The parser has parsed another input during the read.</exception>
    private bool TryReadWithoutTape<TRoot, TResult>(ReadOnlySpan<byte> utf8Json, int start, int count, out int end, out TResult? value)
        where TRoot : struct, IRoot<TResult>
    {
        int version = _inputVersion;
        var reader = new SimdJsonReader(utf8Json, _structurals, start, count, _document.Strings, _deserializeMaxDepth, _mayEscape, _document.Text, _numbers, SkipSkippableMembers);
        bool read;
        try
        {
            read = TRoot.TryRead(ref reader, out value);
        }
        catch (Exception)
        {
            // From the type's own code, a constructor or a setter. The document may be invalid further on, which comes
            // first: if it is not, the read from the tape throws the same exception.
            read = false;
            value = default;
        }
        if (version != _inputVersion)
        {
            SimdJsonReader.ThrowStale();
        }
        end = reader.Position + 1;
        if (!read || reader.TokenType is not (SimdJsonTokenType.EndObject or SimdJsonTokenType.EndArray))
        {
            if (reader.NeedsTape)
            {
                NeedsTape<TRoot>.Value = true;
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Reads the document of a stream at structural <paramref name="start"/> straight from the text, and gives the structural
    /// after it. <paramref name="bound"/> is the one after the last closing bracket, where no whole container can start.
    /// </summary>
    /// <returns>false when it has to be read from a tape: it is a scalar, it is invalid, it does not fit, or its type asks for it.</returns>
    internal bool TryReadNextWithoutTape<T>(ReadOnlySpan<byte> utf8Json, int version, int start, int count, int bound, out int end, out T? value)
        where T : ISimdJsonSerializable<T>
    {
        if (version != _inputVersion)
        {
            ThrowStreamReplaced();
        }
        end = start;
        value = default;
        if (start < bound && WithoutTape && T.ReadsWithoutTape && !NeedsTape<OneValue<T>>.Value
            && utf8Json[(int)_structurals[start]] is (byte)'{' or (byte)'['
            && TryReadWithoutTape<OneValue<T>, T>(utf8Json, start, count, out end, out value))
        {
            ReadsWithoutTape++;
            return true;
        }
        return false;
    }

    /// <summary>The value, or the exception that tells why there is none.</summary>
    private TResult? ReadOrThrow<TRoot, TResult>(ReadOnlySpan<byte> utf8Json)
        where TRoot : struct, IRoot<TResult>
    {
        SimdJsonError error = ReadRoot<TRoot, TResult>(utf8Json, out TResult? value, out bool read, out SimdJsonReader reader);
        if (error != SimdJsonError.None)
        {
            ThrowParseError(error);
        }
        return read ? value : throw reader.CreateException();
    }

    private SimdJsonError TryRead<TRoot, TResult>(ReadOnlySpan<byte> utf8Json, out TResult? value)
        where TRoot : struct, IRoot<TResult>
    {
        SimdJsonError error = ReadRoot<TRoot, TResult>(utf8Json, out value, out bool read, out SimdJsonReader reader);
        // An implementation written by hand may return false without setting an error.
        return error != SimdJsonError.None || read ? error : reader.Error == SimdJsonError.None ? SimdJsonError.InvalidValue : reader.Error;
    }

    private SimdJsonError TryRead<TRoot, TResult>(ReadOnlySpan<byte> utf8Json, out TResult? value, out SimdJsonException? exception)
        where TRoot : struct, IRoot<TResult>
    {
        SimdJsonError error = ReadRoot<TRoot, TResult>(utf8Json, out value, out bool read, out SimdJsonReader reader);
        exception = error != SimdJsonError.None ? new SimdJsonException(error) : read ? null : reader.CreateException();
        return exception?.Error ?? SimdJsonError.None;
    }

    /// <summary>Reads an array of <typeparamref name="T"/>, or <c>null</c>, from the reader's current token.</summary>
    internal static bool TryReadArray<T>(ref SimdJsonReader reader, out T?[]? value)
        where T : ISimdJsonSerializable<T>
    {
        if (reader.TokenType != SimdJsonTokenType.StartArray)
        {
            value = null;
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Array, typeof(T).Name + "[]");
        }
        int start = reader.Position, length = reader.GetCountHint();
        T?[] array = length == 0 ? [] : new T?[length];
        int count = 0;
        while (reader.ReadElement())
        {
            if (!reader.TryReadValue(out T? item))
            {
                value = null;
                return false;
            }
            if (count == array.Length)
            {
                reader.GrowArray(ref array, start);
            }
            array[count++] = item;
        }
        if (reader.TokenType != SimdJsonTokenType.EndArray)
        {
            value = null;
            return false;
        }
        if (count != array.Length)
        {
            SimdJsonReader.TrimArray(ref array, count);
        }
        value = array;
        return true;
    }

    /// <summary>Reads a list of <typeparamref name="T"/>, or <c>null</c>, from the reader's current token (no array copied).</summary>
    internal static bool TryReadList<T>(ref SimdJsonReader reader, out List<T?>? value)
        where T : ISimdJsonSerializable<T>
    {
        if (reader.TokenType != SimdJsonTokenType.StartArray)
        {
            value = null;
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Array, "List<" + typeof(T).Name + ">");
        }
        int start = reader.Position;
        var list = new List<T?>(reader.GetCountHint());
        while (reader.ReadElement())
        {
            if (!reader.TryReadValue(out T? item))
            {
                value = null;
                return false;
            }
            if (list.Count == list.Capacity)
            {
                reader.GrowList(list, start);
            }
            list.Add(item);
        }
        if (reader.TokenType != SimdJsonTokenType.EndArray)
        {
            value = null;
            return false;
        }
        list.Capacity = list.Count; // exact at once from a tape, and grown otherwise: the caller keeps no more than it reads
        value = list;
        return true;
    }
}
