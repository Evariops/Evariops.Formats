using System;
using System.Collections.Generic;
using Evariops.Formats.Parquet.Encryption;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A file's footer to write: what <see cref="ParquetFooter"/> reads back, given by a writer once its row groups are written.</summary>
public sealed class WrittenFooter
{
    /// <summary>The format version: 1, which every reader takes, or 2.</summary>
    public int Version { get; init; } = 1;

    /// <summary>The schema, depth first, its root first.</summary>
    public required SchemaElement[] Schema { get; init; }

    /// <summary>The row groups, in file order.</summary>
    public required IReadOnlyList<WrittenRowGroup> RowGroups { get; init; }

    /// <summary>The key-value pairs; a null value is left out of its pair.</summary>
    public IReadOnlyList<KeyValuePair<string, string?>> KeyValues { get; init; } = [];

    /// <summary>The name and version of the writer, or null.</summary>
    public string? CreatedBy { get; init; }

    /// <summary>The order each leaf's bounds are given in, in schema order; empty to give none.</summary>
    public ColumnOrderKind[] ColumnOrders { get; init; } = [];

    /// <summary>
    /// The encryption of a file whose footer stays in plaintext, with the metadata of the key that signs it; null for a file in
    /// plaintext, and for one whose footer is encrypted, which gives it ahead of the footer
    /// (<see cref="FileCrypto.WriteFileCryptoMetaData"/>).
    /// </summary>
    public FileCrypto? Algorithm { get; init; }

    /// <summary>Writes the <c>FileMetaData</c>.</summary>
    /// <exception cref="InvalidOperationException">An encrypted column would leave its statistics in plaintext, or a column order is none the standard names.</exception>
    public void Write(ref ThriftCompactWriter writer)
    {
        long rows = 0;
        foreach (WrittenRowGroup rowGroup in RowGroups)
        {
            rows += rowGroup.RowCount;
        }

        short saved = writer.BeginStruct();
        writer.WriteI32Field(Ids.FileMetaData.Version, Version);
        writer.WriteListField(Ids.FileMetaData.Schema, ThriftType.Struct, Schema.Length);
        foreach (SchemaElement element in Schema)
        {
            element.Write(ref writer);
        }

        writer.WriteI64Field(Ids.FileMetaData.NumRows, rows);
        writer.WriteListField(Ids.FileMetaData.RowGroups, ThriftType.Struct, RowGroups.Count);
        foreach (WrittenRowGroup rowGroup in RowGroups)
        {
            rowGroup.Write(ref writer, isFooterPlaintext: Algorithm is not null);
        }

        if (KeyValues.Count > 0)
        {
            writer.WriteListField(Ids.FileMetaData.KeyValueMetadata, ThriftType.Struct, KeyValues.Count);
            foreach ((string key, string? value) in KeyValues)
            {
                short pair = writer.BeginStruct();
                writer.WriteStringField(Ids.KeyValue.Key, key);
                if (value is not null)
                {
                    writer.WriteStringField(Ids.KeyValue.Value, value);
                }

                writer.EndStruct(pair);
            }
        }

        if (CreatedBy is not null)
        {
            writer.WriteStringField(Ids.FileMetaData.CreatedBy, CreatedBy);
        }

        WriteColumnOrders(ref writer);
        if (Algorithm is not null)
        {
            Algorithm.WriteAlgorithm(ref writer, Ids.FileMetaData.EncryptionAlgorithm);
            if (Algorithm.KeyMetadata.Length > 0)
            {
                writer.WriteBinaryField(Ids.FileMetaData.FooterSigningKeyMetadata, Algorithm.KeyMetadata);
            }
        }

        writer.EndStruct(saved);
    }

    private void WriteColumnOrders(ref ThriftCompactWriter writer)
    {
        if (ColumnOrders.Length == 0)
        {
            return;
        }

        writer.WriteListField(Ids.FileMetaData.ColumnOrders, ThriftType.Struct, ColumnOrders.Length);
        foreach (ColumnOrderKind kind in ColumnOrders)
        {
            if (kind is not (ColumnOrderKind.TypeDefined or ColumnOrderKind.Ieee754TotalOrder or ColumnOrderKind.Int96Timestamp))
            {
                throw new InvalidOperationException($"The standard has no column order {kind}.");
            }

            // A union of empty structs: the order is the member's id.
            short order = writer.BeginStruct();
            short member = writer.BeginStructField((short)kind);
            writer.EndStruct(member);
            writer.EndStruct(order);
        }
    }
}
