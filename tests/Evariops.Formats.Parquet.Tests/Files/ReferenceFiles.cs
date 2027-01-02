using System.Reflection;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>apache/parquet-testing's files, which the build fetched and checked (tools/ParquetData.proj).</summary>
internal static class ReferenceFiles
{
    internal static readonly string Root = Path.Combine(
        typeof(ReferenceFiles).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "ParquetDataDir").Value!, "parquet-testing");

    /// <summary>The names of the files of <paramref name="directory"/> and below it that end in <paramref name="extension"/>, relative to the root.</summary>
    internal static IEnumerable<string> Names(string directory, string extension) =>
        Directory.EnumerateFiles(Path.Combine(Root, directory), "*" + extension, SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/')).Order(StringComparer.Ordinal);

    internal static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(Root, name));
}
