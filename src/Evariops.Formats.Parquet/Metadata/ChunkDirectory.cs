using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Evariops.Formats.Parquet.Thrift;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// The column chunks of a footer, each decoded from its place when asked for: a row group's are indexed the first time one of
/// them is, and a file of few chunks keeps them decoded.
/// </summary>
/// <remarks>
/// Thread-safe: what it builds as it is asked, a row group's chunk positions, a decoded chunk, a decrypted metadata, is
/// published once it is whole. Two threads may both build one, and keep the same.
/// </remarks>
public sealed class ChunkDirectory
{
    /// <summary>The chunks a file of at most this many keeps decoded (<see cref="Chunk"/>), some 220 bytes each.</summary>
    private const int MostKeptChunks = 4_096;

    private readonly IChunkMetadataDecryptor? _decryptor;
    private readonly int[]?[] _chunkStarts;

    /// <summary>
    /// Per row group, the chunks' encrypted metadata decrypted, each the first time it is asked for:
    /// boxed, so that the threads that ask for it see a decryption whole or not at all.
    /// </summary>
    private readonly StrongBox<ReadOnlyMemory<byte>>?[]?[] _decrypted;

    /// <summary>
    /// The plaintext chunks decoded, by row group then column, each kept once its bit in <see cref="_keptBits"/> is set
    /// after it is written whole; null until the first is asked for, or for a file of more chunks.
    /// </summary>
    private ColumnChunkMetadata[]? _kept;
    private uint[]? _keptBits;
    private int[]? _keptStarts;

    /// <summary>The chunks of <paramref name="footer"/>.</summary>
    /// <param name="footer">The footer.</param>
    /// <param name="decryptor">What decrypts the chunks' encrypted metadata; null where the caller has no key.</param>
    public ChunkDirectory(ParquetFooter footer, IChunkMetadataDecryptor? decryptor = null)
    {
        ArgumentNullException.ThrowIfNull(footer);
        Footer = footer;
        _decryptor = decryptor;
        _chunkStarts = new int[]?[footer.RowGroups.Length];
        _decrypted = new StrongBox<ReadOnlyMemory<byte>>?[]?[footer.RowGroups.Length];
    }

    /// <summary>The footer the chunks are of.</summary>
    public ParquetFooter Footer { get; }

    /// <summary>The bytes the footer and this hold once every chunk was asked for: its own, where the chunks lie, and those kept decoded.</summary>
    public long HeldBytes
    {
        get
        {
            long chunks = 0;
            foreach (ref readonly RowGroupEntry group in Footer.RowGroups.AsSpan())
            {
                chunks += group.ColumnCount;
            }

            return Footer.Bytes.Length + (chunks * sizeof(int)) + (chunks <= MostKeptChunks ? chunks * Unsafe.SizeOf<ColumnChunkMetadata>() : 0);
        }
    }

    /// <summary>The metadata of column <paramref name="column"/>'s chunk in row group <paramref name="rowGroup"/>.</summary>
    /// <remarks>
    /// A chunk whose metadata is encrypted with its column's key is read from the plaintext of it,
    /// decrypted the first time and kept, where the decryptor has the key; else it is
    /// <see cref="ColumnChunkMetadata.Hidden"/>, its plaintext footer's copy stripped of its statistics
    /// or absent.
    /// </remarks>
    public ColumnChunkMetadata Chunk(int rowGroup, int column)
    {
        // A question asks for a chunk again and again, its pruners and its reads each: 27 times a row group of 8 columns
        // for a filtered count, 104 ns a decode. A plaintext chunk is decoded once where the file's chunks are few.
        int slot = KeptSlot(rowGroup, column);
        if (slot >= 0 && (Volatile.Read(ref _keptBits![slot >> 5]) & (1u << slot)) != 0)
        {
            return _kept![slot];
        }

        ColumnChunkMetadata chunk = ColumnChunkMetadata.Read(Footer.Memory, ChunkStarts(rowGroup)[column]);
        if (!chunk.EncryptedMetadata.IsPresent)
        {
            if (slot >= 0)
            {
                // Two threads may decode it both, and write the same bytes; it is read only once its bit says it is whole.
                _kept![slot] = chunk;
                Interlocked.Or(ref _keptBits![slot >> 5], 1u << slot);
            }

            return chunk;
        }

        return Plaintext(rowGroup, column, chunk) is { } plaintext ? chunk.Decrypted(plaintext) : chunk;
    }

    /// <summary>The metadata of an encrypted <paramref name="chunk"/>, decrypted once; null where there is no key for it.</summary>
    private ReadOnlyMemory<byte>? Plaintext(int rowGroup, int column, in ColumnChunkMetadata chunk)
    {
        if (_decryptor is null)
        {
            return null;
        }

        StrongBox<ReadOnlyMemory<byte>>?[] decrypted = Volatile.Read(ref _decrypted[rowGroup])
            ?? Interlocked.CompareExchange(ref _decrypted[rowGroup], new StrongBox<ReadOnlyMemory<byte>>?[Footer.RowGroups[rowGroup].ColumnCount], null)
            ?? _decrypted[rowGroup]!;
        if (Volatile.Read(ref decrypted[column]) is { } kept)
        {
            return kept.Value;
        }

        if (_decryptor.Decrypt(Footer, rowGroup, column, chunk) is not { } plaintext)
        {
            return null;
        }

        Volatile.Write(ref decrypted[column], new StrongBox<ReadOnlyMemory<byte>>(plaintext));
        return plaintext;
    }

    /// <summary>Where each column chunk of <paramref name="rowGroup"/> starts in the footer, indexed once and kept.</summary>
    private int[] ChunkStarts(int rowGroup)
    {
        int[]? starts = Volatile.Read(ref _chunkStarts[rowGroup]);
        if (starts is not null)
        {
            return starts;
        }

        int first = Footer.RowGroups[rowGroup].ColumnsStart;
        ThriftCompactReader reader = new(Footer.Bytes[first..]);
        starts = new int[reader.ReadListHeader(ThriftType.List, ThriftType.Struct)];
        for (int i = 0; i < starts.Length; i++)
        {
            starts[i] = first + reader.Position;
            reader.Skip(ThriftType.Struct);
        }

        return Interlocked.CompareExchange(ref _chunkStarts[rowGroup], starts, null) ?? starts;
    }

    /// <summary>
    /// The slot of column <paramref name="column"/> of row group <paramref name="rowGroup"/> among the kept chunks; -1 for a
    /// file of more than <see cref="MostKeptChunks"/>, or a column the group lacks.
    /// </summary>
    private int KeptSlot(int rowGroup, int column)
    {
        RowGroupEntry[] groups = Footer.RowGroups;
        int[]? starts = Volatile.Read(ref _keptStarts);
        if (starts is null)
        {
            starts = new int[groups.Length + 1];
            for (int g = 0; g < groups.Length; g++)
            {
                starts[g + 1] = starts[g] + groups[g].ColumnCount;
            }

            int total = starts[^1];
            if (total is > 0 and <= MostKeptChunks)
            {
                // The arrays before the starts that publish them.
                Interlocked.CompareExchange(ref _kept, new ColumnChunkMetadata[total], null);
                Interlocked.CompareExchange(ref _keptBits, new uint[(total + 31) >> 5], null);
            }
            else
            {
                starts = [];
            }

            starts = Interlocked.CompareExchange(ref _keptStarts, starts, null) ?? starts;
        }

        return starts.Length == 0 || (uint)rowGroup >= (uint)groups.Length || (uint)column >= (uint)groups[rowGroup].ColumnCount
            ? -1
            : starts[rowGroup] + column;
    }
}
