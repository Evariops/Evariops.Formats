using System.Text;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>A <c>LogicalType</c> annotation, the member of the union and its parameters.</summary>
public struct LogicalTypeInfo
{
    /// <summary>Which logical type it is.</summary>
    public LogicalTypeKind Kind;

    /// <summary>A <c>TIME</c>'s or a <c>TIMESTAMP</c>'s unit.</summary>
    public ParquetTimeUnit Unit;

    /// <summary>Whether a <c>TIME</c> or a <c>TIMESTAMP</c> is normalized to UTC.</summary>
    public bool IsAdjustedToUtc;

    /// <summary>An <c>INTEGER</c>'s width: 8, 16, 32 or 64.</summary>
    public byte BitWidth;

    /// <summary>Whether an <c>INTEGER</c> is signed.</summary>
    public bool IsSigned;

    /// <summary>A <c>DECIMAL</c>'s scale.</summary>
    public int Scale;

    /// <summary>A <c>DECIMAL</c>'s precision.</summary>
    public int Precision;

    /// <summary>A <c>VARIANT</c>'s specification version, or -1.</summary>
    public int VariantVersion;

    /// <summary>A <c>GEOMETRY</c>'s or a <c>GEOGRAPHY</c>'s coordinate reference system, or null for the default.</summary>
    public string? Crs;

    /// <summary>A <c>GEOGRAPHY</c>'s edge interpolation algorithm, or -1 for the default.</summary>
    public int EdgeAlgorithm;

    /// <summary>No annotation: what an element without one reads as, and what an annotation starts from.</summary>
    public static LogicalTypeInfo None => new() { VariantVersion = -1, EdgeAlgorithm = -1 };

    /// <summary>Reads the <c>LogicalType</c> union; a member this build does not know is <see cref="LogicalTypeKind.Unrecognized"/>.</summary>
    public static LogicalTypeInfo Read(ref ThriftCompactReader reader)
    {
        LogicalTypeInfo info = None;
        int members = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            members++;
            ThriftCompactReader.Expect(type, ThriftType.Struct);
            switch (id)
            {
                case (short)LogicalTypeKind.Decimal:
                    info.Kind = LogicalTypeKind.Decimal;
                    ReadDecimal(ref reader, ref info);
                    break;
                case (short)LogicalTypeKind.Time:
                case (short)LogicalTypeKind.Timestamp:
                    info.Kind = (LogicalTypeKind)id;
                    ReadTemporal(ref reader, ref info);
                    break;
                case (short)LogicalTypeKind.Integer:
                    info.Kind = LogicalTypeKind.Integer;
                    ReadInteger(ref reader, ref info);
                    break;
                case (short)LogicalTypeKind.Variant:
                    info.Kind = LogicalTypeKind.Variant;
                    ReadVariant(ref reader, ref info);
                    break;
                case (short)LogicalTypeKind.Geometry:
                case (short)LogicalTypeKind.Geography:
                    info.Kind = (LogicalTypeKind)id;
                    ReadGeospatial(ref reader, ref info);
                    break;
                case (short)LogicalTypeKind.String:
                case (short)LogicalTypeKind.Map:
                case (short)LogicalTypeKind.List:
                case (short)LogicalTypeKind.Enum:
                case (short)LogicalTypeKind.Date:
                case (short)LogicalTypeKind.Unknown:
                case (short)LogicalTypeKind.Json:
                case (short)LogicalTypeKind.Bson:
                case (short)LogicalTypeKind.Uuid:
                case (short)LogicalTypeKind.Float16:
                case (short)LogicalTypeKind.File:
                    info.Kind = (LogicalTypeKind)id;
                    reader.Skip(type);
                    break;
                default:
                    info.Kind = LogicalTypeKind.Unrecognized;
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        if (members > 1)
        {
            ParquetThrow.Format("A LogicalType union holds more than one member.");
        }

        return info;
    }

    private static void ReadDecimal(ref ThriftCompactReader reader, ref LogicalTypeInfo info)
    {
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.DecimalType.Scale:
                    info.Scale = reader.ReadI32(type);
                    break;
                case Ids.DecimalType.Precision:
                    info.Precision = reader.ReadI32(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, (1u << Ids.DecimalType.Scale) | (1u << Ids.DecimalType.Precision), "A DECIMAL annotation lacks its scale or its precision.");
    }

    private static void ReadTemporal(ref ThriftCompactReader reader, ref LogicalTypeInfo info)
    {
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.TemporalType.IsAdjustedToUtc:
                    info.IsAdjustedToUtc = ThriftCompactReader.BooleanField(type);
                    break;
                case Ids.TemporalType.Unit:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    info.Unit = ReadTimeUnit(ref reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, (1u << Ids.TemporalType.IsAdjustedToUtc) | (1u << Ids.TemporalType.Unit), "A TIME or TIMESTAMP annotation lacks its UTC adjustment or its unit.");

        if (info.Unit == 0)
        {
            // The standard asks that a unit it does not list be handled as an unsupported feature,
            // not as an error in the file: the annotation is dropped and the column reads as its
            // physical type.
            info.Kind = LogicalTypeKind.Unrecognized;
        }
    }

    private static ParquetTimeUnit ReadTimeUnit(ref ThriftCompactReader reader)
    {
        ParquetTimeUnit unit = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            if (id is >= 1 and <= 3 && type == ThriftType.Struct)
            {
                unit = (ParquetTimeUnit)id;
            }

            reader.Skip(type);
        }

        reader.ExitStruct(saved);
        return unit;
    }

    private static void ReadInteger(ref ThriftCompactReader reader, ref LogicalTypeInfo info)
    {
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.IntType.BitWidth:
                    info.BitWidth = (byte)reader.ReadByte(type);
                    break;
                case Ids.IntType.IsSigned:
                    info.IsSigned = ThriftCompactReader.BooleanField(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, (1u << Ids.IntType.BitWidth) | (1u << Ids.IntType.IsSigned), "An INTEGER annotation lacks its width or its sign.");
    }

    private static void ReadVariant(ref ThriftCompactReader reader, ref LogicalTypeInfo info)
    {
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            if (id == Ids.VariantType.SpecificationVersion)
            {
                info.VariantVersion = reader.ReadByte(type);
            }
            else
            {
                reader.Skip(type);
            }
        }

        reader.ExitStruct(saved);
    }

    private static void ReadGeospatial(ref ThriftCompactReader reader, ref LogicalTypeInfo info)
    {
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case Ids.GeospatialType.Crs:
                    info.Crs = Encoding.UTF8.GetString(reader.ReadBinary(type));
                    break;
                case Ids.GeospatialType.Algorithm when info.Kind == LogicalTypeKind.Geography:
                    info.EdgeAlgorithm = reader.ReadI32(type);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
    }

    /// <summary>Writes this annotation as the <c>LogicalType</c> union.</summary>
    public readonly void Write(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        short member = writer.BeginStructField((short)Kind);
        switch (Kind)
        {
            case LogicalTypeKind.Decimal:
                writer.WriteI32Field(Ids.DecimalType.Scale, Scale);
                writer.WriteI32Field(Ids.DecimalType.Precision, Precision);
                break;
            case LogicalTypeKind.Time:
            case LogicalTypeKind.Timestamp:
                writer.WriteBooleanField(Ids.TemporalType.IsAdjustedToUtc, IsAdjustedToUtc);
                short unit = writer.BeginStructField(Ids.TemporalType.Unit);
                short empty = writer.BeginStructField((short)Unit);
                writer.EndStruct(empty);
                writer.EndStruct(unit);
                break;
            case LogicalTypeKind.Integer:
                writer.WriteByteField(Ids.IntType.BitWidth, (sbyte)BitWidth);
                writer.WriteBooleanField(Ids.IntType.IsSigned, IsSigned);
                break;
            case LogicalTypeKind.Variant:
                if (VariantVersion >= 0)
                {
                    writer.WriteByteField(Ids.VariantType.SpecificationVersion, (sbyte)VariantVersion);
                }

                break;
            case LogicalTypeKind.Geometry:
            case LogicalTypeKind.Geography:
                if (Crs is { } crs)
                {
                    writer.WriteStringField(Ids.GeospatialType.Crs, crs);
                }

                if (Kind == LogicalTypeKind.Geography && EdgeAlgorithm >= 0)
                {
                    writer.WriteI32Field(Ids.GeospatialType.Algorithm, EdgeAlgorithm);
                }

                break;
        }

        writer.EndStruct(member);
        writer.EndStruct(saved);
    }
}

/// <summary>One <c>SchemaElement</c>: a group or a leaf of the schema, in its depth-first place.</summary>
public struct SchemaElement
{
    /// <summary>The field's name.</summary>
    public string Name;

    /// <summary>Whether <see cref="Type"/> is set: a leaf.</summary>
    public bool HasType;

    /// <summary>The physical type, where <see cref="HasType"/>.</summary>
    public PhysicalType Type;

    /// <summary>A <c>FIXED_LEN_BYTE_ARRAY</c>'s length, or -1.</summary>
    public int TypeLength;

    /// <summary>Whether <see cref="Repetition"/> is set; only the root has none.</summary>
    public bool HasRepetition;

    /// <summary>How many times the field occurs, where <see cref="HasRepetition"/>.</summary>
    public FieldRepetition Repetition;

    /// <summary>A group's children, or -1 for a leaf.</summary>
    public int ChildCount;

    /// <summary>The deprecated annotation, or -1.</summary>
    public int ConvertedType;

    /// <summary>The deprecated decimal scale, or -1.</summary>
    public int Scale;

    /// <summary>The deprecated decimal precision, or -1.</summary>
    public int Precision;

    /// <summary>Whether <see cref="FieldId"/> is set.</summary>
    public bool HasFieldId;

    /// <summary>The id of the field, where <see cref="HasFieldId"/>.</summary>
    public int FieldId;

    /// <summary>The logical type.</summary>
    public LogicalTypeInfo LogicalType;

    /// <summary>Reads one <c>SchemaElement</c>.</summary>
    public static SchemaElement Read(ref ThriftCompactReader reader)
    {
        SchemaElement element = default;
        element.TypeLength = -1;
        element.ChildCount = -1;
        element.ConvertedType = -1;
        element.Scale = -1;
        element.Precision = -1;
        element.LogicalType = LogicalTypeInfo.None;
        uint read = 0;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            read |= FieldSet.Of(id);
            switch (id)
            {
                case Ids.SchemaElement.Type:
                    element.Type = (PhysicalType)reader.ReadI32(type);
                    element.HasType = true;
                    break;
                case Ids.SchemaElement.TypeLength:
                    element.TypeLength = reader.ReadI32(type);
                    break;
                case Ids.SchemaElement.RepetitionType:
                    element.Repetition = (FieldRepetition)reader.ReadI32(type);
                    element.HasRepetition = true;
                    break;
                case Ids.SchemaElement.Name:
                    element.Name = Encoding.UTF8.GetString(reader.ReadBinary(type));
                    break;
                case Ids.SchemaElement.NumChildren:
                    element.ChildCount = reader.ReadI32(type);
                    break;
                case Ids.SchemaElement.ConvertedType:
                    element.ConvertedType = reader.ReadI32(type);
                    break;
                case Ids.SchemaElement.Scale:
                    element.Scale = reader.ReadI32(type);
                    break;
                case Ids.SchemaElement.Precision:
                    element.Precision = reader.ReadI32(type);
                    break;
                case Ids.SchemaElement.FieldId when type == ThriftType.I32:
                    element.FieldId = reader.ReadI32();
                    element.HasFieldId = true;
                    break;
                case Ids.SchemaElement.LogicalType:
                    ThriftCompactReader.Expect(type, ThriftType.Struct);
                    element.LogicalType = LogicalTypeInfo.Read(ref reader);
                    break;
                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        FieldSet.Require(read, 1u << Ids.SchemaElement.Name, "A schema element has no name.");
        return element;
    }

    /// <summary>Writes this element.</summary>
    public readonly void Write(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStruct();
        if (HasType)
        {
            writer.WriteI32Field(Ids.SchemaElement.Type, (int)Type);
        }

        if (TypeLength >= 0)
        {
            writer.WriteI32Field(Ids.SchemaElement.TypeLength, TypeLength);
        }

        if (HasRepetition)
        {
            writer.WriteI32Field(Ids.SchemaElement.RepetitionType, (int)Repetition);
        }

        writer.WriteStringField(Ids.SchemaElement.Name, Name);
        if (ChildCount >= 0)
        {
            writer.WriteI32Field(Ids.SchemaElement.NumChildren, ChildCount);
        }

        if (ConvertedType >= 0)
        {
            writer.WriteI32Field(Ids.SchemaElement.ConvertedType, ConvertedType);
        }

        if (Scale >= 0)
        {
            writer.WriteI32Field(Ids.SchemaElement.Scale, Scale);
        }

        if (Precision >= 0)
        {
            writer.WriteI32Field(Ids.SchemaElement.Precision, Precision);
        }

        if (HasFieldId)
        {
            writer.WriteI32Field(Ids.SchemaElement.FieldId, FieldId);
        }

        if (LogicalType.Kind is not (LogicalTypeKind.None or LogicalTypeKind.Unrecognized))
        {
            writer.WriteFieldHeader(ThriftType.Struct, Ids.SchemaElement.LogicalType);
            LogicalType.Write(ref writer);
        }

        writer.EndStruct(saved);
    }
}
