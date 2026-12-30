using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text.Unicode;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

/// <summary>
/// Writes minified UTF-8 JSON. It is what the code generated for <see cref="ISimdJsonSerializable{TSelf}"/> writes
/// with, and what <see cref="SimdJsonElement.WriteTo(IBufferWriter{byte})"/> uses.
/// </summary>
/// <remarks>
/// <para>
/// The writer keeps no separator state: the caller writes the commas and colons. Generated code writes them with the
/// property names, as UTF-8 literals (<c>,"name":</c>), which is one copy per property. <see cref="WriteStartObject"/>
/// and <see cref="WriteStartArray"/> count the depth, 64 levels at most by default
/// (<see cref="SimdJsonSerializer.DefaultMaxDepth"/>), and past 16 levels they also check that the thread has stack left:
/// a cycle in an object graph, or a graph too deep for the stack, ends with a <see cref="SimdJsonException"/>
/// (<see cref="SimdJsonError.DepthExceeded"/>) rather than a stack overflow.
/// </para>
/// <para>
/// Strings are escaped minimally: <c>"</c>, <c>\</c> and the control characters below U+0020 (as <c>\n</c>, <c>\t</c>...
/// or <c>\u00XX</c>). Everything else, non-ASCII text included, is written as UTF-8. This differs from the default of
/// System.Text.Json, which also escapes non-ASCII and HTML-sensitive characters: the output is smaller and parses to
/// the same values. <see cref="EscapeHtml"/> also escapes the characters that matter when the JSON is embedded in HTML or
/// in a script.
/// </para>
/// <para>
/// A writer created on an <see cref="IBufferWriter{T}"/> writes into the spans it gets from it, and commits them as it
/// goes: call <see cref="Flush"/> at the end to commit the last one.
/// </para>
/// </remarks>
public ref partial struct SimdJsonWriter
{
    private const int MinimumChunk = 256;

    /// <summary>The depth past which opening an object or an array also checks the stack (see <see cref="CheckDepth"/>).</summary>
    private const int StackCheckDepth = 16;

    private Span<byte> _buffer;
    private int _position;
    private readonly IBufferWriter<byte>? _output;
    private readonly SimdJsonSerializer? _owner;
    private readonly int _maxDepth;
    private readonly int _checkDepth; // the smaller of _maxDepth and StackCheckDepth: one comparison per opening
    private int _depth;
    private readonly bool _escapeHtml;

    /// <summary>Creates a writer that writes into <paramref name="output"/>.</summary>
    /// <param name="output">Where the JSON goes. Call <see cref="Flush"/> at the end.</param>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays (<see cref="SimdJsonSerializer.DefaultMaxDepth"/>).</param>
    public SimdJsonWriter(IBufferWriter<byte> output, int maxDepth = SimdJsonSerializer.DefaultMaxDepth)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        _output = output;
        _maxDepth = maxDepth;
        _checkDepth = Math.Min(maxDepth, StackCheckDepth);
    }

    /// <summary>A writer into the buffer of a <see cref="SimdJsonSerializer"/>, which grows it on demand.</summary>
    internal SimdJsonWriter(SimdJsonSerializer owner, byte[] buffer, int maxDepth, bool escapeHtml)
    {
        _owner = owner;
        _maxDepth = maxDepth;
        _checkDepth = Math.Min(maxDepth, StackCheckDepth);
        _buffer = buffer;
        _escapeHtml = escapeHtml;
    }

    /// <summary>
    /// Also escapes, in strings and property names, the characters that matter when the JSON is embedded in HTML or in a
    /// script: <c>&lt;</c>, <c>&gt;</c>, <c>&amp;</c>, <c>'</c>, U+2028 and U+2029 (as <c>\u003C</c>, <c>\u2028</c>...), so that
    /// a string holding <c>&lt;/script&gt;</c> cannot end a script element. Off by default; non-ASCII text stays UTF-8
    /// either way (System.Text.Json's default encoder escapes it too).
    /// </summary>
    public bool EscapeHtml
    {
        readonly get => _escapeHtml;
        init => _escapeHtml = value;
    }

    /// <summary>Bytes written and not committed yet: the whole output for a serializer's writer.</summary>
    public readonly int BytesPending => _position;

    /// <summary>Objects and arrays open at the current position.</summary>
    public readonly int CurrentDepth => _depth;

    /// <summary>The bytes written into the buffer of a serializer.</summary>
    internal readonly ReadOnlySpan<byte> Written => _buffer.Slice(0, _position);

    /// <summary>Commits the bytes written to the <see cref="IBufferWriter{T}"/> (does nothing for a serializer's writer).</summary>
    public void Flush()
    {
        if (_output is not null && _position != 0)
        {
            _output.Advance(_position);
            _buffer = default;
            _position = 0;
        }
    }

    // ------------------------------------------------------------------ structure

    /// <summary>Writes the raw UTF-8 bytes of <paramref name="utf8Json"/>, without validation or escaping.</summary>
    /// <remarks>For JSON known to be valid, such as the <c>,"name":</c> literals of generated code.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRaw(scoped ReadOnlySpan<byte> utf8Json)
    {
        // The position is read once, here and in the other methods that generated code inlines: it then goes from one to the
        // next in a register, where a second read after the bytes are written would come from memory.
        int position = _position;
        if (utf8Json.Length > _buffer.Length - position)
        {
            position = Grow(utf8Json.Length);
        }
        utf8Json.CopyTo(_buffer.Slice(position));
        _position = position + utf8Json.Length;
    }

    /// <summary>Writes the first <paramref name="length"/> raw bytes of <paramref name="utf8Json"/>, without validation or escaping.</summary>
    /// <remarks>
    /// For a table of short texts, such as the names of an enum: the copy takes all of <paramref name="utf8Json"/>, so that its size
    /// may be a constant and there is no branch on the length, which random values would mispredict.
    /// </remarks>
    /// <param name="utf8Json">The text, and what fills it up to its constant size.</param>
    /// <param name="length">The bytes of the text.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRaw(scoped ReadOnlySpan<byte> utf8Json, int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)length, (uint)utf8Json.Length, nameof(length));
        int position = _position;
        if (utf8Json.Length > _buffer.Length - position)
        {
            position = Grow(utf8Json.Length);
        }
        utf8Json.CopyTo(_buffer.Slice(position));
        _position = position + length;
    }

    /// <summary>Writes <c>{</c>.</summary>
    /// <exception cref="SimdJsonException">The depth exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>): often a cycle.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartObject()
    {
        if (++_depth > _checkDepth)
        {
            CheckDepth();
        }
        WriteByte((byte)'{');
    }

    /// <summary>
    /// Writes <c>{</c> and raw bytes in one step: those of <see cref="WriteRaw(ReadOnlySpan{byte})"/>, such as the <c>"name":</c> literal of a first property
    /// in generated code.
    /// </summary>
    /// <param name="utf8Json">What follows the <c>{</c>, without validation or escaping.</param>
    /// <exception cref="SimdJsonException">The depth exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>): often a cycle.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartObjectRaw(scoped ReadOnlySpan<byte> utf8Json)
    {
        if (++_depth > _checkDepth)
        {
            CheckDepth();
        }
        int position = _position;
        if (utf8Json.Length >= _buffer.Length - position)
        {
            position = Grow(utf8Json.Length + 1);
        }
        Span<byte> span = _buffer.Slice(position);
        utf8Json.CopyTo(span.Slice(1));
        span[0] = (byte)'{';
        _position = position + utf8Json.Length + 1;
    }

    /// <summary>Writes <c>}</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndObject()
    {
        _depth--;
        WriteByte((byte)'}');
    }

    /// <summary>Writes <c>[</c>.</summary>
    /// <exception cref="SimdJsonException">The depth exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>): often a cycle.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteStartArray()
    {
        if (++_depth > _checkDepth)
        {
            CheckDepth();
        }
        WriteByte((byte)'[');
    }

    /// <summary>Writes <c>[]</c>.</summary>
    /// <exception cref="SimdJsonException">The depth of the array exceeds the maximum (<see cref="SimdJsonError.DepthExceeded"/>).</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEmptyArray()
    {
        if (_depth >= _checkDepth)
        {
            _depth++;
            CheckDepth();
            _depth--;
        }
        WriteRaw("[]"u8);
    }

    /// <summary>Writes <c>]</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteEndArray()
    {
        _depth--;
        WriteByte((byte)']');
    }

    /// <summary>Writes a property name and its colon (<c>"name":</c>), escaped.</summary>
    public void WritePropertyName(scoped ReadOnlySpan<char> name)
    {
        WriteString(name);
        WriteByte((byte)':');
    }

    /// <summary>Writes a property name given in UTF-8 and its colon (<c>"name":</c>), escaped.</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Name"/> is not valid UTF-8.</exception>
    public void WritePropertyName(scoped ReadOnlySpan<byte> utf8Name)
    {
        WriteString(utf8Name);
        WriteByte((byte)':');
    }

    // ------------------------------------------------------------------ literals and numbers

    /// <summary>Writes <c>null</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNull() => WriteRaw("null"u8);

    /// <summary>Writes <c>true</c> or <c>false</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteBoolean(bool value)
    {
        int position = _position;
        if (_buffer.Length - position < sizeof(ulong))
        {
            WriteRaw(value ? "true"u8 : "false"u8);
            return;
        }
        // Without a branch, which random values would mispredict: 8 bytes, of which 4 or 5 count.
        BinaryPrimitives.WriteUInt64LittleEndian(_buffer.Slice(position), value ? 0x65757274UL : 0x65736C6166UL);
        _position = position + (value ? 4 : 5);
    }

    /// <summary>Writes an integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNumber(int value)
    {
        int position = _position;
        if (_buffer.Length - position < 11)
        {
            position = Grow(11);
        }
        Utf8Formatter.TryFormat(value, _buffer.Slice(position), out int written);
        _position = position + written;
    }

    /// <summary>Writes an integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNumber(uint value)
    {
        int position = _position;
        if (_buffer.Length - position < 10)
        {
            position = Grow(10);
        }
        Utf8Formatter.TryFormat(value, _buffer.Slice(position), out int written);
        _position = position + written;
    }

    /// <summary>Writes an integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNumber(long value)
    {
        int position = _position;
        if (_buffer.Length - position < 20)
        {
            position = Grow(20);
        }
        if (ByteMask.HasShuffle && (ulong)value >= ValueFormatter.LongInteger)
        {
            // Identifiers and timestamps; negative numbers too, once cast.
            _position = position + ValueFormatter.WriteLong(value, _buffer.Slice(position));
            return;
        }
        Utf8Formatter.TryFormat(value, _buffer.Slice(position), out int written);
        _position = position + written;
    }

    /// <summary>Writes an integer.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteNumber(ulong value)
    {
        int position = _position;
        if (_buffer.Length - position < 20)
        {
            position = Grow(20);
        }
        if (ByteMask.HasShuffle && value >= ValueFormatter.LongInteger)
        {
            // Identifiers and timestamps.
            _position = position + ValueFormatter.WriteLong(value, _buffer.Slice(position));
            return;
        }
        Utf8Formatter.TryFormat(value, _buffer.Slice(position), out int written);
        _position = position + written;
    }

    /// <summary>Writes a number in its shortest form that parses back to the same <see cref="double"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is NaN or infinite: JSON has no such numbers.</exception>
    public void WriteNumber(double value)
    {
        if (!double.IsFinite(value))
        {
            ThrowNotFinite(nameof(value));
        }
        int position = _position;
        if (_buffer.Length - position < DoubleFormatter.BufferLength)
        {
            position = Grow(DoubleFormatter.BufferLength);
        }
        _position = position + DoubleFormatter.Format(value, _buffer.Slice(position));
    }

    /// <summary>
    /// Writes a double of a parsed document so that it parses back as a double: the shortest form, with <c>.0</c> when that
    /// form is an integer (<c>1.0</c>, <c>-0.0</c>, <c>1E+16</c> in full), which would otherwise parse back as an
    /// integer and lose the sign of <c>-0.0</c>. The tape holds finite doubles only.
    /// </summary>
    internal void WriteDocumentDouble(double value)
    {
        if (_buffer.Length - _position < DoubleFormatter.BufferLength)
        {
            Grow(DoubleFormatter.BufferLength);
        }
        Span<byte> span = _buffer.Slice(_position);
        int length = DoubleFormatter.Format(value, span);
        if (span.Slice(0, length).IndexOfAny((byte)'.', (byte)'E') < 0)
        {
            // At most 18 characters (17 digits and a sign) in a buffer of BufferLength: room for two more.
            span[length] = (byte)'.';
            span[length + 1] = (byte)'0';
            length += 2;
        }
        _position += length;
    }

    /// <summary>Writes a number in its shortest form that parses back to the same <see cref="float"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is NaN or infinite: JSON has no such numbers.</exception>
    public void WriteNumber(float value)
    {
        if (!float.IsFinite(value))
        {
            ThrowNotFinite(nameof(value));
        }
        int position = _position;
        if (_buffer.Length - position < DoubleFormatter.BufferLength)
        {
            position = Grow(DoubleFormatter.BufferLength);
        }
        _position = position + DoubleFormatter.Format(value, _buffer.Slice(position));
    }

    /// <summary>Writes a decimal with its scale (<c>12.50</c> stays <c>12.50</c>).</summary>
    public void WriteNumber(decimal value)
    {
        if (_buffer.Length - _position < 32)
        {
            Grow(32);
        }
        if (_buffer.Length - _position >= ValueFormatter.Room)
        {
            int length = ValueFormatter.TryWrite(value, _buffer.Slice(_position));
            if (length != 0)
            {
                _position += length;
                return;
            }
        }
        Utf8Formatter.TryFormat(value, _buffer.Slice(_position), out int written);
        _position += written;
    }

    // ------------------------------------------------------------------ strings

    /// <summary>Writes a string, escaped, or <c>null</c>.</summary>
    /// <remarks>A lone surrogate, which UTF-8 cannot encode, is written as U+FFFD, as System.Text.Json writes it.</remarks>
    public void WriteString(string? value)
    {
        if (value is null)
        {
            WriteNull();
            return;
        }
        WriteText(value.AsSpan());
    }

    /// <summary>Writes a string, escaped.</summary>
    /// <remarks>A lone surrogate, which UTF-8 cannot encode, is written as U+FFFD, as System.Text.Json writes it.</remarks>
    // Never inlined, where the one that takes a string may be: the generated code of a type with many strings calls this one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void WriteString(scoped ReadOnlySpan<char> value) => WriteText(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteText(scoped ReadOnlySpan<char> value)
    {
        // The exact size of an ASCII string without escapes, with its quotes; other text grows the buffer as it is
        // transcoded (WriteUtf16). Reserving the worst case (3 bytes per UTF-16 unit) would ask a bounded output for
        // three times the room, and leave a reused buffer three times too large.
        if ((long)value.Length + 2 > _buffer.Length - _position && value.Length <= 1 << 24)
        {
            Grow(value.Length + 2);
        }
        if (_escapeHtml)
        {
            WriteHtmlString(value);
            return;
        }
        int written = JsonStringWriter.TryWriteAscii<MinimalEscapes>(value, _buffer.Slice(_position));
        if (written != 0)
        {
            _position += written;
            return;
        }
        WriteMixedString<MinimalEscapes>(value);
    }

    // Not where the other escaping is, whose code it would double.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteHtmlString(scoped ReadOnlySpan<char> value)
    {
        int written = JsonStringWriter.TryWriteAscii<HtmlEscapes>(value, _buffer.Slice(_position));
        if (written != 0)
        {
            _position += written;
            return;
        }
        WriteMixedString<HtmlEscapes>(value);
    }

    /// <summary>A string with escapes or text beyond ASCII, or one so large that the output gets it in parts.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteMixedString<TEscapes>(scoped ReadOnlySpan<char> value)
        where TEscapes : struct
    {
        WriteByte((byte)'"');
        bool inOnePass = Utf16Text.IsSupported;
        while (!value.IsEmpty)
        {
            if (inOnePass)
            {
                value = value.Slice(Utf16Text.Write<TEscapes>(value, _buffer.Slice(_position), out int written));
                _position += written;
                if (value.IsEmpty)
                {
                    break;
                }
                if (value.Length >= 64 && _buffer.Length - _position < 64)
                {
                    Grow((int)Math.Min(value.Length, 1 << 20)); // it stopped for lack of room
                    continue;
                }
            }
            int special = value.IndexOfAny(typeof(TEscapes) == typeof(HtmlEscapes) ? Escaping.Utf16Html : Escaping.Utf16);
            if (special < 0)
            {
                WriteUtf16(value);
                break;
            }
            if (special != 0)
            {
                WriteUtf16(value.Slice(0, special));
                inOnePass = false; // it stopped at a character that is not its own, and more of them are likely
            }
            WriteEscape(value[special]);
            value = value.Slice(special + 1);
        }
        WriteByte((byte)'"');
    }

    /// <summary>Writes a string given in UTF-8, escaped.</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Value"/> is not valid UTF-8.</exception>
    public void WriteString(scoped ReadOnlySpan<byte> utf8Value)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            if ((long)utf8Value.Length + 2 > _buffer.Length - _position && utf8Value.Length <= 1 << 24)
            {
                Grow(utf8Value.Length + 2);
            }
            int written = _escapeHtml ? Utf8StringWriter.TryCopy<HtmlEscapes>(utf8Value, _buffer.Slice(_position), out bool isAscii)
                : Utf8StringWriter.TryCopy<MinimalEscapes>(utf8Value, _buffer.Slice(_position), out isAscii);
            if (written != 0 && (isAscii || Utf8Validation.IsValid(utf8Value)))
            {
                _position += written;
                return;
            }
        }
        if (!Utf8Validation.IsValid(utf8Value))
        {
            ThrowInvalidUtf8(nameof(utf8Value));
        }
        WriteValidUtf8String(utf8Value);
    }

    /// <summary>Writes a one-character string (a surrogate, invalid alone, as U+FFFD).</summary>
    public void WriteString(char value) => WriteString(new ReadOnlySpan<char>(in value));

    /// <summary>Writes a <see cref="Guid"/> as a string (<c>"D"</c> format, as System.Text.Json).</summary>
    public void WriteString(Guid value)
    {
        Span<byte> span = Reserve(38);
        span[0] = (byte)'"';
        Utf8Formatter.TryFormat(value, span.Slice(1), out int written, 'D');
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    /// <summary>Writes a <see cref="DateTime"/> in ISO 8601 (round-trip format, trailing zeros of the fraction dropped, as System.Text.Json).</summary>
    public void WriteString(DateTime value)
    {
        Span<byte> span = Reserve(35);
        span[0] = (byte)'"';
        if (value.Kind != DateTimeKind.Local && span.Length > ValueFormatter.Room)
        {
            int length = ValueFormatter.Write(value, span.Slice(1));
            span[1 + length] = (byte)'"';
            _position += length + 2;
            return;
        }
        value.TryFormat(span.Slice(1), out int written, "O", CultureInfo.InvariantCulture);
        written = Iso8601.TrimFraction(span.Slice(1, written));
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    /// <summary>Writes a <see cref="DateTimeOffset"/> in ISO 8601 (round-trip format, trailing zeros of the fraction dropped, as System.Text.Json).</summary>
    public void WriteString(DateTimeOffset value)
    {
        Span<byte> span = Reserve(35);
        span[0] = (byte)'"';
        if (span.Length > ValueFormatter.Room)
        {
            int length = ValueFormatter.Write(value, span.Slice(1));
            span[1 + length] = (byte)'"';
            _position += length + 2;
            return;
        }
        value.TryFormat(span.Slice(1), out int written, "O", CultureInfo.InvariantCulture);
        written = Iso8601.TrimFraction(span.Slice(1, written));
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    /// <summary>Writes a <see cref="DateOnly"/> as <c>"yyyy-MM-dd"</c>.</summary>
    public void WriteString(DateOnly value)
    {
        Span<byte> span = Reserve(12);
        span[0] = (byte)'"';
        value.TryFormat(span.Slice(1), out int written, "O", CultureInfo.InvariantCulture);
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    /// <summary>Writes a <see cref="TimeOnly"/> as <c>"HH:mm:ss[.fffffff]"</c> (as System.Text.Json).</summary>
    public void WriteString(TimeOnly value) => WriteString(value.ToTimeSpan());

    /// <summary>Writes a <see cref="TimeSpan"/> in the constant format, <c>"[-][d.]hh:mm:ss[.fffffff]"</c> (as System.Text.Json).</summary>
    public void WriteString(TimeSpan value)
    {
        Span<byte> span = Reserve(28);
        span[0] = (byte)'"';
        Utf8Formatter.TryFormat(value, span.Slice(1), out int written, 'c');
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    /// <summary>Writes the original string of a <see cref="Uri"/>, or <c>null</c>.</summary>
    public void WriteString(Uri? value)
    {
        if (value is null)
        {
            WriteNull();
            return;
        }
        WriteString(value.OriginalString);
    }

    /// <summary>Writes bytes as a Base64 string (standard alphabet, with padding).</summary>
    public void WriteBase64String(scoped ReadOnlySpan<byte> bytes)
    {
        int length = Base64.GetMaxEncodedToUtf8Length(bytes.Length);
        Span<byte> span = Reserve(length + 2);
        span[0] = (byte)'"';
        Base64.EncodeToUtf8(bytes, span.Slice(1), out _, out int written);
        span[1 + written] = (byte)'"';
        _position += written + 2;
    }

    // ------------------------------------------------------------------ internals

    /// <summary>Writes a string that is valid UTF-8 (from a parsed document), escaped.</summary>
    private void WriteValidUtf8String(scoped ReadOnlySpan<byte> value)
    {
        if (_escapeHtml)
        {
            WriteValidUtf8String<HtmlEscapes>(value);
        }
        else
        {
            WriteValidUtf8String<MinimalEscapes>(value);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteValidUtf8String<TEscapes>(scoped ReadOnlySpan<byte> value)
        where TEscapes : struct
    {
        WriteByte((byte)'"');
        if (Vector128.IsHardwareAccelerated)
        {
            value = value.Slice(Vector256.IsHardwareAccelerated ? WriteBlocks<TEscapes>(value)
                : AdvSimd.Arm64.IsSupported && typeof(TEscapes) != typeof(HtmlEscapes) ? WriteEscapedBlocks(value)
                : WriteBlocks128<TEscapes>(value));
        }
        while (true)
        {
            int special = value.IndexOfAny(typeof(TEscapes) == typeof(HtmlEscapes) ? Escaping.Utf8Html : Escaping.Utf8);
            if (special < 0)
            {
                WriteRaw(value);
                break;
            }
            WriteRaw(value.Slice(0, special));
            value = value.Slice(special + WriteEscapeAt<TEscapes>(value, special));
        }
        WriteByte((byte)'"');
    }

    /// <summary>Writes a string 32 bytes at a time, escaped.</summary>
    /// <returns>The bytes done: less than 32 are left.</returns>
    private int WriteBlocks<TEscapes>(scoped ReadOnlySpan<byte> text)
        where TEscapes : struct
    {
        int read = 0;
        while (text.Length - read >= 32)
        {
            Span<byte> span = Reserve(32);
            int copied = 0;
            uint special;
            do
            {
                Vector256<byte> bytes = Vector256.Create(text.Slice(read, 32));
                bytes.CopyTo(span.Slice(copied));
                special = Utf8StringWriter.Escaped(bytes).ExtractMostSignificantBits();
                if (typeof(TEscapes) == typeof(HtmlEscapes))
                {
                    special |= Utf8StringWriter.Html(bytes).ExtractMostSignificantBits();
                }
                int plain = special == 0 ? 32 : BitOperations.TrailingZeroCount(special);
                copied += plain;
                read += plain;
            }
            while (special == 0 && text.Length - read >= 32 && span.Length - copied >= 32);
            _position += copied;
            if (special != 0)
            {
                read += WriteEscapeAt<TEscapes>(text, read);
            }
        }
        return read;
    }

    /// <summary><see cref="WriteBlocks"/> for the CPUs that have no such registers, 16 bytes at a time.</summary>
    /// <returns>The bytes done: less than 16 are left.</returns>
    private int WriteBlocks128<TEscapes>(scoped ReadOnlySpan<byte> text)
        where TEscapes : struct
    {
        int read = 0;
        while (text.Length - read >= 16)
        {
            Span<byte> span = Reserve(16);
            int copied = 0, plain;
            do
            {
                plain = Utf8StringWriter.CopyPlain<TEscapes>(text.Slice(read, 16), span.Slice(copied, 16));
                copied += plain;
                read += plain;
            }
            while (plain == 16 && text.Length - read >= 16 && span.Length - copied >= 16);
            _position += copied;
            if (plain != 16)
            {
                read += WriteEscapeAt<TEscapes>(text, read);
            }
        }
        return read;
    }

    /// <summary>Writes a string that has something to escape 16 bytes at a time, with NEON.</summary>
    /// <returns>The bytes done: all of them.</returns>
    private int WriteEscapedBlocks(scoped ReadOnlySpan<byte> text)
    {
        int read = 0;
        while (read < text.Length)
        {
            Span<byte> span = Reserve(32);
            int copied = 0, left, done;
            do
            {
                left = Math.Min(text.Length - read, 16);
                Vector128<byte> bytes = left == 16 ? Vector128.Create(text.Slice(read, 16))
                    : Vector128.ConditionalSelect(Vector128.LessThan(Vector128<byte>.Indices, Vector128.Create((byte)left)), Utf8StringWriter.LoadLast(text, left), Vector128.Create((byte)'a'));
                done = Utf8StringWriter.WriteEscaped(bytes, span.Slice(copied, 32), out int written);
                if (done == 16)
                {
                    written -= 16 - left;   // the letters that complete the last bytes
                    done = left;
                }
                copied += written;
                read += done;
            }
            while (done == 16 && read < text.Length && span.Length - copied >= 32);
            _position += copied;
            if (done < left)
            {
                read += WriteEscapeAt<MinimalEscapes>(text, read);
            }
        }
        return read;
    }

    /// <summary>Escapes the character at <paramref name="at"/>, one of <see cref="Escaping.Utf8"/> or <see cref="Escaping.Utf8Html"/>.</summary>
    /// <returns>The bytes read.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int WriteEscapeAt<TEscapes>(scoped ReadOnlySpan<byte> text, int at)
        where TEscapes : struct
    {
        byte b = text[at];
        if (typeof(TEscapes) != typeof(HtmlEscapes) || b != 0xE2)
        {
            WriteEscape((char)b);
            return 1;
        }
        // U+2028 and U+2029 (E2 80 A8, E2 80 A9) are escaped, the other characters copied.
        if (text.Length > at + 2 && text[at + 1] == 0x80 && text[at + 2] is 0xA8 or 0xA9)
        {
            WriteEscape(text[at + 2] == 0xA8 ? '\u2028' : '\u2029');
            return 3;
        }
        WriteByte(b);
        return 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteByte(byte value)
    {
        int position = _position;
        if (position >= _buffer.Length)
        {
            position = Grow(1);
        }
        _buffer[position] = value;
        _position = position + 1;
    }

    /// <summary>At least <paramref name="count"/> free bytes at the current position.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> Reserve(int count)
    {
        if (count > _buffer.Length - _position)
        {
            Grow(count);
        }
        return _buffer.Slice(_position);
    }

    /// <summary>Transcodes text without characters to escape (lone surrogates become U+FFFD).</summary>
    private void WriteUtf16(scoped ReadOnlySpan<char> text)
    {
        while (true)
        {
            OperationStatus status = Utf8.FromUtf16(text, _buffer.Slice(_position), out int read, out int written, replaceInvalidSequences: true);
            _position += written;
            if (status == OperationStatus.Done)
            {
                return;
            }
            // Destination too small (text beyond ASCII, or a string beyond the first reservation): room for the rest if
            // it is ASCII, at most 1 MiB at a time, and for one more character at least.
            text = text.Slice(read);
            Grow((int)Math.Min(text.Length, 1 << 20) + 4);
        }
    }

    private void WriteEscape(char c)
    {
        Span<byte> span = Reserve(6);
        byte shortForm = Escaping.ShortForm(c);
        span[0] = (byte)'\\';
        if (shortForm != 0)
        {
            span[1] = shortForm;
            _position += 2;
            return;
        }
        // Control characters (and with EscapeHtml: <, >, &, ', U+2028, U+2029): \uXXXX, uppercase hex as
        // System.Text.Json writes it.
        span[1] = (byte)'u';
        span[2] = "0123456789ABCDEF"u8[c >> 12];
        span[3] = "0123456789ABCDEF"u8[(c >> 8) & 0xF];
        span[4] = "0123456789ABCDEF"u8[(c >> 4) & 0xF];
        span[5] = "0123456789ABCDEF"u8[c & 0xF];
        _position += 6;
    }

    /// <summary>Makes room for at least <paramref name="count"/> bytes after the current position, which may change.</summary>
    /// <returns>The position.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int Grow(int count)
    {
        if (_owner is not null)
        {
            _buffer = _owner.Grow(_buffer.Slice(0, _position), count);
            return _position;
        }
        if (_output is null)
        {
            ThrowNotInitialized();
        }
        if (_position != 0)
        {
            _output.Advance(_position);
            _position = 0;
        }
        _buffer = _output.GetSpan(Math.Max(count, MinimumChunk));
        if (_buffer.Length < count)
        {
            ThrowBufferWriterTooSmall();
        }
        return _position;
    }

    /// <summary>
    /// Past <see cref="StackCheckDepth"/> (or the maximum, if lower): throws if the depth exceeds the maximum or if the
    /// thread is short of stack. Generated code calls itself once per level of a type that contains itself, and a
    /// stack overflow ends the process, where this exception can be caught.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private readonly void CheckDepth()
    {
        if (_depth > _maxDepth)
        {
            ThrowDepthExceeded();
        }
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw new SimdJsonException(SimdJsonError.DepthExceeded, null,
                $"The object graph is too deep for the stack of the current thread (depth {_depth}), which usually means that it has a cycle.");
        }
    }

    [DoesNotReturn]
    private readonly void ThrowDepthExceeded()
    {
        if (_maxDepth == 0)
        {
            ThrowNotInitialized(); // a default writer: no output, and no depth allowed
        }
        throw new SimdJsonException(SimdJsonError.DepthExceeded, null,
            $"The object graph is deeper than the maximum depth of {_maxDepth}, which usually means that it has a cycle.");
    }

    [DoesNotReturn]
    private static void ThrowNotFinite(string paramName) =>
        throw new ArgumentException("NaN and infinities are not valid JSON numbers.", paramName);

    [DoesNotReturn]
    private static void ThrowInvalidUtf8(string paramName) =>
        throw new ArgumentException("The bytes are not valid UTF-8.", paramName);

    [DoesNotReturn]
    private static void ThrowNotInitialized() =>
        throw new InvalidOperationException("The writer is not initialized: create it with an IBufferWriter<byte>.");

    [DoesNotReturn]
    private static void ThrowBufferWriterTooSmall() =>
        throw new InvalidOperationException("The IBufferWriter<byte> returned a span smaller than requested.");
}
