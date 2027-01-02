using System;
using System.Collections.Generic;
using Evariops.Formats.Parquet.Thrift;
using Ids = Evariops.Formats.Parquet.Metadata.FieldIds;

namespace Evariops.Formats.Parquet.Metadata;

/// <summary>
/// A column chunk's <c>GeospatialStatistics</c>, field 17 of its metadata: the bounding box of a
/// GEOMETRY or GEOGRAPHY column's values and the WKB codes of their types.
/// </summary>
/// <remarks>
/// X may wrap: an <c>xmin</c> past <c>xmax</c> bounds the values at or past <c>xmin</c> and those at
/// or before <c>xmax</c>, a box that crosses the antimeridian. Z and M are there only where some
/// value has them.
/// </remarks>
public sealed class GeospatialStatistics
{
    /// <summary>Whether a bounding box is given; X and Y then are.</summary>
    public bool HasBox { get; init; }

    /// <summary>The least X of the box.</summary>
    public double XMin { get; init; }

    /// <summary>The greatest X of the box.</summary>
    public double XMax { get; init; }

    /// <summary>The least Y of the box.</summary>
    public double YMin { get; init; }

    /// <summary>The greatest Y of the box.</summary>
    public double YMax { get; init; }

    /// <summary>Whether the box has bounds of Z.</summary>
    public bool HasZ { get; init; }

    /// <summary>The least Z of the box.</summary>
    public double ZMin { get; init; }

    /// <summary>The greatest Z of the box.</summary>
    public double ZMax { get; init; }

    /// <summary>Whether the box has bounds of M.</summary>
    public bool HasM { get; init; }

    /// <summary>The least M of the box.</summary>
    public double MMin { get; init; }

    /// <summary>The greatest M of the box.</summary>
    public double MMax { get; init; }

    /// <summary>The WKB codes of the values' types, unique; null when the list is not given, empty when they are not known.</summary>
    public int[]? Types { get; init; }

    /// <summary>Reads the struct <paramref name="bytes"/> holds, from its first field header.</summary>
    /// <exception cref="ParquetFormatException">The box lacks one of its four required bounds.</exception>
    public static GeospatialStatistics Read(ReadOnlySpan<byte> bytes)
    {
        const uint XAndY = 0b0001_1110, Z = 0b0110_0000, M = 0b1_1000_0000;
        ThriftCompactReader reader = new(bytes);
        bool box = false;
        Span<double> bounds = stackalloc double[8];
        bounds.Fill(double.NaN);
        uint found = 0;
        int[]? types = null;
        short saved = reader.EnterStruct();
        while (reader.ReadFieldHeader(out ThriftType type, out short id))
        {
            switch (id)
            {
                case Ids.GeospatialStatistics.Bbox when type == ThriftType.Struct:
                    box = true;
                    short inner = reader.EnterStruct();
                    while (reader.ReadFieldHeader(out ThriftType boundType, out short bound))
                    {
                        if (bound is >= Ids.BoundingBox.XMin and <= Ids.BoundingBox.MMax && boundType == ThriftType.Double)
                        {
                            bounds[bound - Ids.BoundingBox.XMin] = reader.ReadDouble();
                            found |= FieldSet.Of(bound);
                        }
                        else
                        {
                            reader.Skip(boundType);
                        }
                    }

                    reader.ExitStruct(inner);
                    break;

                case Ids.GeospatialStatistics.GeospatialTypes when type == ThriftType.List:
                    types = new int[reader.ReadListHeader(type, ThriftType.I32)];
                    for (int i = 0; i < types.Length; i++)
                    {
                        types[i] = reader.ReadI32();
                    }

                    break;

                default:
                    reader.Skip(type);
                    break;
            }
        }

        reader.ExitStruct(saved);
        if (box)
        {
            FieldSet.Require(found, XAndY, "A bounding box lacks one of xmin, xmax, ymin and ymax.");
        }

        return new GeospatialStatistics
        {
            HasBox = box,
            XMin = bounds[0],
            XMax = bounds[1],
            YMin = bounds[2],
            YMax = bounds[3],
            HasZ = (found & Z) == Z,
            ZMin = bounds[4],
            ZMax = bounds[5],
            HasM = (found & M) == M,
            MMin = bounds[6],
            MMax = bounds[7],
            Types = types,
        };
    }

    /// <summary>Writes the struct as field <paramref name="id"/> of the struct being written.</summary>
    public void Write(ref ThriftCompactWriter writer, short id)
    {
        short saved = writer.BeginStructField(id);
        if (HasBox)
        {
            short box = writer.BeginStructField(Ids.GeospatialStatistics.Bbox);
            writer.WriteDoubleField(Ids.BoundingBox.XMin, XMin);
            writer.WriteDoubleField(Ids.BoundingBox.XMin + 1, XMax);
            writer.WriteDoubleField(Ids.BoundingBox.XMin + 2, YMin);
            writer.WriteDoubleField(Ids.BoundingBox.XMin + 3, YMax);
            if (HasZ)
            {
                writer.WriteDoubleField(Ids.BoundingBox.ZMin, ZMin);
                writer.WriteDoubleField(Ids.BoundingBox.ZMin + 1, ZMax);
            }

            if (HasM)
            {
                writer.WriteDoubleField(Ids.BoundingBox.MMin, MMin);
                writer.WriteDoubleField(Ids.BoundingBox.MMax, MMax);
            }

            writer.EndStruct(box);
        }

        if (Types is { } types)
        {
            writer.WriteListField(Ids.GeospatialStatistics.GeospatialTypes, ThriftType.I32, types.Length);
            foreach (int code in types)
            {
                writer.WriteI32Element(code);
            }
        }

        writer.EndStruct(saved);
    }
}
