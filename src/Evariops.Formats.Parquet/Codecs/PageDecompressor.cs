using System;
using System.Buffers;
using System.IO.Compression;
using Evariops.Formats.Parquet.Metadata;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace Evariops.Formats.Parquet.Codecs;

/// <summary>
/// Decompresses pages, of any codec the standard gives a format for, each into a destination of exactly the length its header
/// declares: a page that holds more or less is refused.
/// </summary>
/// <remarks>
/// <para>
/// An instance keeps the tables of ZSTD and of GZIP from one page to the next, each made at the first page that needs them: a
/// caller that reads pages side by side gives each thread its own, and decides how many it keeps. It keeps nothing of the other
/// codecs, whose pages any number of threads may read with one instance.
/// </para>
/// <para>
/// A page of ZSTD or of GZIP is one frame or member, or several one after the other, which the standard does not rule out, and
/// nothing past the last. LZO has no format the standard gives, nor has the deprecated LZ4, whose framing it does not document:
/// both are refused.
/// </para>
/// </remarks>
public sealed class PageDecompressor
{
    private ZstdDecompressor? _zstd;
    private ZlibDecompressor? _gzip;

    /// <summary>Decompresses <paramref name="source"/>, a page's bytes, into all of <paramref name="destination"/>.</summary>
    /// <param name="codec">The codec of the page's column chunk.</param>
    /// <param name="source">The compressed bytes, whole and alone: a v2 page's, past its levels.</param>
    /// <param name="destination">Where the page goes, of the length its header declares.</param>
    /// <exception cref="ParquetFormatException">The page is corrupt, or decompresses to another length.</exception>
    /// <exception cref="ParquetUnsupportedException">The codec is one the standard gives no format for, or does not list.</exception>
    /// <exception cref="PlatformNotSupportedException">The process is a 32-bit one, where ZSTD, GZIP and LZ4_RAW are not read.</exception>
    public void Decompress(CompressionCodec codec, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int written;
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
                if (source.Length == destination.Length)
                {
                    source.CopyTo(destination);
                }

                written = source.Length;
                break;
            case CompressionCodec.Snappy:
                Snappy.Decompress(source, destination);
                return;
            case CompressionCodec.Lz4Raw:
                if (!Lz4Block.TryDecompress(source, destination, out written))
                {
                    Corrupt(codec);
                }

                break;
            case CompressionCodec.Brotli:
                if (!BrotliDecoder.TryDecompress(source, destination, out written))
                {
                    Corrupt(codec);
                }

                break;
            case CompressionCodec.Zstd:
            case CompressionCodec.Gzip:
                written = Streams(codec, source, destination);
                break;
            default:
                CodecRules.Refuse(codec);
                return;
        }

        if (written != destination.Length)
        {
            ParquetThrow.Format($"A {StandardNames.Of(codec)} page decompresses to {written} bytes where its header declares {destination.Length}.");
        }
    }

    /// <summary>The frames or members of <paramref name="source"/>, each decompressed after the one before; the bytes they hold.</summary>
    private int Streams(CompressionCodec codec, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int read = 0;
        int written = 0;
        while (read < source.Length)
        {
            OperationStatus status = codec == CompressionCodec.Zstd
                ? (_zstd ??= new ZstdDecompressor()).Decompress(source[read..], destination[written..], out int consumed, out int produced)
                : (_gzip ??= new ZlibDecompressor(ZlibFormat.Gzip)).Decompress(source[read..], destination[written..], out consumed, out produced);
            if (status != OperationStatus.Done)
            {
                Corrupt(codec);
            }

            read += consumed;
            written += produced;
        }

        return written;
    }

    private static void Corrupt(CompressionCodec codec) =>
        ParquetThrow.Format($"A {StandardNames.Of(codec)} page is corrupt, or decompresses to more bytes than its header declares.");
}
