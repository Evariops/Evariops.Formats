using System;
using Microsoft.CodeAnalysis;

namespace Evariops.Formats.SimdJson.SourceGeneration;

/// <summary>
/// The errors of the generator. Anything it cannot generate exactly as System.Text.Json behaves is an error, never a
/// silent difference.
/// </summary>
internal static class Diagnostics
{
    private const string Category = "SimdJson";

    public static readonly DiagnosticDescriptor NotPartial = new(
        "SIMDJSON001",
        "The type must be partial",
        "The type '{0}' must be partial, and so must the types that contain it, for the SimdJson generator to implement it",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedMember = new(
        "SIMDJSON002",
        "The member cannot be serialized",
        "The member '{0}' of '{1}' cannot be serialized: {2}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedAttribute = new(
        "SIMDJSON003",
        "The attribute is not supported",
        "'{0}' on '{1}' is not supported by the SimdJson generator",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor NoConstructor = new(
        "SIMDJSON004",
        "No constructor can be used",
        "The type '{0}' has no constructor the SimdJson generator can use: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor DuplicateName = new(
        "SIMDJSON005",
        "Two members have the same JSON name",
        "The JSON name '{0}' is used by more than one member of '{1}'",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor UnsupportedType = new(
        "SIMDJSON006",
        "The kind of type is not supported",
        "The type '{0}' cannot be marked [SimdJsonSerializable]: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor GeneratorFailure = new(
        "SIMDJSON007",
        "The generator failed on a type",
        "The SimdJson generator failed on '{0}' and generated nothing for it: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public static DiagnosticDescriptor Get(string id) => id switch
    {
        "SIMDJSON001" => NotPartial,
        "SIMDJSON002" => UnsupportedMember,
        "SIMDJSON003" => UnsupportedAttribute,
        "SIMDJSON004" => NoConstructor,
        "SIMDJSON005" => DuplicateName,
        "SIMDJSON006" => UnsupportedType,
        "SIMDJSON007" => GeneratorFailure,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "No diagnostic of the generator has this ID."),
    };

    public static DiagnosticInfo Create(DiagnosticDescriptor descriptor, LocationInfo? location, params string[] arguments)
        => new(descriptor.Id, location, new EquatableArray<string>(arguments));
}
