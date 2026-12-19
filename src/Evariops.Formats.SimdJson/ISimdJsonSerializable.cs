namespace Evariops.Formats.SimdJson;

/// <summary>
/// A type that reads and writes itself as JSON. The SimdJson source generator implements it for the types marked
/// <see cref="SimdJsonSerializableAttribute"/>; it can also be implemented by hand.
/// </summary>
/// <typeparam name="TSelf">The type itself.</typeparam>
/// <remarks>
/// The members are static, so that <see cref="SimdJsonParser.Deserialize{T}"/> and
/// <see cref="SimdJsonSerializer.Serialize{T}(T)"/> find them through the type argument: a type without an
/// implementation is a compile error at the call site, not an exception at run time.
/// </remarks>
public interface ISimdJsonSerializable<TSelf>
    where TSelf : ISimdJsonSerializable<TSelf>
{
    /// <summary>Reads a value.</summary>
    /// <param name="reader">
    /// On entry, positioned on the first token of the value (<see cref="SimdJsonTokenType.StartObject"/>, or
    /// <see cref="SimdJsonTokenType.Null"/> for a class); on success, on its last token.
    /// </param>
    /// <param name="value">The value read; <c>null</c> for a JSON <c>null</c> when <typeparamref name="TSelf"/> is a class.</param>
    /// <returns>
    /// true on success; false when the JSON does not fit the type, after <see cref="SimdJsonReader.Fail(SimdJsonValueKind, string)"/>
    /// or <see cref="SimdJsonReader.Fail(SimdJsonError, string?)"/> has recorded why. Nested values return false the same way,
    /// so the first error stops the read, without an exception.
    /// </returns>
    static abstract bool TryReadJson(ref SimdJsonReader reader, out TSelf? value);

    /// <summary>Writes a value (<c>null</c> for a null class instance).</summary>
    static abstract void WriteJson(ref SimdJsonWriter writer, TSelf? value);
}
