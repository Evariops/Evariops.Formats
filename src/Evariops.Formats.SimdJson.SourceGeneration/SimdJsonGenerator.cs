using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Evariops.Formats.SimdJson.SourceGeneration;

/// <summary>
/// Implements <c>ISimdJsonSerializable&lt;T&gt;</c> for the partial types marked <c>[SimdJsonSerializable]</c>: reading
/// and writing code generated at build time, with no reflection, for <c>SimdJsonParser.Deserialize&lt;T&gt;</c> and
/// <c>SimdJsonSerializer.Serialize&lt;T&gt;</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class SimdJsonGenerator : IIncrementalGenerator
{
    /// <summary>The name of the step that builds the type models (for the caching tests).</summary>
    internal const string TypesStep = "Types";

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // One model per type, with everything its code depends on (the assembly's naming policy included): the models
        // compare by value, so that a type is generated again only when its model changes.
        IncrementalValuesProvider<TypeModel> types = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelBuilder.AttributeName,
            predicate: static (node, _) => node is TypeDeclarationSyntax,
            transform: static (context, cancellationToken) => ModelBuilder.Build(context, cancellationToken))
            .WithTrackingName(TypesStep);

        // Roslyn compares the names of generated files ignoring case, after every output has run: two types whose names
        // differ only by case would make it drop the whole output. The names that collide (almost always none, so that
        // this value rarely changes) get a suffix.
        IncrementalValueProvider<EquatableArray<string>> collisions = types
            .Select(static (type, _) => type.HintName)
            .Collect()
            .Select(static (names, _) => Collisions(names));

        context.RegisterSourceOutput(types.Combine(collisions), static (output, pair) => Generate(output, pair.Left, pair.Right));
    }

    private static void Generate(SourceProductionContext output, TypeModel type, EquatableArray<string> collisions)
    {
        foreach (DiagnosticInfo diagnostic in type.Diagnostics)
        {
            output.ReportDiagnostic(diagnostic.ToDiagnostic());
        }
        if (type.Diagnostics.Length > 0 && !type.CanImplement)
        {
            return;
        }

        string hintName = type.HintName;
        if (collisions.Contains(hintName))
        {
            hintName = hintName.Substring(0, hintName.Length - ".SimdJson.g.cs".Length) + "." + Fnv(hintName) + ".SimdJson.g.cs";
        }

        // An exception here would make the compiler drop the output of every type (CS8785): it is reported on this
        // type alone instead.
        try
        {
            output.AddSource(hintName, SourceText.From(Emitter.Emit(type), Encoding.UTF8));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            output.ReportDiagnostic(Diagnostic.Create(Diagnostics.GeneratorFailure, Location.None, type.DisplayName, e.GetType().Name + ": " + e.Message));
        }
    }

    /// <summary>The names equal to another one when case is ignored.</summary>
    private static EquatableArray<string> Collisions(ImmutableArray<string> names)
    {
        var groups = names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Distinct(StringComparer.Ordinal).Count() > 1);
        return new EquatableArray<string>([.. groups.SelectMany(g => g).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal)]);
    }

    /// <summary>The 32-bit FNV-1a hash of <paramref name="text"/>, in hexadecimal: different for names that differ by case.</summary>
    private static string Fnv(string text)
    {
        uint hash = 2166136261;
        foreach (char c in text)
        {
            hash = (hash ^ c) * 16777619;
        }
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }
}
