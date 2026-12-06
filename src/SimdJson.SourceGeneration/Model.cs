using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SimdJson.SourceGeneration;

// The models of the pipeline: plain values with value equality, no symbols and no syntax, so that the compiler can
// cache every step after them and keep no compilation alive.

/// <summary>How a value is read and written.</summary>
internal enum ShapeKind
{
    Boolean,
    Byte,
    SByte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Single,
    Double,
    Decimal,
    Char,
    String,
    DateTime,
    DateTimeOffset,
    DateOnly,
    TimeOnly,
    TimeSpan,
    Guid,
    Uri,
    /// <summary><c>byte[]</c>, as a Base64 string.</summary>
    Base64,
    /// <summary><see cref="System.Nullable{T}"/>: <see cref="TypeShape.Element"/> is the underlying type.</summary>
    Nullable,
    Enum,
    /// <summary>A type with an implementation of <c>ISimdJsonSerializable</c>.</summary>
    Object,
    /// <summary>A single-dimensional array (not <c>byte[]</c>).</summary>
    Array,
    /// <summary><c>List&lt;T&gt;</c> and the interfaces it implements.</summary>
    List,
    /// <summary><c>Dictionary&lt;string, T&gt;</c> and the interfaces it implements.</summary>
    Dictionary,
}

/// <summary>A type as the generated code reads and writes it.</summary>
/// <param name="Kind">The kind of value.</param>
/// <param name="TypeName">The fully qualified C# name of the type (<c>global::System.Collections.Generic.List&lt;int&gt;</c>).</param>
/// <param name="DisplayName">A short name for error messages (<c>List&lt;int&gt;</c>).</param>
/// <param name="IsValueType">Whether the type is a value type.</param>
/// <param name="Element">The underlying type of a nullable, the element of a collection, the value of a dictionary.</param>
/// <param name="ConstructName">The type a collection is created as (<c>List&lt;T&gt;</c> for <c>IList&lt;T&gt;</c>).</param>
/// <param name="Enum">The members of an enum.</param>
/// <param name="DirectCall">For an object: its generated methods can be called directly (rather than through the interface).</param>
internal sealed record TypeShape(
    ShapeKind Kind,
    string TypeName,
    string DisplayName,
    bool IsValueType,
    TypeShape? Element,
    string? ConstructName,
    EnumShape? Enum,
    bool DirectCall);

/// <summary>An enum.</summary>
/// <param name="Underlying">The kind of its underlying integer type.</param>
/// <param name="UnderlyingKeyword">The C# keyword of its underlying type (<c>int</c>).</param>
/// <param name="AsString">Written as names (<c>JsonStringEnumConverter</c>), otherwise as numbers.</param>
/// <param name="Members">The members, in declaration order.</param>
internal sealed record EnumShape(ShapeKind Underlying, string UnderlyingKeyword, bool AsString, EquatableArray<EnumMember> Members);

/// <summary>A member of an enum.</summary>
/// <param name="Name">The C# name, escaped if it is a keyword.</param>
/// <param name="JsonName">The name written (<c>JsonStringEnumMemberName</c>, or the C# name).</param>
/// <param name="Value">Its value, as a C# literal of the underlying type.</param>
internal sealed record EnumMember(string Name, string JsonName, string Value);

/// <summary>How a member is set when read.</summary>
internal enum SetterKind
{
    /// <summary>Not set (not read).</summary>
    None,
    /// <summary>An assignment: a settable property or a field.</summary>
    Assignment,
    /// <summary>An <c>init</c> accessor, called through an <c>UnsafeAccessor</c>.</summary>
    Init,
    /// <summary>Only through the constructor.</summary>
    Constructor,
}

/// <summary>When a member is written.</summary>
internal enum WriteCondition
{
    Always,
    WhenNotNull,
    WhenNotDefault,
}

/// <summary>A member of a serializable type.</summary>
/// <param name="Name">The C# name, escaped if it is a keyword.</param>
/// <param name="MetadataName">The C# name as metadata has it (for the <c>set_</c> accessor of an <c>UnsafeAccessor</c>).</param>
/// <param name="JsonName">The name from <c>[JsonPropertyName]</c>; null to apply the naming policy to <paramref name="MetadataName"/>.</param>
/// <param name="Shape">How its value is read and written.</param>
/// <param name="Write">Whether it is written.</param>
/// <param name="Setter">How it is set when read (<see cref="SetterKind.None"/>: not read).</param>
/// <param name="DeclaringType">The fully qualified type that declares it (for an <c>UnsafeAccessor</c>).</param>
/// <param name="DeclaringTypeIsValueType">Whether that type is a struct.</param>
/// <param name="IsRequired">C# <c>required</c> or <c>[JsonRequired]</c>: missing in the JSON is an error.</param>
/// <param name="Condition">When it is written.</param>
/// <param name="Order">From <c>[JsonPropertyOrder]</c>.</param>
/// <param name="Location">Where it is declared, for diagnostics.</param>
internal sealed record MemberModel(
    string Name,
    string MetadataName,
    string? JsonName,
    TypeShape Shape,
    bool Write,
    SetterKind Setter,
    string DeclaringType,
    bool DeclaringTypeIsValueType,
    bool IsRequired,
    WriteCondition Condition,
    int Order,
    LocationInfo? Location);

/// <summary>A parameter of the constructor used to create the type.</summary>
/// <param name="Member">The index of the member it sets.</param>
/// <param name="DefaultValue">The value passed when the JSON lacks the member: the parameter's default, or <c>default</c>.</param>
internal sealed record ParameterModel(int Member, string DefaultValue);

/// <summary>A type marked <c>[SimdJsonSerializable]</c>.</summary>
/// <param name="Namespace">Its namespace, null for the global namespace.</param>
/// <param name="ContainingTypes">The declarations of the types that contain it, outermost first (<c>partial class Outer</c>).</param>
/// <param name="Declaration">Its own partial declaration (<c>partial record struct Point</c>).</param>
/// <param name="Name">Its name.</param>
/// <param name="DisplayName">A short name for messages.</param>
/// <param name="FullName">Its fully qualified C# name.</param>
/// <param name="HintName">The name of the generated file.</param>
/// <param name="IsValueType">Whether it is a struct.</param>
/// <param name="NamingPolicy">The <c>JsonKnownNamingPolicy</c> of its attribute; null to use the assembly's.</param>
/// <param name="DisallowUnmapped">Unknown properties are errors (<c>JsonUnmappedMemberHandling.Disallow</c>).</param>
/// <param name="Members">The members read or written, in writing order.</param>
/// <param name="Parameters">The parameters of the constructor, empty for a parameterless one.</param>
/// <param name="ConstructorAccessor">The constructor is called through an <c>UnsafeAccessor</c> (required members it does not set).</param>
/// <param name="ConstructorParameterTypes">The parameter types of the constructor, for the accessor.</param>
/// <param name="CreateAsDefault">A struct without an explicit constructor to run: created as <c>default</c>.</param>
/// <param name="Recursive">
/// A value can contain another value of the type (through members, collections, other serializable types): the reader
/// calls itself once per level of the document, and checks the stack.
/// </param>
/// <param name="Diagnostics">The errors found; no code is generated when there are any.</param>
internal sealed record TypeModel(
    string? Namespace,
    EquatableArray<string> ContainingTypes,
    string Declaration,
    string Name,
    string DisplayName,
    string FullName,
    string HintName,
    bool IsValueType,
    int? NamingPolicy,
    bool DisallowUnmapped,
    EquatableArray<MemberModel> Members,
    EquatableArray<ParameterModel> Parameters,
    bool ConstructorAccessor,
    EquatableArray<string> ConstructorParameterTypes,
    bool CreateAsDefault,
    bool Recursive,
    EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>A source location without its syntax tree.</summary>
internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan LineSpan)
{
    public Location ToLocation() => Location.Create(Path, Span, LineSpan);

    public static LocationInfo? From(Location? location)
        => location is null || location.SourceTree is null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);

    public static LocationInfo? From(ISymbol symbol)
    {
        foreach (Location location in symbol.Locations)
        {
            if (location.IsInSource)
            {
                return From(location);
            }
        }
        return null;
    }
}

/// <summary>A diagnostic to report, without its descriptor object (see <see cref="Diagnostics"/>).</summary>
internal sealed record DiagnosticInfo(string Id, LocationInfo? Location, EquatableArray<string> Arguments)
{
    public Diagnostic ToDiagnostic() =>
        Diagnostic.Create(Diagnostics.Get(Id), Location?.ToLocation(), [.. Arguments]);
}
