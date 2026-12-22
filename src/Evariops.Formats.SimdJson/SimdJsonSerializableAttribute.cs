using System.Text.Json.Serialization;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Marks a partial class, struct or record for the SimdJson source generator, which implements
/// <see cref="ISimdJsonSerializable{TSelf}"/> for it at build time: <see cref="SimdJsonParser.Deserialize{T}"/> reads it
/// and <see cref="SimdJsonSerializer.Serialize{T}(T)"/> writes it, with no reflection.
/// </summary>
/// <remarks>
/// <para>
/// The members follow the rules of System.Text.Json: public properties with a public getter are written, those with a
/// public setter or <c>init</c> accessor are read, and fields only with <see cref="JsonIncludeAttribute"/>. The generator
/// honors <see cref="JsonPropertyNameAttribute"/>, <see cref="JsonIgnoreAttribute"/>, <see cref="JsonIncludeAttribute"/>,
/// <see cref="JsonRequiredAttribute"/> (and C# <c>required</c> members), <see cref="JsonPropertyOrderAttribute"/>,
/// <see cref="JsonConstructorAttribute"/>, <see cref="JsonUnmappedMemberHandlingAttribute"/> and, for enums written as
/// names, <see cref="JsonStringEnumConverter{TEnum}"/> and <see cref="JsonStringEnumMemberNameAttribute"/>. Anything it does
/// not support is a build error, never a silent difference: any other attribute of System.Text.Json, and a converter of
/// your own, on a member, a type or an enum.
/// </para>
/// <para>
/// On an assembly, the attribute sets the defaults of the types marked in it (a type's own attribute takes precedence).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Assembly, Inherited = false, AllowMultiple = false)]
public sealed class SimdJsonSerializableAttribute : Attribute
{
    /// <summary>
    /// How member names become JSON names when they have no <see cref="JsonPropertyNameAttribute"/>:
    /// <see cref="JsonKnownNamingPolicy.Unspecified"/> (the default) keeps the C# names. The policies of .NET 10 are
    /// supported; one that a later .NET adds is a build error.
    /// </summary>
    public JsonKnownNamingPolicy PropertyNamingPolicy { get; set; }
}
