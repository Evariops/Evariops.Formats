using System.Text.Json.Serialization;
using Evariops.Formats.SimdJson;

namespace Evariops.Formats.SimdJson.Recipes;

/// <summary>
/// Polymorphism by hand: a base type whose JSON says which derived type it is, in a <c>kind</c> property. The derived
/// types have generated code; the base type picks one, and the generated code does the rest.
/// </summary>
public abstract class Shape : ISimdJsonSerializable<Shape>
{
    /// <inheritdoc/>
    public static bool TryReadJson(ref SimdJsonReader reader, out Shape? value)
    {
        value = null;
        if (reader.TokenType != SimdJsonTokenType.StartObject)
        {
            return reader.TokenType == SimdJsonTokenType.Null || reader.Fail(SimdJsonValueKind.Object, nameof(Shape));
        }

        // A look ahead, with the random-access API: the reader does not move, and "kind" may come anywhere in the object.
        if (!reader.GetElement().TryGetProperty("kind"u8, out SimdJsonElement kind))
        {
            return reader.Fail(SimdJsonError.MissingRequiredProperty, "Shape.kind");
        }
        if (kind.ValueEquals("circle"u8))
        {
            return Read<Circle>(ref reader, out value);
        }
        if (kind.ValueEquals("rectangle"u8))
        {
            return Read<Rectangle>(ref reader, out value);
        }
        return reader.Fail(SimdJsonError.InvalidValue, "Shape.kind");
    }

    /// <inheritdoc/>
    public static void WriteJson(ref SimdJsonWriter writer, Shape? value)
    {
        switch (value)
        {
            case Circle circle:
                Write(ref writer, circle);
                break;
            case Rectangle rectangle:
                Write(ref writer, rectangle);
                break;
            case null:
                writer.WriteNull();
                break;
            default:
                throw new NotSupportedException($"{value.GetType()} is not a known shape.");
        }
    }

    private static bool Read<T>(ref SimdJsonReader reader, out Shape? value)
        where T : Shape, ISimdJsonSerializable<T>
    {
        bool read = T.TryReadJson(ref reader, out T? shape);
        value = shape;
        return read;
    }

    private static void Write<T>(ref SimdJsonWriter writer, T value)
        where T : Shape, ISimdJsonSerializable<T>
        => T.WriteJson(ref writer, value);
}

/// <summary>A circle. Its <c>kind</c> is a read-only property: written first, ignored when read.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Circle : Shape
{
    [JsonPropertyOrder(-1)]
    public string Kind => "circle";

    public double Radius { get; set; }
}

/// <summary>A rectangle.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Rectangle : Shape
{
    [JsonPropertyOrder(-1)]
    public string Kind => "rectangle";

    public double Width { get; set; }

    public double Height { get; set; }
}

/// <summary>Shapes as members of a type with generated code: the generator calls the base type's own code.</summary>
[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class Drawing
{
    public List<Shape>? Shapes { get; set; }
}
