using System.Diagnostics.CodeAnalysis;
using Evariops.Formats.Parquet.Metadata;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace Evariops.Formats.Parquet.Codecs;

/// <summary>What a page's codec may be, and the levels of each: the same to read and to write.</summary>
internal static class CodecRules
{
    /// <summary>The least and the greatest level of <paramref name="codec"/>, and its own where none is asked; 0 for a codec that has none.</summary>
    internal static (int Least, int Most, int Own) Levels(CompressionCodec codec)
    {
        switch (codec)
        {
            case CompressionCodec.Uncompressed or CompressionCodec.Snappy or CompressionCodec.Lz4Raw:
                return (0, 0, 0);
            case CompressionCodec.Zstd:
                return (ZstdCompressor.MinLevel, ZstdCompressor.MaxLevel, ZstdCompressor.DefaultLevel);
            case CompressionCodec.Gzip:
                return (ZlibCompressor.MinLevel, ZlibCompressor.MaxLevel, ZlibCompressor.DefaultLevel);
            case CompressionCodec.Brotli:
                return (0, 11, 4);
            default:
                Refuse(codec);
                return default;
        }
    }

    /// <summary>Refuses a codec that has no format to read or to write.</summary>
    [DoesNotReturn]
    internal static void Refuse(CompressionCodec codec) =>
        ParquetThrow.Unsupported(StandardNames.Of(codec), ParquetComponentKind.Codec, codec switch
        {
            CompressionCodec.Lzo => "The standard gives no format for LZO, only a library to be compatible with.",
            CompressionCodec.Lz4 => "The deprecated LZ4 codec has a framing the standard does not document; LZ4_RAW is the one that replaces it.",
            _ => $"The standard lists no codec {StandardNames.Of(codec)}.",
        });
}
