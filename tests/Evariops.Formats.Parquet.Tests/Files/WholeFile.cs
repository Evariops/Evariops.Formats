using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using ManagedCompressions.Lz4;
using ManagedCompressions.Zstd;

namespace Evariops.Formats.Parquet.Tests;

/// <summary>A leaf of the schema: its path, its type, and the most its levels reach.</summary>
internal sealed record Leaf(string[] Path, PhysicalType Type, int TypeLength, int MaxDefinition, int MaxRepetition)
{
    internal string Name => string.Join('.', Path);

    /// <summary>The bytes of a value, or 0 for a byte array's, each of its own length, and a boolean's, a bit.</summary>
    internal int Width => Type switch
    {
        PhysicalType.Int32 or PhysicalType.Float => 4,
        PhysicalType.Int64 or PhysicalType.Double => 8,
        PhysicalType.Int96 => 12,
        PhysicalType.FixedLenByteArray => TypeLength,
        _ => 0,
    };
}

/// <summary>A page where it lies: its header, its body still compressed, and its place in the file.</summary>
internal readonly record struct Page(PageHeader Header, ReadOnlyMemory<byte> Body, long Offset, int Size);

/// <summary>A column's entries: per entry its levels, and its value, null where its definition level says it has none.</summary>
internal sealed class ColumnEntries
{
    internal List<byte> Definition { get; } = [];

    internal List<byte> Repetition { get; } = [];

    /// <summary>Little-endian as PLAIN stores them, a byte array's without its length, a boolean as a byte.</summary>
    internal List<byte[]?> Values { get; } = [];

    /// <summary>The entries of each page, in order.</summary>
    internal List<int> Pages { get; } = [];
}

/// <summary>
/// A file held whole in memory and read through the library's public API alone: the footer, each chunk's pages, and a
/// column's values out of any encoding, any codec and either page version. Slow and plain on purpose: it is what the
/// reference files are held to, and the shortest path through the library.
/// </summary>
internal sealed class WholeFile
{
    private readonly byte[] _bytes;
    private readonly FileKeys? _keys;

    private WholeFile(byte[] bytes, ParquetFooter footer, FileKeys? keys)
    {
        _bytes = bytes;
        _keys = keys;
        Footer = footer;
        List<Leaf> leaves = [];
        int at = 1;
        for (int child = 0; child < footer.Schema[0].ChildCount; child++)
        {
            Descend(footer.Schema, ref at, [], 0, 0, leaves);
        }

        Leaves = [.. leaves];
    }

    internal ParquetFooter Footer { get; }

    internal Leaf[] Leaves { get; }

    internal ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Reads a file in plaintext, or one whose footer and modules <paramref name="keys"/> decrypt.</summary>
    internal static WholeFile Open(byte[] bytes, FileKeys? keys = null)
    {
        if (bytes.Length < 12)
        {
            throw new ParquetFormatException("The file is shorter than its magics and its footer's length.");
        }

        ReadOnlySpan<byte> magic = bytes.AsSpan(bytes.Length - 4);
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));
        if (length < 0 || length > bytes.Length - 12)
        {
            throw new ParquetFormatException("The footer's length passes the file.");
        }

        ReadOnlyMemory<byte> footer = bytes.AsMemory(bytes.Length - 8 - length, length);
        if (magic.SequenceEqual("PARE"u8))
        {
            return new WholeFile(bytes, keys!.OpenEncryptedFooter(footer), keys);
        }

        if (!magic.SequenceEqual("PAR1"u8))
        {
            throw new ParquetFormatException("The file does not end in its magic.");
        }

        ParquetFooter read = ParquetFooter.Read(footer);
        if (keys is not null && read.Algorithm is { } algorithm)
        {
            keys.Take(algorithm);
            read.Decryptor = keys;
        }

        return new WholeFile(bytes, read, keys);
    }

    private static void Descend(SchemaElement[] schema, ref int at, string[] path, int definition, int repetition, List<Leaf> leaves)
    {
        if (at >= schema.Length || path.Length > 100)
        {
            throw new ParquetFormatException("The schema's children pass its elements.");
        }

        SchemaElement element = schema[at++];
        string[] own = [.. path, element.Name];
        definition += element.HasRepetition && element.Repetition != FieldRepetition.Required ? 1 : 0;
        repetition += element.HasRepetition && element.Repetition == FieldRepetition.Repeated ? 1 : 0;
        if (element.HasType)
        {
            leaves.Add(new Leaf(own, element.Type, element.TypeLength, definition, repetition));
            return;
        }

        for (int child = 0; child < element.ChildCount; child++)
        {
            Descend(schema, ref at, own, definition, repetition, leaves);
        }
    }

    internal int Ordinal(string name) => Array.FindIndex(Leaves, leaf => leaf.Name == name);

    /// <summary>The pages of a chunk, its dictionary's first, until its values are all told.</summary>
    internal IEnumerable<Page> Pages(int group, int column)
    {
        ColumnChunkMetadata chunk = Footer.Chunk(group, column);
        PageModules? modules = chunk.IsEncrypted ? _keys!.Modules(Footer, group, column, chunk) : null;
        long at = chunk.Start;

        // Old writers leave the dictionary page's header out of the chunk's size, as nation.dict-malformed.parquet has it:
        // readers allow for one past the end.
        long end = Math.Min(at + chunk.TotalCompressedSize + 100, _bytes.Length);
        long values = 0;
        while (values < chunk.ValueCount)
        {
            if (at < 4 || at >= end)
            {
                throw new ParquetFormatException("The chunk's pages pass its bytes.");
            }

            Page page = PageAt(modules, at, (int)(end - at));
            yield return page;
            at += page.Size;
            values += page.Header.IsDataPage ? page.Header.ValueCount : 0;
        }
    }

    private Page PageAt(PageModules? modules, long at, int room)
    {
        ReadOnlyMemory<byte> rest = _bytes.AsMemory((int)at, room);
        if (modules is not null)
        {
            (PageHeader sealedHeader, byte[] plain, int size) = modules.Next(rest.Span);
            return new Page(sealedHeader, plain, at, size);
        }

        PageHeader header = PageHeader.Read(rest.Span);
        if (header.CompressedPageSize > room - header.HeaderLength)
        {
            throw new ParquetFormatException("A page passes its chunk.");
        }

        return new Page(header, rest.Slice(header.HeaderLength, header.CompressedPageSize), at, header.HeaderLength + header.CompressedPageSize);
    }

    /// <summary>Every row group's entries of column <paramref name="column"/>.</summary>
    internal ColumnEntries Column(int column)
    {
        ColumnEntries entries = new();
        for (int group = 0; group < Footer.RowGroups.Length; group++)
        {
            Read(group, column, entries);
        }

        return entries;
    }

    /// <summary>Adds the entries of one chunk to <paramref name="entries"/>.</summary>
    internal void Read(int group, int column, ColumnEntries entries)
    {
        Leaf leaf = Leaves[column];
        ColumnChunkMetadata chunk = Footer.Chunk(group, column);
        byte[][] dictionary = [];
        foreach (Page page in Pages(group, column))
        {
            PageHeader header = page.Header;
            if (header.Type == PageType.DictionaryPage)
            {
                dictionary = Plain(leaf, Decompress(chunk.Codec, page.Body.Span, header.UncompressedPageSize), header.ValueCount);
                continue;
            }

            if (!header.IsDataPage)
            {
                continue;
            }

            int count = header.ValueCount;
            if (count > MostValues)
            {
                throw new ParquetFormatException($"A page declares {count} values, past what these tests read.");
            }

            byte[] repetition = new byte[count];
            byte[] definition = new byte[count];
            byte[] values;
            if (header.Type == PageType.DataPageV2)
            {
                // The levels first, never compressed, their lengths in the header.
                ReadOnlySpan<byte> body = page.Body.Span;
                int levels = checked(header.RepetitionLevelsLength + header.DefinitionLevelsLength);
                if (levels > body.Length || levels > header.UncompressedPageSize)
                {
                    throw new ParquetFormatException("A page's levels pass its bytes.");
                }

                Levels(body[..header.RepetitionLevelsLength], leaf.MaxRepetition, repetition);
                Levels(body[header.RepetitionLevelsLength..levels], leaf.MaxDefinition, definition);
                ReadOnlySpan<byte> rest = body[levels..];
                int size = header.UncompressedPageSize - levels;
                values = header.IsCompressed && !rest.IsEmpty ? Decompress(chunk.Codec, rest, size) : rest.ToArray();
            }
            else
            {
                ReadOnlySpan<byte> body = Decompress(chunk.Codec, page.Body.Span, header.UncompressedPageSize);
                body = body[LevelsV1(body, leaf.MaxRepetition, header.RepetitionLevelEncoding, repetition)..];
                body = body[LevelsV1(body, leaf.MaxDefinition, header.DefinitionLevelEncoding, definition)..];
                values = body.ToArray();
            }

            int present = definition.Count(level => level == leaf.MaxDefinition);
            byte[][] decoded = Values(leaf, header.Encoding, values, present, dictionary);
            int next = 0;
            entries.Repetition.AddRange(repetition);
            entries.Definition.AddRange(definition);
            entries.Values.AddRange(definition.Select(level => level == leaf.MaxDefinition ? decoded[next++] : null));
            entries.Pages.Add(count);
        }
    }

    /// <summary>More values than any page of the reference files holds: a hostile count past it is refused before it sizes anything.</summary>
    private const int MostValues = 1 << 20;

    private const int MostBytes = 1 << 26;

    private static void Levels(ReadOnlySpan<byte> runs, int max, Span<byte> into)
    {
        if (max > 0)
        {
            new RleHybridDecoder(Width(max)).Read(runs, into);
            Check(max, into);
        }
    }

    private static int LevelsV1(ReadOnlySpan<byte> body, int max, ParquetEncoding encoding, Span<byte> into)
    {
        if (max == 0)
        {
            return 0;
        }

        if (encoding == ParquetEncoding.BitPacked)
        {
            LegacyBitPacked.ReadLevels(body, Width(max), into);
            Check(max, into);
            return LegacyBitPacked.Bytes(into.Length, Width(max));
        }

        int length = body.Length < 4 ? -1 : BinaryPrimitives.ReadInt32LittleEndian(body);
        if (length < 0 || length > body.Length - 4)
        {
            throw new ParquetFormatException("A page's levels pass its bytes.");
        }

        Levels(body.Slice(4, length), max, into);
        return 4 + length;
    }

    private static void Check(int max, ReadOnlySpan<byte> levels)
    {
        if (levels.ContainsAnyInRange((byte)(max + 1), byte.MaxValue))
        {
            throw new ParquetFormatException("A level passes its column's most.");
        }
    }

    private static int Width(int max) => 32 - BitOperations.LeadingZeroCount((uint)max);

    internal static byte[] Decompress(CompressionCodec codec, ReadOnlySpan<byte> source, int length)
    {
        if (length is < 0 or > MostBytes)
        {
            throw new ParquetFormatException($"A page decompresses to {length} bytes, past what these tests read.");
        }

        byte[] into = new byte[length];
        switch (codec)
        {
            case CompressionCodec.Uncompressed:
                return source.Length == length ? source.ToArray() : throw new ParquetFormatException("An uncompressed page's sizes differ.");
            case CompressionCodec.Snappy:
                Snappy.Decompress(source, into);
                return into;
            case CompressionCodec.Gzip:
                Gzip.Decompress(source, into, new uint[Inflate.TableEntries]);
                return into;
            case CompressionCodec.Zstd:
                return new ZstdDecompressor().Decompress(source, into, out _, out int zstd) == OperationStatus.Done && zstd == length
                    ? into : throw new ParquetFormatException("A ZSTD page is corrupt.");
            case CompressionCodec.Lz4Raw:
                return Lz4Block.TryDecompress(source, into, out int lz4) && lz4 == length ? into : throw new ParquetFormatException("An LZ4 page is corrupt.");
            case CompressionCodec.Brotli:
                return BrotliDecoder.TryDecompress(source, into, out int brotli) && brotli == length ? into : throw new ParquetFormatException("A Brotli page is corrupt.");
            default:
                throw new ParquetUnsupportedException(codec.ToString(), ParquetComponentKind.Codec);
        }
    }

    private static byte[][] Values(Leaf leaf, ParquetEncoding encoding, byte[] data, int count, byte[][] dictionary)
    {
        switch (encoding)
        {
            case ParquetEncoding.Plain:
                return Plain(leaf, data, count);
            case ParquetEncoding.PlainDictionary or ParquetEncoding.RleDictionary:
                if (count == 0)
                {
                    return [];
                }

                uint[] codes = new uint[count];
                new RleHybridDecoder(data.Length == 0 ? throw new ParquetFormatException("A page has no bit width.") : data[0]).Read(data.AsSpan(1), codes);
                return [.. codes.Select(code => code < (uint)dictionary.Length ? dictionary[code] : throw new ParquetFormatException("A code passes its dictionary."))];
            case ParquetEncoding.Rle when leaf.Type == PhysicalType.Boolean:
                byte[] booleans = new byte[count];
                LevelsV1(data, 1, ParquetEncoding.Rle, booleans);
                return [.. booleans.Select(b => new[] { b })];
            case ParquetEncoding.DeltaBinaryPacked when leaf.Type == PhysicalType.Int32:
                int[] ints = new int[count];
                DeltaBinaryPacked.Decode32(data, ints);
                return [.. ints.Select(BitConverter.GetBytes)];
            case ParquetEncoding.DeltaBinaryPacked when leaf.Type == PhysicalType.Int64:
                long[] longs = new long[count];
                DeltaBinaryPacked.Decode64(data, longs);
                return [.. longs.Select(BitConverter.GetBytes)];
            case ParquetEncoding.DeltaLengthByteArray:
                int[] lengths = new int[count];
                int start = DeltaByteArrays.DecodeLengths(data, lengths);
                return Cut(data.AsSpan(start), lengths);
            case ParquetEncoding.DeltaByteArray:
                int[] prefixes = new int[count];
                int[] suffixes = new int[count];
                long total = DeltaByteArrays.DecodePrefixes(data, prefixes, suffixes, out int suffixStart);
                if (total > MostBytes)
                {
                    throw new ParquetFormatException("A page's values pass what these tests read.");
                }

                byte[] heap = new byte[total + DeltaByteArrays.RebuildSlack];
                int[] rebuilt = new int[count];
                DeltaByteArrays.Rebuild(data.AsSpan(suffixStart), prefixes, suffixes, heap, rebuilt);
                return Cut(heap, rebuilt);
            case ParquetEncoding.ByteStreamSplit when leaf.Width > 0:
                byte[] gathered = new byte[data.Length];
                ByteStreamSplit.Decode(data, leaf.Width, gathered);
                return Plain(leaf, gathered, count);
            case ParquetEncoding.Alp when leaf.Type == PhysicalType.Float:
                float[] singles = new float[count];
                Alp.Decode(data, singles, new uint[Alp.VectorSize(data)]);
                return [.. singles.Select(BitConverter.GetBytes)];
            case ParquetEncoding.Alp when leaf.Type == PhysicalType.Double:
                double[] doubles = new double[count];
                Alp.Decode(data, doubles, new ulong[Alp.VectorSize(data)]);
                return [.. doubles.Select(BitConverter.GetBytes)];
            default:
                throw new ParquetUnsupportedException(encoding.ToString(), ParquetComponentKind.Encoding);
        }
    }

    private static byte[][] Plain(Leaf leaf, ReadOnlySpan<byte> data, int count)
    {
        if (count is < 0 or > MostValues)
        {
            throw new ParquetFormatException($"A page declares {count} values.");
        }

        byte[][] values = new byte[count][];
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            int length = leaf.Width;
            if (leaf.Type == PhysicalType.Boolean)
            {
                values[i] = i >> 3 < data.Length ? [(byte)((data[i >> 3] >> (i & 7)) & 1)] : throw new ParquetFormatException("A page ends before its values.");
                continue;
            }

            if (leaf.Type == PhysicalType.ByteArray)
            {
                length = data.Length - at < 4 ? -1 : BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
                at += 4;
            }

            if (length < 0 || length > data.Length - at)
            {
                throw new ParquetFormatException("A page ends before its values.");
            }

            values[i] = data.Slice(at, length).ToArray();
            at += length;
        }

        return values;
    }

    private static byte[][] Cut(ReadOnlySpan<byte> bytes, int[] lengths)
    {
        byte[][] values = new byte[lengths.Length][];
        for (int i = 0; i < lengths.Length; i++)
        {
            values[i] = bytes[..lengths[i]].ToArray();
            bytes = bytes[lengths[i]..];
        }

        return values;
    }

    /// <summary>A value as the reference files' expected values write it: a number in decimal, a byte array as UTF-8; empty for null.</summary>
    internal static string Text(PhysicalType type, byte[]? value) => value is null ? "" : type switch
    {
        PhysicalType.Boolean => value[0] == 0 ? "false" : "true",
        PhysicalType.Int32 => BitConverter.ToInt32(value).ToString(CultureInfo.InvariantCulture),
        PhysicalType.Int64 => BitConverter.ToInt64(value).ToString(CultureInfo.InvariantCulture),
        PhysicalType.Float => BitConverter.ToSingle(value).ToString(CultureInfo.InvariantCulture),
        PhysicalType.Double => BitConverter.ToDouble(value).ToString(CultureInfo.InvariantCulture),
        PhysicalType.ByteArray => Encoding.UTF8.GetString(value),
        _ => Convert.ToHexString(value),
    };
}
