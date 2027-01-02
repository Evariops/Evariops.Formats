using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Evariops.Formats.Shared;

namespace Evariops.Formats.Parquet.Thrift;

/// <summary>
/// Reads the Thrift compact protocol in place: integers decoded from their varints, binaries and
/// strings handed out as slices of the input, unknown fields skipped by their wire type.
/// </summary>
/// <remarks>
/// <para>
/// Every read is bounded by the input. A varint longer than its type allows, a length past the end,
/// a list declaring more elements than there are bytes left, or nesting deeper than
/// <see cref="MaxDepth"/> throws <see cref="ParquetFormatException"/>. No element of a list takes
/// less than one byte, so a list's size is never larger than the input and a caller may size an
/// array by it.
/// </para>
/// <para>
/// A struct is read between <see cref="EnterStruct"/> and <see cref="ExitStruct"/>: a field header
/// carries its id as a delta from the previous field of the same struct, which the reader keeps.
/// </para>
/// <para>
/// A field whose wire type is not the standard's is read by one rule. Where the standard requires the
/// field, or where it says how values are read (a length, a repetition, a dictionary's place, a key),
/// the file is malformed: the reads that take the field's type check it. Where it only helps
/// (statistics, an index's place, a checksum), it is skipped as a field this library does not know is,
/// and the file still reads.
/// </para>
/// </remarks>
[SkipLocalsInit]
public ref struct ThriftCompactReader
{
    /// <summary>How deep structs, lists and maps may nest, the read structures and the skipped ones together.</summary>
    public const int MaxDepth = 64;

    private readonly ReadOnlySpan<byte> _input;
    private int _position;
    private short _lastFieldId;
    private int _depth;

    /// <summary>A reader over <paramref name="input"/>, positioned at its first byte.</summary>
    public ThriftCompactReader(ReadOnlySpan<byte> input)
    {
        _input = input;
    }

    /// <summary>The bytes read so far.</summary>
    public readonly int Position => _position;

    /// <summary>The bytes left.</summary>
    public readonly int Remaining => _input.Length - _position;

    /// <summary>Enters a struct, returning the enclosing struct's last field id for <see cref="ExitStruct"/>.</summary>
    public short EnterStruct()
    {
        if (++_depth > MaxDepth)
        {
            ThrowTooDeep();
        }

        short saved = _lastFieldId;
        _lastFieldId = 0;
        return saved;
    }

    /// <summary>Leaves a struct whose stop byte was read, restoring the enclosing struct's field ids.</summary>
    public void ExitStruct(short saved)
    {
        _depth--;
        _lastFieldId = saved;
    }

    /// <summary>Reads a field header; false at the struct's stop byte.</summary>
    public bool ReadFieldHeader(out ThriftType type, out short id)
    {
        byte header = ReadRawByte();
        if (header == 0)
        {
            type = ThriftType.Stop;
            id = 0;
            return false;
        }

        type = (ThriftType)(header & 0x0F);
        if (type is ThriftType.Stop or > ThriftType.Uuid)
        {
            ThrowFieldType(header);
        }

        int delta = header >> 4;
        if (delta != 0)
        {
            int next = _lastFieldId + delta;
            if (next > short.MaxValue)
            {
                ParquetThrow.Format("A Thrift field id passes 32767.");
            }

            id = (short)next;
        }
        else
        {
            id = ReadI16();
        }

        _lastFieldId = id;
        return true;
    }

    /// <summary>The value of a boolean field, which its wire type carries.</summary>
    public static bool BooleanField(ThriftType type)
    {
        if (type == ThriftType.BooleanTrue)
        {
            return true;
        }

        if (type != ThriftType.BooleanFalse)
        {
            ThrowWireType(type, ThriftType.BooleanTrue);
        }

        return false;
    }

    /// <summary>Reads a boolean element of a list: 1 is true, 2 and 0 are false.</summary>
    public bool ReadBooleanElement()
    {
        byte value = ReadRawByte();
        if (value == 1)
        {
            return true;
        }

        if (value is not (0 or 2))
        {
            ParquetThrow.Format("A Thrift boolean element is neither 1 nor 2.");
        }

        return false;
    }

    /// <summary>Whether <paramref name="type"/> is a boolean field's, which its value decides between two.</summary>
    internal static bool IsBoolean(ThriftType type) => type is ThriftType.BooleanTrue or ThriftType.BooleanFalse;

    /// <summary>Reads an <c>i8</c>.</summary>
    public sbyte ReadByte() => (sbyte)ReadRawByte();

    /// <summary>Reads an <c>i16</c>.</summary>
    public short ReadI16()
    {
        int value = Varint.ZigZagDecode32(ReadVarint32());
        if (value is < short.MinValue or > short.MaxValue)
        {
            ParquetThrow.Format("A Thrift i16 is out of its range.");
        }

        return (short)value;
    }

    /// <summary>Reads an <c>i32</c> or an enum.</summary>
    public int ReadI32() => Varint.ZigZagDecode32(ReadVarint32());

    /// <summary>Reads an <c>i64</c>.</summary>
    public long ReadI64() => Varint.ZigZagDecode64(ReadVarint64());

    /// <summary>Reads a <c>double</c>.</summary>
    public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

    /// <summary>Reads a <c>binary</c> or a <c>string</c>, as a slice of the input.</summary>
    public ReadOnlySpan<byte> ReadBinary()
    {
        uint length = ReadVarint32();
        if (length > (uint)Remaining)
        {
            ParquetThrow.Truncated("Thrift binary");
        }

        return Take((int)length);
    }

    /// <summary>Reads the <c>i8</c> of a field of <paramref name="type"/>.</summary>
    /// <exception cref="ParquetFormatException">The field is of another type.</exception>
    public sbyte ReadByte(ThriftType type)
    {
        Expect(type, ThriftType.Byte);
        return ReadByte();
    }

    /// <summary>Reads the <c>i32</c> or the enum of a field of <paramref name="type"/>.</summary>
    /// <exception cref="ParquetFormatException">The field is of another type.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ReadI32(ThriftType type)
    {
        Expect(type, ThriftType.I32);
        return ReadI32();
    }

    /// <summary>Reads the <c>i64</c> of a field of <paramref name="type"/>.</summary>
    /// <exception cref="ParquetFormatException">The field is of another type.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long ReadI64(ThriftType type)
    {
        Expect(type, ThriftType.I64);
        return ReadI64();
    }

    /// <summary>Reads the <c>binary</c> or the <c>string</c> of a field of <paramref name="type"/>, as a slice of the input.</summary>
    /// <exception cref="ParquetFormatException">The field is of another type.</exception>
    public ReadOnlySpan<byte> ReadBinary(ThriftType type)
    {
        Expect(type, ThriftType.Binary);
        return ReadBinary();
    }

    /// <summary>Steps over the <c>binary</c> of a field of <paramref name="type"/>: where it lies, past <paramref name="origin"/>, where the input starts in the bytes the range is of.</summary>
    /// <exception cref="ParquetFormatException">The field is of another type.</exception>
    public ByteRange ReadBinaryRange(ThriftType type, int origin = 0)
    {
        int length = ReadBinary(type).Length;
        return new ByteRange(origin + _position - length, length);
    }

    /// <summary>Steps over a field's value, of whatever <paramref name="type"/>: where it lies, past <paramref name="origin"/>.</summary>
    public ByteRange SkipRange(ThriftType type, int origin = 0)
    {
        int start = _position;
        Skip(type);
        return new ByteRange(origin + start, _position - start);
    }

    /// <summary>
    /// Reads the header of a list field of <paramref name="type"/>, whose elements are of <paramref name="elements"/>: their
    /// count, which the bytes left bound at <paramref name="leastBytes"/> an element.
    /// </summary>
    /// <exception cref="ParquetFormatException">The field is no list, or one of other elements, or declares more than the input holds.</exception>
    public int ReadListHeader(ThriftType type, ThriftType elements, int leastBytes = 1)
    {
        Expect(type, ThriftType.List);
        int count = ReadListHeader(out ThriftType element, leastBytes);
        if (!(IsBoolean(elements) && IsBoolean(element)))
        {
            Expect(element, elements);
        }

        return count;
    }

    /// <summary>Reads a list or set header: the element type and the count, which the bytes left bound.</summary>
    public int ReadListHeader(out ThriftType elementType)
    {
        byte header = ReadRawByte();
        elementType = (ThriftType)(header & 0x0F);
        if (elementType is ThriftType.Stop or > ThriftType.Uuid)
        {
            ParquetThrow.Format("A Thrift list declares an unknown element type.");
        }

        uint count = (uint)(header >> 4);
        if (count == 15)
        {
            count = ReadVarint32();
        }

        if (count > (uint)Remaining)
        {
            ParquetThrow.Format("A Thrift list declares more elements than bytes remain.");
        }

        return (int)count;
    }

    /// <summary>
    /// <see cref="ReadListHeader(out ThriftType)"/> for a list whose every element takes at least
    /// <paramref name="leastBytes"/> bytes, its required fields and its stop: a count the bytes left
    /// cannot hold is refused before an array of its elements, many times their bytes, is allocated.
    /// </summary>
    public int ReadListHeader(out ThriftType elementType, int leastBytes)
    {
        int count = ReadListHeader(out elementType);
        if (count > Remaining / leastBytes)
        {
            ParquetThrow.Format($"A Thrift list declares {count} elements of {leastBytes} bytes at least, where {Remaining} bytes remain.");
        }

        return count;
    }

    /// <summary>Checks that a wire type, a field's or a list's elements', is <paramref name="expected"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Expect(ThriftType actual, ThriftType expected)
    {
        if (actual != expected)
        {
            ThrowWireType(actual, expected);
        }
    }

    /// <summary>Skips a field's value: a boolean field has none, a container is walked to its end.</summary>
    public void Skip(ThriftType type)
    {
        switch (type)
        {
            case ThriftType.BooleanTrue:
            case ThriftType.BooleanFalse:
                return;
            case ThriftType.Struct:
            case ThriftType.List:
            case ThriftType.Set:
            case ThriftType.Map:
                SkipContainer(type);
                return;
            default:
                SkipScalar(type);
                return;
        }
    }

    private void SkipScalar(ThriftType type)
    {
        switch (type)
        {
            case ThriftType.Byte:
                Take(1);
                return;
            case ThriftType.I16:
            case ThriftType.I32:
                ReadVarint32();
                return;
            case ThriftType.I64:
                ReadVarint64();
                return;
            case ThriftType.Double:
                Take(8);
                return;
            case ThriftType.Binary:
                ReadBinary();
                return;
            case ThriftType.Uuid:
                Take(16);
                return;
            default:
                ThrowFieldType((byte)type);
                return;
        }
    }

    /// <summary>
    /// Walks a struct, list, set or map to its end with an explicit stack rather than recursion: the
    /// depth counts against <see cref="MaxDepth"/> with the structs being read, and every step
    /// consumes a byte, so the work is bounded by the input.
    /// </summary>
    private void SkipContainer(ThriftType type)
    {
        Span<SkipFrame> stack = stackalloc SkipFrame[MaxDepth];
        int top = -1;
        Push(stack, ref top, type);
        while (top >= 0)
        {
            ref SkipFrame frame = ref stack[top];
            ThriftType next;
            if (frame.Kind == ThriftType.Struct)
            {
                if (!ReadFieldHeader(out next, out _))
                {
                    _lastFieldId = frame.SavedFieldId;
                    _depth--;
                    top--;
                    continue;
                }

                if (next is ThriftType.BooleanTrue or ThriftType.BooleanFalse)
                {
                    continue;
                }
            }
            else
            {
                if (frame.Remaining == 0)
                {
                    _depth--;
                    top--;
                    continue;
                }

                frame.Remaining--;
                next = frame.Kind == ThriftType.Map && (frame.Remaining & 1) == 0 ? frame.ValueType : frame.ElementType;
                if (next is ThriftType.BooleanTrue or ThriftType.BooleanFalse)
                {
                    ReadBooleanElement();
                    continue;
                }
            }

            if (next is ThriftType.Struct or ThriftType.List or ThriftType.Set or ThriftType.Map)
            {
                Push(stack, ref top, next);
            }
            else
            {
                SkipScalar(next);
            }
        }
    }

    private void Push(scoped Span<SkipFrame> stack, ref int top, ThriftType type)
    {
        if (++_depth > MaxDepth)
        {
            ThrowTooDeep();
        }

        ref SkipFrame frame = ref stack[++top];
        frame = default;
        frame.Kind = type;
        switch (type)
        {
            case ThriftType.Struct:
                frame.SavedFieldId = _lastFieldId;
                _lastFieldId = 0;
                break;
            case ThriftType.List:
            case ThriftType.Set:
                frame.Kind = ThriftType.List;
                frame.Remaining = ReadListHeader(out frame.ElementType);
                break;
            default:
                // A map: its size, then, when it holds anything, the key and value types in one
                // byte. Keys and values alternate, the key first, so the frame counts both.
                uint size = ReadVarint32();
                if (size != 0)
                {
                    byte types = ReadRawByte();
                    frame.ElementType = (ThriftType)(types >> 4);
                    frame.ValueType = (ThriftType)(types & 0x0F);
                    if (frame.ElementType is ThriftType.Stop or > ThriftType.Uuid || frame.ValueType is ThriftType.Stop or > ThriftType.Uuid)
                    {
                        ParquetThrow.Format("A Thrift map declares an unknown key or value type.");
                    }
                }

                if ((ulong)size * 2 > (ulong)Remaining)
                {
                    ParquetThrow.Format("A Thrift map declares more entries than bytes remain.");
                }

                frame.Remaining = (int)(size * 2);
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadRawByte()
    {
        int position = _position;
        ReadOnlySpan<byte> input = _input;
        if ((uint)position >= (uint)input.Length)
        {
            return ParquetThrow.Truncated<byte>("Thrift structure");
        }

        _position = position + 1;
        return input[position];
    }

    private ReadOnlySpan<byte> Take(int count)
    {
        int position = _position;
        if ((uint)count > (uint)(_input.Length - position))
        {
            ParquetThrow.Truncated("Thrift structure");
        }

        _position = position + count;
        return _input.Slice(position, count);
    }

    private uint ReadVarint32() => Varint.Read32<VarintErrors>(_input, ref _position);

    private ulong ReadVarint64() => Varint.Read64<VarintErrors>(_input, ref _position);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTooDeep() =>
        throw new ParquetFormatException($"Thrift structures nest deeper than {MaxDepth} levels.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFieldType(byte header) =>
        throw new ParquetFormatException($"A Thrift field header declares the unknown type {header & 0x0F}.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowWireType(ThriftType actual, ThriftType expected) =>
        throw new ParquetFormatException($"A Thrift field has wire type {actual} where {expected} is expected.");

    private struct SkipFrame
    {
        internal ThriftType Kind;
        internal ThriftType ElementType;
        internal ThriftType ValueType;
        internal short SavedFieldId;
        internal int Remaining;
    }

    /// <summary>The compact protocol's refusals of a varint.</summary>
    private readonly struct VarintErrors : IVarintErrors
    {
        public static ulong Truncated(int position) => ParquetThrow.Format<ulong>("A Thrift varint runs past its structure.");

        public static ulong Malformed(int position, byte value) => ParquetThrow.Format<ulong>("A Thrift varint holds more bits than its type.");
    }
}
