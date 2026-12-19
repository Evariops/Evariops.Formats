using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>Where a typed read failed, in one parse.</summary>
public static class ReadErrors
{
    /// <summary>
    /// Reads a value that is expected to fit, and says where it does not. Use it where a failure is rare, such as the
    /// responses of a known API: the exception costs nothing on success, and carries the code and the JSON path.
    /// </summary>
    /// <exception cref="InvalidDataException">The JSON is invalid, <c>null</c>, or does not fit <typeparamref name="T"/>.</exception>
    public static T Read<T>(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, string source)
        where T : class, ISimdJsonSerializable<T>
    {
        try
        {
            return parser.Deserialize<T>(utf8Json)
                ?? throw new InvalidDataException($"{source} is null where a {typeof(T).Name} was expected.");
        }
        catch (SimdJsonException exception)
        {
            // exception.Error is the code (UnexpectedType, NumberOutOfRange...), exception.Path the place ($.items[3].id);
            // the message holds both.
            throw new InvalidDataException($"{source} does not read as a {typeof(T).Name}: {exception.Message}", exception);
        }
    }

    /// <summary>
    /// Whether the JSON reads as a <typeparamref name="T"/>, without an exception: to try one type, then another. The
    /// code says why it does not; for where, read it again with <see cref="Read{T}"/>.
    /// </summary>
    public static bool TryRead<T>(SimdJsonParser parser, ReadOnlySpan<byte> utf8Json, out T? value, out SimdJsonError error)
        where T : ISimdJsonSerializable<T>
    {
        error = parser.TryDeserialize(utf8Json, out value);
        return error == SimdJsonError.None;
    }
}
