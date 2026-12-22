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
    /// The whole document is parsed first, as <see cref="Parse(ReadOnlySpan{byte})"/> does (strict JSON, UTF-8
    /// validated), then read into the objects. The result holds no reference to the parser.
    /// </remarks>
    public T? Deserialize<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonError error = TryParseCore<KeepNumberOffsets>(utf8Json, out _);
        if (error != SimdJsonError.None)
        {
            ThrowParseError(error);
        }
        SimdJsonReader reader = RootReader(SkipByteOrderMark(utf8Json));
        reader.Read();
        if (!T.TryReadJson(ref reader, out T? value))
        {
            throw reader.CreateException();
        }
        return value;
    }

    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON (see <see cref="Deserialize{T}"/>), without
    /// throwing: invalid JSON and JSON that does not fit the type are both reported by the error code.
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The value on success, <c>default</c> otherwise.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonError error = TryParseCore<KeepNumberOffsets>(utf8Json, out _);
        if (error != SimdJsonError.None)
        {
            value = default;
            return error;
        }
        SimdJsonReader reader = RootReader(SkipByteOrderMark(utf8Json));
        reader.Read();
        if (T.TryReadJson(ref reader, out value))
        {
            return SimdJsonError.None;
        }
        value = default;
        return reader.Error == SimdJsonError.None ? SimdJsonError.InvalidValue : reader.Error;
    }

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
    {
        exception = null;
        SimdJsonError error = TryParseCore<KeepNumberOffsets>(utf8Json, out _);
        if (error != SimdJsonError.None)
        {
            value = default;
            exception = new SimdJsonException(error);
            return error;
        }
        SimdJsonReader reader = RootReader(SkipByteOrderMark(utf8Json));
        reader.Read();
        if (T.TryReadJson(ref reader, out value))
        {
            return SimdJsonError.None;
        }
        value = default;
        exception = reader.CreateException();
        return exception.Error;
    }

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new array; <c>null</c> for a JSON <c>null</c>.</summary>
    /// <exception cref="SimdJsonException">The input is not valid JSON, or it does not fit (<see cref="SimdJsonException.Path"/> tells where).</exception>
    public T?[]? DeserializeArray<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonReader reader = ParseForRead(utf8Json);
        if (!TryReadArray(ref reader, out T?[]? array))
        {
            throw reader.CreateException();
        }
        return array;
    }

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new array (see <see cref="DeserializeArray{T}"/>), without throwing.</summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The array on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeArray<T>(ReadOnlySpan<byte> utf8Json, out T?[]? value)
        where T : ISimdJsonSerializable<T>
    {
        value = null;
        SimdJsonError error = TryParseForRead(utf8Json, out SimdJsonReader reader);
        return error != SimdJsonError.None ? error : TryReadArray(ref reader, out value) ? SimdJsonError.None : ErrorOf(reader);
    }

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
    {
        value = null;
        SimdJsonError error = TryParseForRead(utf8Json, out SimdJsonReader reader);
        exception = error != SimdJsonError.None ? new SimdJsonException(error) : TryReadArray(ref reader, out value) ? null : reader.CreateException();
        return exception?.Error ?? SimdJsonError.None;
    }

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new list; <c>null</c> for a JSON <c>null</c>.</summary>
    /// <exception cref="SimdJsonException">The input is not valid JSON, or it does not fit (<see cref="SimdJsonException.Path"/> tells where).</exception>
    public List<T?>? DeserializeList<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonReader reader = ParseForRead(utf8Json);
        if (!TryReadList(ref reader, out List<T?>? list))
        {
            throw reader.CreateException();
        }
        return list;
    }

    /// <summary>Reads a JSON array of <typeparamref name="T"/> values into a new list (see <see cref="DeserializeList{T}"/>), without throwing.</summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The list on success, <c>null</c> for a JSON <c>null</c>; <c>null</c> on failure too.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryDeserializeList<T>(ReadOnlySpan<byte> utf8Json, out List<T?>? value)
        where T : ISimdJsonSerializable<T>
    {
        value = null;
        SimdJsonError error = TryParseForRead(utf8Json, out SimdJsonReader reader);
        return error != SimdJsonError.None ? error : TryReadList(ref reader, out value) ? SimdJsonError.None : ErrorOf(reader);
    }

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
    {
        value = null;
        SimdJsonError error = TryParseForRead(utf8Json, out SimdJsonReader reader);
        exception = error != SimdJsonError.None ? new SimdJsonException(error) : TryReadList(ref reader, out value) ? null : reader.CreateException();
        return exception?.Error ?? SimdJsonError.None;
    }

    /// <summary>
    /// Reads a sequence of JSON documents (NDJSON, JSON Lines, concatenated JSON) as values of type
    /// <typeparamref name="T"/>, one at a time as the stream advances (see <see cref="ParseMany"/>).
    /// </summary>
    /// <param name="utf8Json">The documents, at most 2^30 - 1 bytes in all (a leading UTF-8 byte order mark is skipped).</param>
    public SimdJsonDocumentStream<T> DeserializeMany<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonDocumentStream documents = ParseMany(utf8Json);
        documents.KeepNumberOffsets();
        return new SimdJsonDocumentStream<T>(documents);
    }

    // ------------------------------------------------------------------ internals

    /// <summary><see cref="TryParse"/> with the input offsets of the numbers on the tape, as typed reads parse (tests).</summary>
    internal SimdJsonError TryParseKeepingNumberOffsets(ReadOnlySpan<byte> utf8Json, out SimdJsonElement root)
        => TryParseCore<KeepNumberOffsets>(utf8Json, out root);

    /// <summary><see cref="ParseMany"/> with the input offsets of the numbers on the tape, as typed reads parse (tests).</summary>
    internal SimdJsonDocumentStream ParseManyKeepingNumberOffsets(ReadOnlySpan<byte> utf8Json)
    {
        SimdJsonDocumentStream documents = ParseMany(utf8Json);
        documents.KeepNumberOffsets();
        return documents;
    }

    /// <summary>Skips one byte order mark, as every parse does, so that a reader reads the input the parse read.</summary>
    private static ReadOnlySpan<byte> SkipByteOrderMark(ReadOnlySpan<byte> utf8Json)
        => utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF ? utf8Json.Slice(3) : utf8Json;

    /// <summary>Parses with number offsets (throws on invalid JSON) and returns a reader on the root's first token.</summary>
    private SimdJsonReader ParseForRead(ReadOnlySpan<byte> utf8Json)
    {
        SimdJsonError error = TryParseForRead(utf8Json, out SimdJsonReader reader);
        if (error != SimdJsonError.None)
        {
            ThrowParseError(error);
        }
        return reader;
    }

    /// <summary>Parses with number offsets and gives a reader on the root's first token; <c>default</c> for invalid JSON.</summary>
    private SimdJsonError TryParseForRead(ReadOnlySpan<byte> utf8Json, out SimdJsonReader reader)
    {
        SimdJsonError error = TryParseCore<KeepNumberOffsets>(utf8Json, out _);
        if (error != SimdJsonError.None)
        {
            reader = default;
            return error;
        }
        reader = RootReader(SkipByteOrderMark(utf8Json));
        reader.Read();
        return SimdJsonError.None;
    }

    /// <summary>The error of a read that failed: an implementation written by hand may return false without setting one.</summary>
    private static SimdJsonError ErrorOf(in SimdJsonReader reader)
        => reader.Error == SimdJsonError.None ? SimdJsonError.InvalidValue : reader.Error;

    /// <summary>A reader over the root of the last parse, with its input (after the byte order mark) for exact numbers.</summary>
    private SimdJsonReader RootReader(ReadOnlySpan<byte> utf8Json)
        => new(_document, 1, SimdJsonElement.NextIndex(_document.Tape, 1), _document.Generation, utf8Json);

    /// <summary>Reads an array of <typeparamref name="T"/>, or <c>null</c>, from the reader's current token.</summary>
    internal static bool TryReadArray<T>(ref SimdJsonReader reader, out T?[]? value)
        where T : ISimdJsonSerializable<T>
    {
        if (reader.TokenType != SimdJsonTokenType.StartArray)
        {
            value = null;
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Array, typeof(T).Name + "[]");
        }
        var array = new T?[reader.GetArrayLength()];
        int i = 0;
        while (reader.Read() && reader.TokenType != SimdJsonTokenType.EndArray)
        {
            if (i == array.Length)
            {
                // More values than the array has: an implementation of the interface returned before the end of its
                // value (the contract: on success, on its last token).
                value = null;
                return reader.Fail(SimdJsonError.InvalidValue, typeof(T).Name + " (its TryReadJson returned before the end of its value)");
            }
            if (!T.TryReadJson(ref reader, out array[i]))
            {
                value = null;
                return false;
            }
            i++;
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
        int count = reader.GetArrayLength();
        var list = new List<T?>(count);
        while (reader.Read() && reader.TokenType != SimdJsonTokenType.EndArray)
        {
            if (list.Count == count)
            {
                value = null;
                return reader.Fail(SimdJsonError.InvalidValue, typeof(T).Name + " (its TryReadJson returned before the end of its value)");
            }
            if (!T.TryReadJson(ref reader, out T? item))
            {
                value = null;
                return false;
            }
            list.Add(item);
        }
        value = list;
        return true;
    }
}
