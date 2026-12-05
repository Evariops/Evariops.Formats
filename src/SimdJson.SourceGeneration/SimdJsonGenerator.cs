using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SimdJson.SourceGeneration;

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

    /// <summary>The name of the step that reads the assembly's default naming policy.</summary>
    internal const string AssemblyPolicyStep = "AssemblyPolicy";

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<TypeModel> types = context.SyntaxProvider.ForAttributeWithMetadataName(
            ModelBuilder.AttributeName,
            predicate: static (node, _) => node is TypeDeclarationSyntax,
            transform: static (context, cancellationToken) => ModelBuilder.Build(context, cancellationToken))
            .WithTrackingName(TypesStep);

        IncrementalValueProvider<int> assemblyPolicy = context.CompilationProvider
            .Select(static (compilation, _) => ModelBuilder.AssemblyNamingPolicy(compilation))
            .WithTrackingName(AssemblyPolicyStep);

        context.RegisterSourceOutput(types.Combine(assemblyPolicy), static (output, pair) => Generate(output, pair.Left, pair.Right));
    }

    private static void Generate(SourceProductionContext output, TypeModel type, int assemblyPolicy)
    {
        foreach (DiagnosticInfo diagnostic in type.Diagnostics)
        {
            output.ReportDiagnostic(diagnostic.ToDiagnostic());
        }
        if (type.Diagnostics.Length > 0)
        {
            return;
        }

        string[] names = Emitter.JsonNames(type, assemblyPolicy);
        bool duplicate = false;
        var seen = new HashSet<string>(System.StringComparer.Ordinal);
        for (int i = 0; i < names.Length; i++)
        {
            if (!seen.Add(names[i]))
            {
                output.ReportDiagnostic(Diagnostics.Create(Diagnostics.DuplicateName, type.Members[i].Location, names[i], type.DisplayName).ToDiagnostic());
                duplicate = true;
            }
        }
        if (duplicate)
        {
            return;
        }

        output.AddSource(type.HintName, SourceText.From(Emitter.Emit(type, names), Encoding.UTF8));
    }
}
