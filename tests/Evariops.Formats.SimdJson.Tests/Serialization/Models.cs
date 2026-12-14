using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

// The models of the serialization tests: every supported shape and System.Text.Json attribute. Each one is compared
// with System.Text.Json, reflection-based, with the same naming policy.

public enum Color
{
    Red,
    Green,
    Blue,
}

[JsonConverter(typeof(JsonStringEnumConverter<Shade>))]
public enum Shade : byte
{
    Light = 1,
    Dark = 2,
    [JsonStringEnumMemberName("very-dark")]
    VeryDark = 3,
    Default = 1,
}

public enum Big : long
{
    Small = -1,
    Large = long.MaxValue,
}

[SimdJsonSerializable]
public sealed partial class Primitives
{
    public bool Boolean { get; set; }
    public byte Byte { get; set; }
    public sbyte SByte { get; set; }
    public short Int16 { get; set; }
    public ushort UInt16 { get; set; }
    public int Int32 { get; set; }
    public uint UInt32 { get; set; }
    public long Int64 { get; set; }
    public ulong UInt64 { get; set; }
    public float Single { get; set; }
    public double Double { get; set; }
    public decimal Decimal { get; set; }
    public char Char { get; set; }
    public string? String { get; set; }
    public DateTime DateTime { get; set; }
    public DateTimeOffset DateTimeOffset { get; set; }
    public DateOnly DateOnly { get; set; }
    public TimeOnly TimeOnly { get; set; }
    public TimeSpan TimeSpan { get; set; }
    public Guid Guid { get; set; }
    public Uri? Uri { get; set; }
    public byte[]? Bytes { get; set; }
    public Color Color { get; set; }
    public Shade Shade { get; set; }
    public Big Big { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Color ColorName { get; set; }
}

[SimdJsonSerializable]
public sealed partial class Nullables
{
    public int? Int32 { get; set; }
    public double? Double { get; set; }
    public decimal? Decimal { get; set; }
    public DateTime? DateTime { get; set; }
    public Guid? Guid { get; set; }
    public Color? Color { get; set; }
    public Shade? Shade { get; set; }
    public Point? Point { get; set; }
    public string? String { get; set; }
    public Primitives? Object { get; set; }
}

[SimdJsonSerializable]
public partial struct Point
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
}

[SimdJsonSerializable]
public sealed partial class Collections
{
    public int[]? Array { get; set; }
    public List<string?>? List { get; set; }
    public IList<Point>? Points { get; set; }
    public IEnumerable<int>? Enumerable { get; set; }
    public IReadOnlyList<int?>? ReadOnly { get; set; }
    public ICollection<Color>? Colors { get; set; }
    public IReadOnlyCollection<Shade>? Shades { get; set; }
    public Dictionary<string, int>? Dictionary { get; set; }
    public IDictionary<string, string?>? Strings { get; set; }
    public IReadOnlyDictionary<string, Point>? PointsByName { get; set; }
    public int[][]? Jagged { get; set; }
    public List<List<int>>? Nested { get; set; }
    public byte[][]? Blobs { get; set; }
    public Dictionary<string, List<Point?>>? Mixed { get; set; }
}

[SimdJsonSerializable]
public sealed partial record Person(string Name, int Age)
{
    public string? Email { get; init; }

    public List<string>? Tags { get; set; }
}

[SimdJsonSerializable]
public readonly partial record struct Coordinates(double Latitude, double Longitude);

[SimdJsonSerializable]
public sealed partial class WithRequired
{
    public required string Id { get; set; }

    public required int Count { get; init; }

    [JsonRequired]
    public string? Label { get; set; }

    public string Note { get; set; } = "none";
}

[SimdJsonSerializable]
public sealed partial class WithInit
{
    public string Name { get; init; } = "default";

    public int Value { get; init; } = 42;

    public List<int> Items { get; init; } = [1, 2];
}

[SimdJsonSerializable]
public sealed partial class WithConstructor
{
    [JsonConstructor]
    public WithConstructor(string name, int count = 7, Color color = Color.Blue)
    {
        Name = name;
        Count = count;
        Color = color;
    }

    public WithConstructor()
        : this("parameterless")
    {
    }

    public string Name { get; }

    public int Count { get; }

    public Color Color { get; }

    public double Extra { get; set; } = 1.5;
}

[SimdJsonSerializable]
public sealed partial class WithAttributes
{
    [JsonPropertyName("custom_name")]
    public int Renamed { get; set; }

    [JsonIgnore]
    public int Ignored { get; set; } = 5;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SkippedWhenNull { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SkippedWhenDefault { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double? NullableWhenDefault { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Kept { get; set; }

    [JsonPropertyOrder(-1)]
    public int First { get; set; }

    [JsonPropertyOrder(10)]
    public int Last { get; set; }

    [JsonInclude]
    public int Field;

    [JsonInclude]
    public int PrivateSetter { get; private set; }

    public int PublicGetterOnly { get; } = 3;

    public int Computed => First + Last;

    public string Escaped { get; set; } = "";

    [JsonPropertyName("é\"\\\t")]
    public int Strange { get; set; }

    public void SetPrivate(int value) => PrivateSetter = value;
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class SnakeCase
{
    public int UserId { get; set; }
    public string? XMLHttpRequest { get; set; }
    public int SHA512Hash { get; set; }

    [JsonPropertyName("Explicit")]
    public int Kept { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public sealed partial class CamelCase
{
    public int UserId { get; set; }
    public string? URLValue { get; set; }
    public int A { get; set; }
}

public class Animal
{
    public string? Name { get; set; }

    public virtual int Legs { get; set; }

    public int Hidden { get; set; }
}

[SimdJsonSerializable]
public sealed partial class Dog : Animal
{
    public bool GoodBoy { get; set; }

    public override int Legs { get; set; } = 4;

    public new string? Hidden { get; set; }
}

public partial class Outer
{
    [SimdJsonSerializable]
    public sealed partial class Inner
    {
        public int Value { get; set; }
    }
}

[SimdJsonSerializable]
public sealed partial class Node
{
    public int Id { get; set; }

    public Node? Next { get; set; }

    public List<Node>? Children { get; set; }
}

[SimdJsonSerializable]
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed partial class Strict
{
    public int X { get; set; }
}

[SimdJsonSerializable]
public sealed partial class Empty
{
}

[SimdJsonSerializable]
public sealed partial class Keywords
{
    public int @class { get; set; }

    public string? @event { get; set; }
}

/// <summary>A type implemented by hand, used as a member of generated types.</summary>
public readonly struct Celsius : ISimdJsonSerializable<Celsius>
{
    public Celsius(double degrees) => Degrees = degrees;

    public double Degrees { get; }

    public static bool TryReadJson(ref SimdJsonReader reader, out Celsius value)
    {
        if (reader.TryGetDouble(out double degrees))
        {
            value = new Celsius(degrees);
            return true;
        }
        value = default;
        return reader.Fail(SimdJsonValueKind.Number, "Celsius");
    }

    public static void WriteJson(ref SimdJsonWriter writer, Celsius value) => writer.WriteNumber(value.Degrees);
}

[SimdJsonSerializable]
public sealed partial class Weather
{
    public Celsius Temperature { get; set; }

    public List<Celsius>? History { get; set; }
}

[SimdJsonSerializable]
internal sealed partial class InternalType
{
    public int Value { get; set; }
}

[SimdJsonSerializable]
public sealed partial class StringHolder
{
    public string? Value { get; set; }
}

[SimdJsonSerializable]
public sealed partial class RequiredHolder
{
    public WithRequired? X { get; set; }
}

/// <summary>An implementation written by hand that returns without reading its value.</summary>
public sealed class ReturnsEarly : ISimdJsonSerializable<ReturnsEarly>
{
    public static bool TryReadJson(ref SimdJsonReader reader, out ReturnsEarly? value)
    {
        value = new ReturnsEarly();
        return true;
    }

    public static void WriteJson(ref SimdJsonWriter writer, ReturnsEarly? value) => writer.WriteNull();
}

[SimdJsonSerializable]
public sealed partial class HoldsReturnsEarly
{
    public ReturnsEarly[]? Items { get; set; }
}
