using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Formats.SimdJson.SourceGeneration;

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
    bool DirectCall)
{
    /// <summary>
    /// Whether the strings read for the type itself, a string or the keys of a dictionary, go through the table of repeated ones.
    /// Set by <see cref="WithRepeatedStrings"/> only.
    /// </summary>
    public bool Repeated { get; init; }

    /// <summary>Whether a value holds strings that <c>[SimdJsonRepeated]</c> can be about: itself, or through collections.</summary>
    public bool HoldsStrings => Kind switch
    {
        ShapeKind.String or ShapeKind.Dictionary => true,
        ShapeKind.Array or ShapeKind.List => Element!.HoldsStrings,
        _ => false,
    };

    /// <summary>The shape as a member marked <c>[SimdJsonRepeated]</c> is read. It is written as before.</summary>
    public TypeShape WithRepeatedStrings() => Kind switch
    {
        ShapeKind.String => this with { Repeated = true },
        ShapeKind.Dictionary => this with { Repeated = true, Element = Element!.WithRepeatedStrings() },
        ShapeKind.Array or ShapeKind.List => this with { Element = Element!.WithRepeatedStrings() },
        _ => this,
    };
}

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
/// <param name="JsonName">The JSON name: from <c>[JsonPropertyName]</c>, else the naming policy applied to <paramref name="MetadataName"/>.</param>
/// <param name="Shape">How its value is read and written.</param>
/// <param name="Write">Whether it is written.</param>
/// <param name="Setter">How it is set when read (<see cref="SetterKind.None"/>: not read).</param>
/// <param name="DeclaringType">The fully qualified type that declares it (for an <c>UnsafeAccessor</c>).</param>
/// <param name="DeclaringTypeIsValueType">Whether that type is a struct.</param>
/// <param name="Hidden">Whether another member hides it, so that it is reached through <paramref name="DeclaringType"/>: <c>((Base)value).X</c>.</param>
/// <param name="GenericInit">For an <c>init</c> member of a generic base class: the generic form of its accessor.</param>
/// <param name="IsRequired">C# <c>required</c> or <c>[JsonRequired]</c>: missing in the JSON is an error.</param>
/// <param name="Condition">When it is written.</param>
/// <param name="Repeated"><c>[SimdJsonRepeated]</c>: its strings come from the table of repeated ones when they are there.</param>
/// <param name="Skippable"><c>[SimdJsonSkippable]</c>: skipped when the parser says so.</param>
/// <remarks>No source location: a line added above the type would make the model differ and its code be generated again.</remarks>
internal sealed record MemberModel(
    string Name,
    string MetadataName,
    string JsonName,
    TypeShape Shape,
    bool Write,
    SetterKind Setter,
    string DeclaringType,
    bool DeclaringTypeIsValueType,
    bool Hidden,
    GenericAccessor? GenericInit,
    bool IsRequired,
    WriteCondition Condition,
    bool Repeated,
    bool Skippable);

/// <summary>
/// The <c>UnsafeAccessor</c> of an <c>init</c> accessor declared in a generic class, which the runtime resolves only in a
/// generic type with the same type parameters (.NET 10): <c>SimdJsonInit3&lt;T&gt;.Set(Base&lt;T&gt; instance, T value)</c>,
/// called as <c>SimdJsonInit3&lt;int&gt;.Set(...)</c>.
/// </summary>
/// <param name="TypeParameters">The type parameters of the declaring class and of the classes that contain it, outermost first (<c>T</c>).</param>
/// <param name="Constraints">Their <c>where</c> clauses.</param>
/// <param name="DeclaringType">The declaring class over those parameters (<c>global::Base&lt;T&gt;</c>).</param>
/// <param name="ValueType">The type of the property over those parameters (<c>T</c>).</param>
/// <param name="TypeArguments">The type arguments of the base class (<c>int</c>).</param>
internal sealed record GenericAccessor(string TypeParameters, string Constraints, string DeclaringType, string ValueType, string TypeArguments);

/// <summary>A parameter of the constructor used to create the type.</summary>
/// <param name="Member">The index of the member it sets; -1 for a member left out with <c>[JsonIgnore]</c>, which always gets the default.</param>
/// <param name="DefaultValue">The value passed when the JSON lacks the member: the parameter's default, or <c>default</c>.</param>
internal sealed record ParameterModel(int Member, string DefaultValue);

/// <summary>A type marked <c>[SimdJsonSerializable]</c>.</summary>
/// <param name="Namespace">Its namespace, keywords escaped (<c>Acme.@event</c>); null for the global namespace.</param>
/// <param name="ContainingTypes">The declarations of the types that contain it, outermost first (<c>partial class Outer</c>).</param>
/// <param name="Declaration">Its own partial declaration (<c>partial record struct Point</c>).</param>
/// <param name="Name">Its name.</param>
/// <param name="DisplayName">A short name for messages.</param>
/// <param name="FullName">Its fully qualified C# name.</param>
/// <param name="HintName">The name of the generated file, from the metadata names (no <c>@</c>, which Roslyn refuses).</param>
/// <param name="IsValueType">Whether it is a struct.</param>
/// <param name="DisallowUnmapped">Unknown properties are errors (<c>JsonUnmappedMemberHandling.Disallow</c>).</param>
/// <param name="IgnoredNames">With <paramref name="DisallowUnmapped"/>, the JSON names of the members left out: skipped, not errors.</param>
/// <param name="Members">The members read or written, in writing order.</param>
/// <param name="Parameters">The parameters of the constructor, empty for a parameterless one.</param>
/// <param name="ConstructorAccessor">The constructor is called through an <c>UnsafeAccessor</c> (required members it does not set).</param>
/// <param name="ConstructorParameterTypes">The parameter types of the constructor, for the accessor.</param>
/// <param name="CreateAsDefault">A struct without an explicit constructor to run: created as <c>default</c>.</param>
/// <param name="Recursive">
/// A value can contain another value of the type (through members, collections, other serializable types): the reader
/// calls itself once per level of the document, and checks the stack.
/// </param>
/// <param name="Suppressions">
/// The diagnostics the generated file disables: the IDs of the <c>[Experimental]</c> and <c>[Obsolete(DiagnosticId = ...)]</c>
/// APIs it uses, which the user's own declarations already accepted.
/// </param>
/// <param name="CanImplement">
/// The type can receive a generated part (partial, not generic, not static, not file-local): when it has errors, a part
/// that implements the interface by throwing is generated, so that the code that uses the type reports no error of its
/// own besides the generator's.
/// </param>
/// <param name="Diagnostics">The errors found; only that throwing part is generated when there are any.</param>
internal sealed record TypeModel(
    string? Namespace,
    EquatableArray<string> ContainingTypes,
    string Declaration,
    string Name,
    string DisplayName,
    string FullName,
    string HintName,
    bool IsValueType,
    bool DisallowUnmapped,
    EquatableArray<string> IgnoredNames,
    EquatableArray<MemberModel> Members,
    EquatableArray<ParameterModel> Parameters,
    bool ConstructorAccessor,
    EquatableArray<string> ConstructorParameterTypes,
    bool CreateAsDefault,
    bool Recursive,
    EquatableArray<string> Suppressions,
    bool CanImplement,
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
