using System;
using System.Text;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A row group's sorting column: its leaf's ordinal, and the order its rows hold it in.</summary>
public readonly record struct SortingColumn(int Column, bool Descending, bool NullsFirst)
{
    internal static SortingColumn Read(ref ThriftCompactReader reader)
    {
        const uint Required = (1u << Ids.SortingColumn.ColumnIdx) | (1u << Ids.SortingColumn.Descending) | (1u << Ids.SortingColumn.NullsFirst);
        int column = -1;
        bool descending = false;
        bool nullsFirst = false;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.SortingColumn.ColumnIdx:
                    column = reader.ReadI32(type);
                    break;
                case Ids.SortingColumn.Descending:
                    descending = ThriftCompactReader.BooleanField(type);
                    break;
                case Ids.SortingColumn.NullsFirst:
                    nullsFirst = ThriftCompactReader.BooleanField(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A sorting column lacks its column, its order or its nulls' place.");
        return new SortingColumn(column, descending, nullsFirst);
    }

    internal void Write(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        writer.WriteI32Field(Ids.SortingColumn.ColumnIdx, Column);
        writer.WriteBooleanField(Ids.SortingColumn.Descending, Descending);
        writer.WriteBooleanField(Ids.SortingColumn.NullsFirst, NullsFirst);
        writer.EndStruct(saved);
    }
}

/// <summary>Where a row group lies in the footer, and the counts the plan needs before its columns.</summary>
public struct RowGroupEntry
{
    /// <summary>The position of the <c>columns</c> list's header in the footer.</summary>
    public int ColumnsStart;

    /// <summary>The column chunks.</summary>
    public int ColumnCount;

    /// <summary>The rows.</summary>
    public long RowCount;

    /// <summary>The first row of the row group in the file.</summary>
    public long FirstRow;

    /// <summary>The bytes of every chunk once decompressed.</summary>
    public long TotalByteSize;

    /// <summary>The compressed bytes of every chunk, or -1 when the footer does not say.</summary>
    public long TotalCompressedSize;

    /// <summary>The row group's ordinal, or -1.</summary>
    public int Ordinal;

    /// <summary>The list of sorting columns, or an absent range.</summary>
    public ByteRange SortingColumns;
}

/// <summary>
/// A file's <c>FileMetaData</c>, indexed rather than materialized: one pass reads the version, the
/// schema, the row counts and where each row group lies. A row group's column chunks are read through
/// a <see cref="ChunkDirectory"/>, which indexes them the first time a plan needs them.
/// </summary>
/// <remarks>
/// What reading it allocates is proportional to the schema and the row groups, never to their product.
/// The footer's bytes are kept, since every range this type hands out points into them. Nothing of it
/// changes once read: any number of threads, and of files of the same footer, share one.
/// </remarks>
public sealed class ParquetFooter
{
    private ParquetFooter(ReadOnlyMemory<byte> bytes)
    {
        Memory = bytes;
    }

    /// <summary>The footer's bytes, which every <see cref="ByteRange"/> of this footer points into.</summary>
    public ReadOnlySpan<byte> Bytes => Memory.Span;

    internal ReadOnlyMemory<byte> Memory { get; }

    /// <summary>The format version: 1 or 2.</summary>
    public int Version { get; private init; }

    /// <summary>The schema, depth first, its root first.</summary>
    public SchemaElement[] Schema { get; private init; } = [];

    /// <summary>The file's rows: the sum of its row groups', whatever the footer's own count says.</summary>
    public long RowCount { get; private init; }

    /// <summary>The row groups, in file order.</summary>
    public RowGroupEntry[] RowGroups { get; private init; } = [];

    /// <summary>The key-value pairs, a key's range and its value's range (absent for a key without a value).</summary>
    public (ByteRange Key, ByteRange Value)[] KeyValues { get; private init; } = [];

    /// <summary>The name and version of the writer, or an absent range.</summary>
    public ByteRange CreatedBy { get; private init; } = ByteRange.None;

    /// <summary>The order of each leaf, in schema order; empty when the footer carries none.</summary>
    public ColumnOrderKind[] ColumnOrders { get; private init; } = [];

    /// <summary>Whether the footer declares an encryption algorithm, a plaintext footer of an encrypted file.</summary>
    public bool IsEncrypted => Algorithm is not null;

    /// <summary>A plaintext footer's encryption algorithm, with the metadata of its signing key; null for a file in plaintext, or one whose footer is encrypted.</summary>
    public Encryption.FileCrypto? Algorithm { get; private init; }

    /// <summary>The bytes the <c>FileMetaData</c> takes, past which a plaintext footer holds its signature.</summary>
    public int StructLength { get; private init; }

    /// <summary>Reads a <c>FileMetaData</c>.</summary>
    /// <exception cref="ParquetFormatException">The footer is cut short, or lacks a field the standard requires.</exception>
    public static ParquetFooter Read(ReadOnlyMemory<byte> bytes)
    {
        const uint Required = (1u << Ids.FileMetaData.Version) | (1u << Ids.FileMetaData.Schema) | (1u << Ids.FileMetaData.NumRows) | (1u << Ids.FileMetaData.RowGroups);
        ThriftCompactReader reader = new(bytes.Span);
        uint read = 0;
        int version = 0;
        SchemaElement[] schema = [];
        RowGroupEntry[] rowGroups = [];
        (ByteRange, ByteRange)[] keyValues = [];
        ColumnOrderKind[] orders = [];
        ByteRange createdBy = ByteRange.None;
        Encryption.FileCrypto? algorithm = null;
        byte[] signingKey = [];
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.FileMetaData.Version:
                    version = reader.ReadI32(type);
                    break;
                case Ids.FileMetaData.Schema:
                    schema = ReadSchema(ref reader, type);
                    break;
                case Ids.FileMetaData.NumRows:
                    reader.ReadI64(type);
                    break;
                case Ids.FileMetaData.RowGroups:
                    rowGroups = ReadRowGroups(ref reader, type);
                    break;
                case Ids.FileMetaData.KeyValueMetadata when type == ThriftType.List:
                    keyValues = ReadKeyValues(ref reader, type);
                    break;
                case Ids.FileMetaData.CreatedBy when type == ThriftType.Binary:
                    createdBy = reader.ReadBinaryRange(type);
                    break;
                case Ids.FileMetaData.ColumnOrders when type == ThriftType.List:
                    orders = ReadColumnOrders(ref reader, type);
                    break;
                case Ids.FileMetaData.EncryptionAlgorithm:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    algorithm = Encryption.FileCrypto.ReadAlgorithm(ref reader);
                    break;
                case Ids.FileMetaData.FooterSigningKeyMetadata:
                    signingKey = reader.ReadBinary(type).ToArray();
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "The footer lacks its version, schema, row count or row groups.");
        if (version is not (1 or 2))
        {
            ParquetThrow.Unsupported(version.ToString(System.Globalization.CultureInfo.InvariantCulture), ParquetComponentKind.Version,
                "The standard reserves every version but 1 and 2, which are read alike.");
        }

        return new ParquetFooter(bytes)
        {
            Version = version,
            Schema = schema,
            RowCount = PlaceRows(rowGroups),
            RowGroups = rowGroups,
            KeyValues = keyValues,
            CreatedBy = createdBy,
            ColumnOrders = orders,
            Algorithm = algorithm?.Of(signingKey),
            StructLength = reader.Position,
        };
    }

    /// <summary>
    /// Gives each row group its first row, after those of the groups before it; the rows of all. The rows of a file are its row
    /// groups': some writers left the file's own count at 0, and no read depends on it.
    /// </summary>
    private static long PlaceRows(RowGroupEntry[] rowGroups)
    {
        long rows = 0;
        for (int i = 0; i < rowGroups.Length; i++)
        {
            if (rowGroups[i].RowCount < 0 || rowGroups[i].RowCount > long.MaxValue - rows)
            {
                ParquetThrow.Format($"Row group {i} declares {rowGroups[i].RowCount} rows, after {rows} in the groups before it.");
            }

            rowGroups[i].FirstRow = rows;
            rows += rowGroups[i].RowCount;
        }

        return rows;
    }

    /// <summary>The value of the key-value pair named <paramref name="key"/>, or null.</summary>
    public string? Value(string key)
    {
        ReadOnlySpan<byte> bytes = Bytes;
        foreach ((ByteRange name, ByteRange value) in KeyValues)
        {
            if (value.IsPresent && Encoding.UTF8.GetString(name.Of(bytes)) == key)
            {
                return Encoding.UTF8.GetString(value.Of(bytes));
            }
        }

        return null;
    }

    /// <summary>
    /// The sorting columns row group <paramref name="rowGroup"/> declares, the first of most
    /// precedence; empty when it declares none.
    /// </summary>
    /// <exception cref="ParquetFormatException">A sorting column lacks one of its three fields.</exception>
    public SortingColumn[] SortingColumns(int rowGroup)
    {
        ByteRange range = RowGroups[rowGroup].SortingColumns;
        if (!range.IsPresent)
        {
            return [];
        }

        // A column's three fields are required: a header and a varint's first byte, two headers, the stop.
        ThriftCompactReader reader = new(range.Of(Bytes));
        SortingColumn[] columns = new SortingColumn[reader.ReadListHeader(ThriftType.List, ThriftType.Struct, leastBytes: 5)];
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i] = SortingColumn.Read(ref reader);
        }

        return columns;
    }

    /// <summary>The ordinal of row group <paramref name="rowGroup"/> in its modules' AAD: its own where the footer gives it.</summary>
    public int Ordinal(int rowGroup) => RowGroups[rowGroup].Ordinal >= 0 ? RowGroups[rowGroup].Ordinal : rowGroup;

    private static SchemaElement[] ReadSchema(ref ThriftCompactReader reader, ThriftType type)
    {
        // An element's name is required: its field's header, its length and the struct's stop.
        SchemaElement[] schema = new SchemaElement[reader.ReadListHeader(type, ThriftType.Struct, leastBytes: 3)];
        if (schema.Length == 0)
        {
            ParquetThrow.Format("The schema has no root.");
        }

        for (int i = 0; i < schema.Length; i++)
        {
            schema[i] = SchemaElement.Read(ref reader);
        }

        return schema;
    }

    private static RowGroupEntry[] ReadRowGroups(ref ThriftCompactReader reader, ThriftType type)
    {
        // A group's columns, size and row count are required: three headers, a list's and two
        // varints' first bytes, and the stop.
        RowGroupEntry[] groups = new RowGroupEntry[reader.ReadListHeader(type, ThriftType.Struct, leastBytes: 7)];
        for (int i = 0; i < groups.Length; i++)
        {
            ReadRowGroup(ref reader, ref groups[i]);
        }

        return groups;
    }

    private static void ReadRowGroup(ref ThriftCompactReader reader, ref RowGroupEntry entry)
    {
        const uint Required = (1u << Ids.RowGroup.Columns) | (1u << Ids.RowGroup.TotalByteSize) | (1u << Ids.RowGroup.NumRows);
        entry.ColumnsStart = -1;
        entry.TotalCompressedSize = -1;
        entry.Ordinal = -1;
        entry.SortingColumns = ByteRange.None;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.RowGroup.Columns:
                    entry.ColumnsStart = reader.Position;
                    entry.ColumnCount = reader.ReadListHeader(type, ThriftType.Struct);
                    for (int c = 0; c < entry.ColumnCount; c++)
                    {
                        reader.Skip(ThriftType.Struct);
                    }

                    break;
                case Ids.RowGroup.TotalByteSize:
                    entry.TotalByteSize = reader.ReadI64(type);
                    break;
                case Ids.RowGroup.NumRows:
                    entry.RowCount = reader.ReadI64(type);
                    break;
                case Ids.RowGroup.SortingColumns when type == ThriftType.List:
                    entry.SortingColumns = reader.SkipRange(type);
                    break;
                case Ids.RowGroup.TotalCompressedSize when type == ThriftType.I64:
                    entry.TotalCompressedSize = reader.ReadI64();
                    break;
                case Ids.RowGroup.Ordinal when type == ThriftType.I16:
                    entry.Ordinal = reader.ReadI16();
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A row group lacks its columns, its size or its row count.");
    }

    private static (ByteRange, ByteRange)[] ReadKeyValues(ref ThriftCompactReader reader, ThriftType list)
    {
        // A pair's key is required: its field's header, its length and the struct's stop.
        (ByteRange, ByteRange)[] pairs = new (ByteRange, ByteRange)[reader.ReadListHeader(list, ThriftType.Struct, leastBytes: 3)];
        for (int i = 0; i < pairs.Length; i++)
        {
            ByteRange key = ByteRange.None, value = ByteRange.None;
            short saved = reader.EnterStruct();
            while (reader.ReadFieldHeader(out ThriftType type, out short id))
            {
                switch (id)
                {
                    case Ids.KeyValue.Key:
                        key = reader.ReadBinaryRange(type);
                        break;
                    case Ids.KeyValue.Value when type == ThriftType.Binary:
                        value = reader.ReadBinaryRange(type);
                        break;
                    default:
                        reader.Skip(type);
                        break;
                }
            }

            reader.ExitStruct(saved);
            if (!key.IsPresent)
            {
                ParquetThrow.Format("A key-value pair has no key.");
            }

            pairs[i] = (key, value);
        }

        return pairs;
    }

    private static ColumnOrderKind[] ReadColumnOrders(ref ThriftCompactReader reader, ThriftType list)
    {
        ColumnOrderKind[] orders = new ColumnOrderKind[reader.ReadListHeader(list, ThriftType.Struct)];
        for (int i = 0; i < orders.Length; i++)
        {
            ColumnOrderKind order = ColumnOrderKind.Unrecognized;
            short saved = reader.EnterStruct();
            while (reader.ReadFieldHeader(out ThriftType type, out short id))
            {
                if (id is >= 1 and <= 3 && type == ThriftType.Struct)
                {
                    order = (ColumnOrderKind)id;
                }

                reader.Skip(type);
            }

            reader.ExitStruct(saved);
            orders[i] = order;
        }

        return orders;
    }
}
