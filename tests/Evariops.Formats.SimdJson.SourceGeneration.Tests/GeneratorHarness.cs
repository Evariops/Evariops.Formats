using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Evariops.Formats.SimdJson.SourceGeneration.Tests;

/// <summary>Runs the generator on source code, the way the compiler runs it in a project.</summary>
internal static class GeneratorHarness
{
    /// <summary>What every compilation starts from: the symbols of the references are read once.</summary>
    private static readonly CSharpCompilation Empty = CSharpCompilation.Create("Test", references: BuildReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: false));

    /// <summary>The C# of the .NET 10 SDK, as user projects compile it.</summary>
    public static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.CSharp14);

    public static CSharpCompilation Compile(params string[] sources) => Compile(ParseOptions, sources);

    public static CSharpCompilation Compile(CSharpParseOptions options, params string[] sources)
        => Empty.AddSyntaxTrees(sources.Select((s, i) => CSharpSyntaxTree.ParseText(s, options, path: $"Source{i}.cs")));

    public static GeneratorDriver CreateDriver(bool trackSteps = false, CSharpParseOptions? options = null) => CSharpGeneratorDriver.Create(
        [new SimdJsonGenerator().AsSourceGenerator()],
        parseOptions: options ?? ParseOptions,
        driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: trackSteps));

    /// <summary>Runs the generator: its diagnostics, its sources, and the compilation with them added.</summary>
    public static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources, Compilation Output) Run(params string[] sources)
        => Run(ParseOptions, sources);

    /// <summary><see cref="Run(string[])"/> in another language version.</summary>
    public static (ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<GeneratedSourceResult> Sources, Compilation Output) Run(CSharpParseOptions options, params string[] sources)
    {
        CSharpCompilation compilation = Compile(options, sources);
        GeneratorDriver driver = CreateDriver(options: options);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out _);
        GeneratorRunResult result = driver.GetRunResult().Results[0];
        return (result.Diagnostics, result.GeneratedSources, output);
    }

    /// <summary>The errors and warnings of a compilation (hidden and info diagnostics left out).</summary>
    public static Diagnostic[] Problems(Compilation compilation) =>
        [.. compilation.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning)];

    private static MetadataReference[] BuildReferences()
    {
        // The runtime's own assemblies (System.Text.Json included), and Evariops.Formats.SimdJson.
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = trusted.Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
        references.Add(MetadataReference.CreateFromFile(typeof(SimdJsonParser).Assembly.Location));
        return [.. references];
    }
}
