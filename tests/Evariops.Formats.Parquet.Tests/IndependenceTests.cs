using System.Reflection;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>The library stands alone: what the compiled assembly references, and what its types are named after.</summary>
public sealed class IndependenceTests
{
    private static readonly Assembly Library = typeof(ParquetFooter).Assembly;

    /// <summary>The runtime, and the codecs of pages: nothing else, of this organization or another.</summary>
    [Fact]
    public void TheAssemblyReferencesTheRuntimeAndItsCodecs()
    {
        string[] others = [.. Library.GetReferencedAssemblies().Select(a => a.Name!).Where(name => !name.StartsWith("System.", StringComparison.Ordinal))];
        Assert.Equal(["ManagedCompressions.Lz4", "ManagedCompressions.Zlib", "ManagedCompressions.Zstd"], others.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryTypeIsOfThisLibrary()
    {
        // The compiler's own, which hold constant data and attributes, have no namespace or the runtime's.
        string[] others = [.. Library.GetTypes().Select(t => t.Namespace ?? "").Distinct()
            .Where(name => name is not ("" or "Evariops.Formats.Shared") && !name.StartsWith("Evariops.Formats.Parquet", StringComparison.Ordinal) && !name.StartsWith("System.", StringComparison.Ordinal) && !name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal))];
        Assert.Empty(others);
    }

    /// <summary>Only the tests see what is internal: a library that needs more of it asks for a public member.</summary>
    [Fact]
    public void TheTestsAreItsOnlyFriend() =>
        Assert.Equal(["Evariops.Formats.Parquet.Tests"], Library.GetCustomAttributes<System.Runtime.CompilerServices.InternalsVisibleToAttribute>().Select(a => a.AssemblyName));
}
