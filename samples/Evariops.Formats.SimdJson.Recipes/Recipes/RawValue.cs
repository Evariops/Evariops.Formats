using System.Buffers;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// A value kept as JSON, to be read later or passed on: a member whose shape the model does not know. It is written
/// back as it was read, but for its numbers, written from their value (<c>0.10</c> comes back as <c>0.1</c>) and its
/// whitespace, removed.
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

    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out RawValue? value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        reader.GetElement().WriteTo(buffer);   // the value from here, whatever its kind
        reader.Skip();                         // then past it: the contract ends on the value's last token
        value = new RawValue(buffer.WrittenSpan.ToArray());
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
