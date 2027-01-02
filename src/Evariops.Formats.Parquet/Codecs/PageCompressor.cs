using System;
using System.Buffers;
using System.IO.Compression;
using Evariops.Formats.Parquet.Metadata;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zlib;
using ManagedCompressions.Zstd;

namespace Evariops.Formats.Parquet.Codecs;

/// <summary>Compresses pages with one codec, at one level.</summary>
/// <remarks>
/// An instance keeps its codec's tables from one page to the next, megabytes at the highest levels of ZSTD: a caller that
/// compresses pages side by side gives each thread its own, and decides how many it keeps. One instance is used by one thread
/// at a time.
/// </remarks>
public sealed class PageCompressor
{
    private const int BrotliWindowLog = 22;

    private readonly ZstdCompressor? _zstd;
    private readonly ZlibCompressor? _gzip;
    private readonly Lz4Compressor? _lz4;

    /// <summary>A compressor of <paramref name="codec"/>.</summary>
    /// <param name="codec">The codec.</param>
    /// <param name="level">
    /// The level: -131072 to 22 for ZSTD, 0 to 9 for GZIP, 0 to 11 for BROTLI, which the other codecs do not have; null for the
    /// codec's own, 3 for ZSTD, 6 for GZIP and 4 for BROTLI.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException">The codec does not have that level.</exception>
    /// <exception cref="ParquetUnsupportedException">The codec is one the standard gives no format for, or does not list.</exception>
    /// <exception cref="PlatformNotSupportedException">The process is a 32-bit one, where ZSTD, GZIP and LZ4_RAW are not written.</exception>
    public PageCompressor(CompressionCodec codec, int? level = null)
    {
        (int least, int most, int own) = CodecRules.Levels(codec);
        if (level < least || level > most)
        {
            throw new ArgumentOutOfRangeException(nameof(level), level,
                least == most ? $"{StandardNames.Of(codec)} takes no level." : $"The levels of {StandardNames.Of(codec)} are {least} to {most}.");
        }

        Codec = codec;
        Level = level ?? own;
        switch (codec)
        {
            case CompressionCodec.Zstd:
                _zstd = new ZstdCompressor(Level);
                Level = _zstd.Level;
                break;
            case CompressionCodec.Gzip:
                _gzip = new ZlibCompressor(Level, ZlibFormat.Gzip);
                break;
            case CompressionCodec.Lz4Raw:
                _lz4 = new Lz4Compressor();
                break;
        }
    }

    /// <summary>The codec.</summary>
    public CompressionCodec Codec { get; }

    /// <summary>The level; 0 for a codec that has none.</summary>
    public int Level { get; }

    /// <summary>The most bytes a page of <paramref name="length"/> bytes compresses to, at any level: what <see cref="Compress"/> is given room for.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative, or the bound passes what an array holds.</exception>
    /// <exception cref="ParquetUnsupportedException">The codec is one the standard gives no format for, or does not list.</exception>
    public static int MaxCompressedLength(CompressionCodec codec, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
                return length;
            case CompressionCodec.Snappy:
                return Snappy.MaxCompressedLength(length);
            case CompressionCodec.Lz4Raw:
                return Lz4Block.MaxCompressedLength(length);
            case CompressionCodec.Zstd:
                return ZstdCompressor.GetMaxCompressedLength(length);
            case CompressionCodec.Gzip:
                return ZlibCompressor.GetMaxCompressedLength(length, ZlibFormat.Gzip);
            case CompressionCodec.Brotli:
                return BrotliEncoder.GetMaxCompressedLength(length);
            default:
                CodecRules.Refuse(codec);
                return 0;
        }
    }

    /// <summary>Compresses <paramref name="source"/>, a page, into <paramref name="destination"/>; the bytes written.</summary>
    /// <param name="source">The page's bytes: a v2 page's, past its levels.</param>
    /// <param name="destination">Where they go: <see cref="MaxCompressedLength"/> bytes at least.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is shorter than that.</exception>
    public int Compress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        if (destination.Length < MaxCompressedLength(Codec, source.Length))
        {
            throw new ArgumentException("The destination is shorter than the longest a compression can take.", nameof(destination));
        }

        int written;
        bool fits;
        switch (Codec)
        {
            case CompressionCodec.Snappy:
                return Snappy.Compress(source, destination);
            case CompressionCodec.Lz4Raw:
                return _lz4!.Compress(source, destination);
            case CompressionCodec.Zstd:
                fits = _zstd!.Compress(source, destination, out _, out written) == OperationStatus.Done;
                break;
            case CompressionCodec.Gzip:
                fits = _gzip!.TryCompress(source, destination, out written);
                break;
            case CompressionCodec.Brotli:
                fits = BrotliEncoder.TryCompress(source, destination, out written, Level, BrotliWindowLog);
                break;
            default:
                source.CopyTo(destination);
                return source.Length;
        }

        return fits ? written : throw new InvalidOperationException($"A {StandardNames.Of(Codec)} compression of {source.Length} bytes passed its own bound.");
    }
}
