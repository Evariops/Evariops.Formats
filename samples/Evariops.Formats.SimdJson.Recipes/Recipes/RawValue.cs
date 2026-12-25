using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// A value kept as JSON, to be read later or passed on: a member whose shape the model does not know. It is written
/// back as it was read, byte for byte.
/// </summary>
public sealed class RawValue : ISimdJsonSerializable<RawValue>
{
    private readonly byte[] _utf8;

    /// <summary>A value from its UTF-8 JSON, which is not checked.</summary>
    public RawValue(byte[] utf8Json) => _utf8 = utf8Json;

    /// <summary>The value, as UTF-8 JSON.</summary>
    public ReadOnlySpan<byte> Utf8 => _utf8;

    /// <summary>Reads the value as a typed object.</summary>
    public T? As<T>(SimdJsonParser parser)
        where T : ISimdJsonSerializable<T>
        => parser.Deserialize<T>(_utf8);

    /// <summary>The value is read once, in order: the types that hold one are read as fast as the others.</summary>
    public static bool ReadsWithoutTape => true;

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out RawValue? value)
    {
        if (!reader.TryReadRawValue(out ReadOnlySpan<byte> json))
        {
            value = null;
            return false;                      // not valid JSON: the parser says why
        }
        value = new RawValue(json.ToArray());  // the text is the caller's: copied to be kept
        return true;
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, RawValue? value)
    {
        if (value is null)
        {
            writer.WriteNull();
        }
        else
        {
            writer.WriteRaw(value._utf8);
        }
    }
}
