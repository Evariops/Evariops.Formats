using System.Buffers;
using System.Text;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Writes objects as minified UTF-8 JSON with the code generated for them (<see cref="ISimdJsonSerializable{TSelf}"/>).
/// Reusable: it owns its output buffer, which grows to fit the largest output and is then reused, so that writing
/// allocates nothing in steady state.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Serialize{T}(T)"/> returns a span over that buffer, valid until the next call on this serializer. A
/// serializer is not thread-safe: use one per thread, or the static methods (<see cref="SerializeToUtf8Bytes{T}"/>,
/// <see cref="SerializeToString{T}"/>, <see cref="Deserialize{T}"/>, <see cref="TryDeserialize{T}(ReadOnlySpan{byte}, out T)"/>), which keep one serializer and one parser per thread.
/// They keep the parser only while it holds at most 2 MiB (<see cref="SimdJsonParser.RetainedBytes"/>), which documents up
/// to about 200 KB need: above that size each call builds a new parser, so keep your own to read large documents often.
/// </para>
/// <para>
/// Strings are escaped minimally (see <see cref="SimdJsonWriter"/>): non-ASCII text is written as UTF-8, where
/// System.Text.Json escapes it by default.
/// </para>
/// </remarks>
public sealed class SimdJsonSerializer
{
    private const int InitialBuffer = 4096;
    private const int KeptBuffer = 1 << 20;      // what the static methods keep per thread
    private const long KeptParserBytes = 2 << 20; // the most a parser may hold for the static methods to keep it

    [ThreadStatic]
    private static SimdJsonSerializer? t_serializer;

    [ThreadStatic]
    private static SimdJsonParser? t_parser;

    private readonly int _maxDepth;
    private byte[] _buffer = [];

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

    // ------------------------------------------------------------------ static methods (one instance per thread)

    /// <summary>Writes <paramref name="value"/> as JSON, into a new array.</summary>
    public static byte[] SerializeToUtf8Bytes<T>(T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = RentSerializer();
        try
        {
            return serializer.Serialize(value).ToArray();
        }
        finally
        {
            ReturnSerializer(serializer);
        }
    }

    /// <summary>Writes <paramref name="value"/> as JSON, into a new string.</summary>
    public static string SerializeToString<T>(T? value)
        where T : ISimdJsonSerializable<T>
    {
        SimdJsonSerializer serializer = RentSerializer();
        try
        {
            return Encoding.UTF8.GetString(serializer.Serialize(value));
        }
        finally
        {
            ReturnSerializer(serializer);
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
        SimdJsonParser parser = RentParser();
        try
        {
            return parser.Deserialize<T>(utf8Json);
        }
        finally
        {
            ReturnParser(parser);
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
        SimdJsonParser parser = RentParser();
        try
        {
            return parser.TryDeserialize(utf8Json, out value);
        }
        finally
        {
            ReturnParser(parser);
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
        SimdJsonParser parser = RentParser();
        try
        {
            return parser.TryDeserialize(utf8Json, out value, out exception);
        }
        finally
        {
            ReturnParser(parser);
        }
    }

    // ------------------------------------------------------------------ internals

    /// <summary>
    /// The parser of the current thread, taken out of its slot while in use: a read that calls the static methods again
    /// (from a setter) gets its own parser.
    /// </summary>
    private static SimdJsonParser RentParser()
    {
        SimdJsonParser parser = t_parser ?? new SimdJsonParser();
        t_parser = null;
        return parser;
    }

    /// <summary>
    /// Keeps the parser for the thread only if what it holds is small (see <see cref="SimdJsonParser.RetainedBytes"/>): each
    /// thread of a server would otherwise keep the buffers of its largest input.
    /// </summary>
    private static void ReturnParser(SimdJsonParser parser)
    {
        if (parser.RetainedBytes <= KeptParserBytes)
        {
            t_parser = parser;
        }
    }

    /// <summary>The size of the output buffer (tests).</summary>
    internal int BufferCapacity => _buffer.Length;

    /// <summary>The bytes held by the parser the current thread keeps for <see cref="Deserialize{T}"/>, 0 if none (tests).</summary>
    internal static long ThreadParserBytes => t_parser?.RetainedBytes ?? 0;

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
        byte[] bigger = GC.AllocateUninitializedArray<byte>((int)size);
        written.CopyTo(bigger);
        _buffer = bigger;
        return bigger;
    }

    private static SimdJsonSerializer RentSerializer()
    {
        SimdJsonSerializer serializer = t_serializer ?? new SimdJsonSerializer();
        t_serializer = null;
        return serializer;
    }

    private static void ReturnSerializer(SimdJsonSerializer serializer)
    {
        if (serializer._buffer.Length > KeptBuffer)
        {
            serializer._buffer = [];
        }
        t_serializer = serializer;
    }
}
