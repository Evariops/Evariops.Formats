using System;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A page's header, <c>PageHeader</c> and the header of its kind flattened into one value: what a
/// page reader needs, decoded from the Thrift bytes that precede the page.
/// </summary>
/// <remarks>
/// Encodings are kept as the numbers the file wrote: a number this build does not know is refused by
/// the decode that needs it, not by the header. Page statistics are not decoded; their place in the
/// header is kept for a reader that wants them. A v2 page's levels are held to its size here, so that
/// what follows cuts them without a check.
/// </remarks>
public struct PageHeader
{
    /// <summary>What the page is.</summary>
    public PageType Type;

    /// <summary>The bytes of the page once decompressed.</summary>
    public int UncompressedPageSize;

    /// <summary>The bytes of the page past its header, as they lie in the file.</summary>
    public int CompressedPageSize;

    /// <summary>Whether the page carries a checksum.</summary>
    public bool HasCrc;

    /// <summary>The CRC-32 of the page's bytes, where <see cref="HasCrc"/>.</summary>
    public int Crc;

    /// <summary>The values of a data page, v1 or v2, nulls included; the entries of a dictionary page.</summary>
    public int ValueCount;

    /// <summary>The encoding of a data page's values, or of a dictionary page's entries.</summary>
    public ParquetEncoding Encoding;

    /// <summary>A v1 data page's definition levels' encoding.</summary>
    public ParquetEncoding DefinitionLevelEncoding;

    /// <summary>A v1 data page's repetition levels' encoding.</summary>
    public ParquetEncoding RepetitionLevelEncoding;

    /// <summary>A v2 data page's nulls.</summary>
    public int NullCount;

    /// <summary>A v2 data page's rows.</summary>
    public int RowCount;

    /// <summary>A v2 data page's definition levels, in bytes, before its values.</summary>
    public int DefinitionLevelsLength;

    /// <summary>A v2 data page's repetition levels, in bytes, first in the page.</summary>
    public int RepetitionLevelsLength;

    /// <summary>Whether a v2 data page's values are compressed; true unless the header says otherwise.</summary>
    public bool IsCompressed;

    /// <summary>Whether a dictionary page's entries ascend.</summary>
    public bool IsSorted;

    /// <summary>The page's <c>Statistics</c>, a range of the header's bytes.</summary>
    public ByteRange Statistics;

    /// <summary>The header's own length, in bytes: where the page's data starts after it.</summary>
    public int HeaderLength;

    /// <summary>Whether this is a data page, of either version.</summary>
    public readonly bool IsDataPage => Type is PageType.DataPage or PageType.DataPageV2;

    /// <summary>The bytes of a v2 data page's levels, both kinds: where its values start.</summary>
    public readonly int LevelsLength => RepetitionLevelsLength + DefinitionLevelsLength;

    private const uint Required = (1u << Ids.PageHeader.Type) | (1u << Ids.PageHeader.UncompressedPageSize) | (1u << Ids.PageHeader.CompressedPageSize);

    /// <summary>The structs of a kind's own fields, one a kind: they fill the same fields here.</summary>
    private const uint Kinds = (1u << Ids.PageHeader.DataPageHeader) | (1u << Ids.PageHeader.DictionaryPageHeader) | (1u << Ids.PageHeader.DataPageHeaderV2);

    /// <summary>Reads a page header from the start of <paramref name="bytes"/>.</summary>
    /// <exception cref="ParquetFormatException">The header is cut short, lacks a field the standard requires, or declares what no page holds.</exception>
    public static PageHeader Read(ReadOnlySpan<byte> bytes)
    {
        ThriftCompactReader reader = new(bytes);
        PageHeader header = default;
        header.Statistics = ByteRange.None;
        header.IsCompressed = true;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.PageHeader.Type:
                    header.Type = (PageType)reader.ReadI32(type);
                    break;
                case Ids.PageHeader.UncompressedPageSize:
                    header.UncompressedPageSize = reader.ReadI32(type);
                    break;
                case Ids.PageHeader.CompressedPageSize:
                    header.CompressedPageSize = reader.ReadI32(type);
                    break;
                case Ids.PageHeader.Crc when type == ThriftType.I32:
                    header.Crc = reader.ReadI32();
                    header.HasCrc = true;
                    break;
                case Ids.PageHeader.DataPageHeader:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadDataPageHeader(ref reader, ref header);
                    break;
                case Ids.PageHeader.DictionaryPageHeader:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadDictionaryPageHeader(ref reader, ref header);
                    break;
                case Ids.PageHeader.DataPageHeaderV2:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    ReadDataPageHeaderV2(ref reader, ref header);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, Required, "A page header lacks its type or one of its sizes.");
        if (header.UncompressedPageSize < 0 || header.CompressedPageSize < 0)
        {
            ParquetThrow.Format("A page header declares a negative size.");
        }

        RequireOwnKind(header.Type, read & Kinds);
        if (header.Type == PageType.DataPageV2 && Math.Min(header.CompressedPageSize, header.UncompressedPageSize) - (long)header.RepetitionLevelsLength < header.DefinitionLevelsLength)
        {
            ParquetThrow.Format($"A v2 data page declares {header.RepetitionLevelsLength} and {header.DefinitionLevelsLength} bytes of levels, past its own size.");
        }

        header.HeaderLength = reader.Position;
        return header;
    }

    /// <summary>
    /// Holds a page to the struct of its kind, and to no other's: wherever it lies from the type, which Thrift lets a writer put
    /// after it. A page of a kind this build does not know needs none.
    /// </summary>
    private static void RequireOwnKind(PageType type, uint kinds)
    {
        uint own = type switch
        {
            PageType.DataPage => 1u << Ids.PageHeader.DataPageHeader,
            PageType.DictionaryPage => 1u << Ids.PageHeader.DictionaryPageHeader,
            PageType.DataPageV2 => 1u << Ids.PageHeader.DataPageHeaderV2,
            _ => kinds,
        };
        if (kinds != own)
        {
            ParquetThrow.Format((kinds & own) == 0
                ? $"A {type} page lacks the header of its kind."
                : $"A {type} page carries the header of another kind beside its own.");
        }
    }

    private static void ReadDataPageHeader(ref ThriftCompactReader reader, ref PageHeader header)
    {
        const uint RequiredHere = (1u << Ids.DataPageHeader.NumValues) | (1u << Ids.DataPageHeader.Encoding)
            | (1u << Ids.DataPageHeader.DefinitionLevelEncoding) | (1u << Ids.DataPageHeader.RepetitionLevelEncoding);
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.DataPageHeader.NumValues:
                    header.ValueCount = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeader.Encoding:
                    header.Encoding = (ParquetEncoding)reader.ReadI32(type);
                    break;
                case Ids.DataPageHeader.DefinitionLevelEncoding:
                    header.DefinitionLevelEncoding = (ParquetEncoding)reader.ReadI32(type);
                    break;
                case Ids.DataPageHeader.RepetitionLevelEncoding:
                    header.RepetitionLevelEncoding = (ParquetEncoding)reader.ReadI32(type);
                    break;
                case Ids.DataPageHeader.Statistics when type == ThriftType.Struct:
                    header.Statistics = reader.SkipRange(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, RequiredHere, "A data page header lacks one of its required fields.");
        if (header.ValueCount < 0)
        {
            ParquetThrow.Format("A data page declares a negative value count.");
        }
    }

    private static void ReadDictionaryPageHeader(ref ThriftCompactReader reader, ref PageHeader header)
    {
        const uint RequiredHere = (1u << Ids.DictionaryPageHeader.NumValues) | (1u << Ids.DictionaryPageHeader.Encoding);
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.DictionaryPageHeader.NumValues:
                    header.ValueCount = reader.ReadI32(type);
                    break;
                case Ids.DictionaryPageHeader.Encoding:
                    header.Encoding = (ParquetEncoding)reader.ReadI32(type);
                    break;
                case Ids.DictionaryPageHeader.IsSorted when ThriftCompactReader.IsBoolean(type):
                    header.IsSorted = ThriftCompactReader.BooleanField(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, RequiredHere, "A dictionary page header lacks one of its required fields.");
        if (header.ValueCount < 0)
        {
            ParquetThrow.Format("A dictionary page declares a negative entry count.");
        }
    }

    private static void ReadDataPageHeaderV2(ref ThriftCompactReader reader, ref PageHeader header)
    {
        const uint RequiredHere = (1u << Ids.DataPageHeaderV2.NumValues) | (1u << Ids.DataPageHeaderV2.NumNulls) | (1u << Ids.DataPageHeaderV2.NumRows)
            | (1u << Ids.DataPageHeaderV2.Encoding) | (1u << Ids.DataPageHeaderV2.DefinitionLevelsByteLength) | (1u << Ids.DataPageHeaderV2.RepetitionLevelsByteLength);
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.DataPageHeaderV2.NumValues:
                    header.ValueCount = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.NumNulls:
                    header.NullCount = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.NumRows:
                    header.RowCount = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.Encoding:
                    header.Encoding = (ParquetEncoding)reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.DefinitionLevelsByteLength:
                    header.DefinitionLevelsLength = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.RepetitionLevelsByteLength:
                    header.RepetitionLevelsLength = reader.ReadI32(type);
                    break;
                case Ids.DataPageHeaderV2.IsCompressed:
                    header.IsCompressed = ThriftCompactReader.BooleanField(type);
                    break;
                case Ids.DataPageHeaderV2.Statistics when type == ThriftType.Struct:
                    header.Statistics = reader.SkipRange(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, RequiredHere, "A v2 data page header lacks one of its required fields.");
        if (header.ValueCount < 0 || header.NullCount < 0 || header.RowCount < 0
            || header.NullCount > header.ValueCount
            || header.DefinitionLevelsLength < 0 || header.RepetitionLevelsLength < 0)
        {
            ParquetThrow.Format("A v2 data page header declares a negative or inconsistent count.");
        }
    }

    /// <summary>
    /// Writes this header: a v2 data page or a dictionary page, the only kinds this library writes,
    /// with <paramref name="extension"/>, when not empty, as the binary field 32767 the standard
    /// reserves in every structure.
    /// </summary>
    public readonly void Write(ref ThriftCompactWriter writer, ReadOnlySpan<byte> extension)
    {
        short saved = writer.BeginStruct();
        writer.WriteI32Field(Ids.PageHeader.Type, (int)Type);
        writer.WriteI32Field(Ids.PageHeader.UncompressedPageSize, UncompressedPageSize);
        writer.WriteI32Field(Ids.PageHeader.CompressedPageSize, CompressedPageSize);
        if (HasCrc)
        {
            writer.WriteI32Field(Ids.PageHeader.Crc, Crc);
        }

        switch (Type)
        {
            case PageType.DataPageV2:
                short v2 = writer.BeginStructField(Ids.PageHeader.DataPageHeaderV2);
                writer.WriteI32Field(Ids.DataPageHeaderV2.NumValues, ValueCount);
                writer.WriteI32Field(Ids.DataPageHeaderV2.NumNulls, NullCount);
                writer.WriteI32Field(Ids.DataPageHeaderV2.NumRows, RowCount);
                writer.WriteI32Field(Ids.DataPageHeaderV2.Encoding, (int)Encoding);
                writer.WriteI32Field(Ids.DataPageHeaderV2.DefinitionLevelsByteLength, DefinitionLevelsLength);
                writer.WriteI32Field(Ids.DataPageHeaderV2.RepetitionLevelsByteLength, RepetitionLevelsLength);
                if (!IsCompressed)
                {
                    writer.WriteBooleanField(Ids.DataPageHeaderV2.IsCompressed, false);
                }

                writer.EndStruct(v2);
                break;
            case PageType.DictionaryPage:
                short dictionary = writer.BeginStructField(Ids.PageHeader.DictionaryPageHeader);
                writer.WriteI32Field(Ids.DictionaryPageHeader.NumValues, ValueCount);
                writer.WriteI32Field(Ids.DictionaryPageHeader.Encoding, (int)Encoding);
                if (IsSorted)
                {
                    writer.WriteBooleanField(Ids.DictionaryPageHeader.IsSorted, true);
                }

                writer.EndStruct(dictionary);
                break;
            case PageType.DataPage:
                short v1 = writer.BeginStructField(Ids.PageHeader.DataPageHeader);
                writer.WriteI32Field(Ids.DataPageHeader.NumValues, ValueCount);
                writer.WriteI32Field(Ids.DataPageHeader.Encoding, (int)Encoding);
                writer.WriteI32Field(Ids.DataPageHeader.DefinitionLevelEncoding, (int)DefinitionLevelEncoding);
                writer.WriteI32Field(Ids.DataPageHeader.RepetitionLevelEncoding, (int)RepetitionLevelEncoding);
                writer.EndStruct(v1);
                break;
            default:
                throw new InvalidOperationException($"This library writes no {Type} page.");
        }

        if (!extension.IsEmpty)
        {
            writer.WriteBinaryField(ExtensionFieldId, extension);
        }

        writer.EndStruct(saved);
    }

    /// <summary>The field id the standard reserves in every structure for an extension's bytes.</summary>
    public const short ExtensionFieldId = 32767;
}
