using System.Buffers;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Writes objects as minified UTF-8 JSON with the code generated for them (<see cref="ISimdJsonSerializable{TSelf}"/>).
/// Reusable: it owns its output buffer, which grows to fit the largest output and is then reused, so that writing
/// allocates nothing in steady state.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Serialize{T}(T)"/> returns a span over that buffer, valid until the next call on this serializer. A
/// serializer is not thread-safe: use one for each operation in progress, or the static methods (<see cref="SerializeToUtf8Bytes{T}"/>,
/// <see cref="SerializeToString{T}"/>, <see cref="Deserialize{T}"/>, <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T)"/>), which share a pool of serializers and parsers.
/// The pool keeps at most 64 MiB of parsers for documents above 16 KB, about ten times the size of the documents read at
/// the same time (<see cref="SimdJsonParser.RetainedBytes"/>). A call beyond that builds a new parser: to read documents
/// of several megabytes often, keep parsers of your own.
/// </para>
/// <para>
/// Strings are escaped minimally (see <see cref="SimdJsonWriter"/>): non-ASCII text is written as UTF-8, where
/// System.Text.Json escapes it by default.
/// </para>
/// </remarks>
public sealed class SimdJsonSerializer
{
    private const int InitialBuffer = 4096;
    private const int KeptBuffer = 1 << 20;             // the largest buffer that a serializer of the static methods keeps, see Grow
    private const int SmallDocument = 16 << 10;         // its parser holds at most 20 times that: no need to count it
    private const long KeptLargeParserBytes = 64 << 20; // what the parsers of the larger documents may hold together

    // What the static methods keep between calls, for any thread: an async caller goes on with another one.
    private static readonly SharedSlots<SimdJsonSerializer> s_serializers = new();
    private static readonly SharedSlots<SimdJsonParser> s_smallParsers = new();
    private static readonly LargeParsers s_largeParsers = new(KeptLargeParserBytes);

    private readonly int _maxDepth;
    private readonly bool _isShared;  // one of the static methods'
    private byte[] _buffer = [];
    private byte[]? _kept;            // while _buffer is a large one of the array pool: the one to go back to

    /// <summary>
    /// Default maximum nesting depth of typed writes and reads (<see cref="MaxDepth"/>, <see cref="SimdJsonWriter"/>,
    /// <see cref="SimdJsonParser.DeserializeMaxDepth"/>): 64, as System.Text.Json.
    /// </summary>
    /// <remarks>
    /// Generated code calls itself once per level of a type that contains itself, so that its depth costs stack, unlike
    /// <see cref="SimdJsonParser.Parse(ReadOnlySpan{byte})"/> (<see cref="SimdJsonParser.DefaultMaxDepth"/>, 1024).
    /// </remarks>
    public const int DefaultMaxDepth = 64;

    /// <summary>Creates a serializer.</summary>
    /// <param name="maxDepth">
    /// Maximum nesting depth of the output (<see cref="DefaultMaxDepth"/>): deeper object graphs, usually cycles, throw.
    /// </param>
    public SimdJsonSerializer(int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        _maxDepth = maxDepth;
    }

    private SimdJsonSerializer(bool isShared)
        : this()
    {
        _isShared = isShared;
    }

    /// <summary>Maximum nesting depth of the output.</summary>
    public int MaxDepth => _maxDepth;

    /// <summary>
    /// Also escapes the characters that matter when the JSON is embedded in HTML or in a script (see
    /// <see cref="SimdJsonWriter.EscapeHtml"/>): off by default, as the static methods write.
    /// </summary>
    public bool EscapeHtml { get; init; }

    /// <summary>Pre-allocates the output buffer for outputs up to <paramref name="bytes"/>, so that writing them never allocates.</summary>
    public void EnsureCapacity(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_buffer.Length < bytes)
        {
            _buffer = GC.AllocateUninitializedArray<byte>(bytes);
        }
    }

    /// <summary>Writes <paramref name="value"/> as JSON.</summary>
    /// <returns>The UTF-8 JSON, valid until the next call on this serializer.</returns>
    /// <exception cref="SimdJsonException">The object graph is deeper than <see cref="MaxDepth"/> (usually a cycle).</exception>
    /// <exception cref="ArgumentException">A <see cref="double"/> or a <see cref="float"/> is NaN or infinite.</exception>
    public ReadOnlySpan<byte> Serialize<T>(T? value)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(this, Buffer(), _maxDepth, EscapeHtml);
        T.WriteJson(ref writer, value);
        return writer.Written;
    }

    /// <summary>Writes <paramref name="value"/> as JSON into <paramref name="output"/>.</summary>
    /// <exception cref="SimdJsonException">The object graph is deeper than <see cref="MaxDepth"/> (usually a cycle).</exception>
    /// <exception cref="ArgumentException">A <see cref="double"/> or a <see cref="float"/> is NaN or infinite.</exception>
    public void Serialize<T>(T? value, IBufferWriter<byte> output)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(output, _maxDepth) { EscapeHtml = EscapeHtml };
        T.WriteJson(ref writer, value);
        writer.Flush();
    }

    /// <summary>Writes <paramref name="values"/> as a JSON array.</summary>
    /// <returns>The UTF-8 JSON, valid until the next call on this serializer.</returns>
    public ReadOnlySpan<byte> Serialize<T>(ReadOnlySpan<T> values)
        where T : ISimdJsonSerializable<T>
    {
        var writer = new SimdJsonWriter(this, Buffer(), _maxDepth, EscapeHtml);
        writer.WriteStartArray();
        for (int i = 0; i < values.Length; i++)
        {
            if (i != 0)
            {
                writer.WriteRaw(","u8);
            }
            T.WriteJson(ref writer, values[i]);
        }
        writer.WriteEndArray();
        return writer.Written;
    }

    /// <summary>Writes <paramref name="values"/> as a JSON array, or <c>null</c>.</summary>
    /// <returns>The UTF-8 JSON, valid until the next call on this serializer.</returns>
    /// <remarks>
    /// An array or a <see cref="List{T}"/> is written by index, without allocation; another sequence allocates the
    /// enumerator it gives.
    /// </remarks>
    public ReadOnlySpan<byte> Serialize<T>(IEnumerable<T>? values)
        where T : ISimdJsonSerializable<T>
    {
        if (values is T[] array)
        {
            return Serialize(new ReadOnlySpan<T>(array));
        }
        var writer = new SimdJsonWriter(this, Buffer(), _maxDepth, EscapeHtml);
        if (values is null)
        {
            writer.WriteNull();
            return writer.Written;
        }
        writer.WriteStartArray();
        if (values is List<T> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (i != 0)
                {
                    writer.WriteRaw(","u8);
                }
                T.WriteJson(ref writer, list[i]);
            }
            writer.WriteEndArray();
            return writer.Written;
        }
        bool first = true;
        foreach (T value in values)
        {
            if (!first)
            {
                writer.WriteRaw(","u8);
            }
            first = false;
            T.WriteJson(ref writer, value);
        }
        writer.WriteEndArray();
        return writer.Written;
    }

    // ------------------------------------------------------------------ static methods (instances of a shared pool)

    /// <summary>Writes <paramref name="value"/> as JSON, into a new array.</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = RentSerializer(out int home);
        try
        {
            return serializer.Serialize(value).ToArray();
        }
        finally
        {
            ReturnSerializer(serializer, home);
        }
    }

    /// <summary>Writes <paramref name="value"/> as JSON, into a new string.</summary>
    public static string SerializeToString<T>(T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = RentSerializer(out int home);
        try
        {
            return Encoding.UTF8.GetString(serializer.Serialize(value));
        }
        finally
        {
            ReturnSerializer(serializer, home);
        }
    }

    /// <summary>Writes a value of a parsed document as JSON, into a new string.</summary>
    internal static string WriteToString(SimdJsonDocument document, int index)
    {
        SimdJsonSerializer serializer = RentSerializer(out int home);
        try
        {
            // What Utf8Text needs around the text: 3 bytes before it and 32 after.
            var writer = new SimdJsonWriter(serializer, serializer.Buffer(), DefaultMaxDepth, escapeHtml: false);
            writer.WriteRaw("   "u8);
            writer.WriteTape(document.Tape, document.Strings, index);
            int length = writer.BytesPending - 3;
            writer.WriteRaw("                                "u8);
            ReadOnlySpan<byte> written = writer.Written;
            return document.NewString(written, written.Slice(3, length));
        }
        finally
        {
            ReturnSerializer(serializer, home);
        }
    }

    /// <summary>Reads a value of type <typeparamref name="T"/> from UTF-8 JSON (see <see cref="SimdJsonParser.Deserialize{T}"/>).</summary>
    /// <exception cref="SimdJsonException">The input is not valid JSON, or does not fit <typeparamref name="T"/> (<see cref="SimdJsonException.Path"/> says where).</exception>
    /// <remarks>
    /// With the defaults of a new parser (64 levels at most, <see cref="SimdJsonParser.DeserializeMaxDepth"/>): for other
    /// settings, use a <see cref="SimdJsonParser"/>.
    /// </remarks>
    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonParser parser = RentParser(utf8Json.Length, out int home);
        try
        {
            return parser.Deserialize<T>(utf8Json);
        }
        finally
        {
            ReturnParser(parser, utf8Json.Length, home);
        }
    }

    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON without throwing (see
    /// <see cref="SimdJsonParser.TryDeserialize{T}(ReadOnlySpan{byte}, out T)"/>): invalid JSON and JSON that does not fit the type are both reported
    /// by the error code.
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The value on success, <c>default</c> otherwise.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public static SimdJsonError TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonParser parser = RentParser(utf8Json.Length, out int home);
        try
        {
            return parser.TryDeserialize(utf8Json, out value);
        }
        finally
        {
            ReturnParser(parser, utf8Json.Length, home);
        }
    }

    /// <summary>
    /// Reads a value of type <typeparamref name="T"/> from UTF-8 JSON, and on failure gives the exception that
    /// <see cref="Deserialize{T}"/> would throw, without throwing it: its code, its message and the path of the value at
    /// fault (see <see cref="SimdJsonParser.TryDeserialize{T}(ReadOnlySpan{byte}, out T, out SimdJsonException)"/>).
    /// </summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="value">The value on success, <c>default</c> otherwise.</param>
    /// <param name="exception">On failure, what went wrong and where; <c>null</c> on success.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public static SimdJsonError TryDeserialize<T>(ReadOnlySpan<byte> utf8Json, out T? value, out SimdJsonException? exception)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonParser parser = RentParser(utf8Json.Length, out int home);
        try
        {
            return parser.TryDeserialize(utf8Json, out value, out exception);
        }
        finally
        {
            ReturnParser(parser, utf8Json.Length, home);
        }
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// A parser taken out of the pool while in use: a read that calls the static methods again (from a setter) gets another
    /// one. The size of the document says which parsers to look at, so that a small document neither waits for the budget
    /// of the large ones nor takes one of their parsers.
    /// </summary>
    private static SimdJsonParser RentParser(int length, out int home)
    {
        home = 0;
        return (length <= SmallDocument ? s_smallParsers.Take(out home) : s_largeParsers.Take()) ?? new SimdJsonParser();
    }

    /// <summary>A parser for documents that are not small, or for many of them (<see cref="SimdJsonLines"/>).</summary>
    internal static SimdJsonParser RentLargeParser() => s_largeParsers.Take() ?? new SimdJsonParser();

    /// <summary>Gives back a parser of <see cref="RentLargeParser"/>.</summary>
    internal static void ReturnLargeParser(SimdJsonParser parser) => s_largeParsers.Put(parser);

    private static void ReturnParser(SimdJsonParser parser, int length, int home)
    {
        if (length <= SmallDocument)
        {
            s_smallParsers.Put(parser, home);
        }
        else
        {
            s_largeParsers.Put(parser);
        }
    }

    /// <summary>The size of the output buffer (tests).</summary>
    internal int BufferCapacity => _buffer.Length;

    private byte[] Buffer()
    {
        if (_buffer.Length == 0)
        {
            _buffer = GC.AllocateUninitializedArray<byte>(InitialBuffer);
        }
        return _buffer;
    }

    /// <summary>
    /// Called by a writer on this serializer's buffer when <paramref name="count"/> more bytes do not fit after
    /// <paramref name="written"/>: a larger buffer, holding the bytes written.
    /// </summary>
    /// <remarks>
    /// The static methods copy their output before they return: past <see cref="KeptBuffer"/>, their buffers come from the
    /// array pool, and go back to it. Otherwise each large output would allocate several times its size.
    /// </remarks>
    internal byte[] Grow(ReadOnlySpan<byte> written, int count)
    {
        long needed = (long)written.Length + count;
        long size = Math.Max(needed, Math.Max((long)_buffer.Length * 2, InitialBuffer));
        if (size > Array.MaxLength)
        {
            if (needed > Array.MaxLength)
            {
                throw new InvalidOperationException("The JSON output is larger than the largest array.");
            }
            size = Array.MaxLength;
        }
        bool isRented = _isShared && size > KeptBuffer;
        byte[] bigger = isRented ? ArrayPool<byte>.Shared.Rent((int)size) : GC.AllocateUninitializedArray<byte>((int)size);
        written.CopyTo(bigger);
        if (isRented)
        {
            byte[] former = _buffer;
            if (_kept is null)
            {
                _kept = former;
            }
            else
            {
                ArrayPool<byte>.Shared.Return(former);
            }
        }
        _buffer = bigger;
        return bigger;
    }

    private static SimdJsonSerializer RentSerializer(out int home) => s_serializers.Take(out home) ?? new SimdJsonSerializer(isShared: true);

    private static void ReturnSerializer(SimdJsonSerializer serializer, int home)
    {
        if (serializer._kept is { } kept)
        {
            byte[] large = serializer._buffer;
            serializer._buffer = kept;
            serializer._kept = null;
            ArrayPool<byte>.Shared.Return(large);
        }
        s_serializers.Put(serializer, home);
    }
}
