using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Unicode;
using SimdJson.Internal;

[module: SkipLocalsInit]

namespace SimdJson;

/// <summary>
/// Reusable SIMD JSON parser (simdjson algorithms: SIMD structural indexing + tape construction).
/// </summary>
/// <remarks>
/// <para>
/// The parser owns every buffer it needs. They grow to fit the largest document seen and are then reused, so
/// parsing allocates nothing in steady state (call <see cref="EnsureCapacity"/> to pre-size them).
/// </para>
/// <para>
/// The <see cref="SimdJsonDocument"/> returned by <see cref="Parse(ReadOnlySpan{byte})"/> belongs to the parser and is
/// overwritten by the next parse: elements obtained from a previous parse throw <see cref="InvalidOperationException"/>.
/// A parser is not thread-safe: use one parser per thread.
/// </para>
/// </remarks>
public sealed unsafe class SimdJsonParser
{
    /// <summary>Default maximum nesting depth.</summary>
    public const int DefaultMaxDepth = 1024;

    /// <summary>Largest input accepted, in bytes.</summary>
    public const int MaxInputLength = int.MaxValue / 2;

    private const int StructuralSlack = 80;  // speculative writes of the flattening loop
    private const int StringSlack = 128;     // vector stores past the end of the last string

    private static readonly SimdJsonImplementation s_best = DetectBest();

    private readonly SimdJsonImplementation _implementation;
    private readonly int _maxDepth;
    private readonly ulong[] _open;
    private readonly SimdJsonDocument _document;

    private uint[] _structurals = [];
    private byte[] _scratch = [];
    private int _capacity;

    /// <summary>Creates a parser using the fastest kernel available.</summary>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays.</param>
    public SimdJsonParser(int maxDepth = DefaultMaxDepth)
        : this(SimdJsonImplementation.Auto, maxDepth)
    {
    }

    /// <summary>Creates a parser using a specific stage-1 kernel.</summary>
    /// <param name="implementation">Kernel to use; <see cref="SimdJsonImplementation.Auto"/> picks the fastest.</param>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays.</param>
    /// <exception cref="PlatformNotSupportedException">The CPU does not support the requested kernel.</exception>
    public SimdJsonParser(SimdJsonImplementation implementation, int maxDepth = DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        if (implementation == SimdJsonImplementation.Auto)
        {
            implementation = s_best;
        }
        else if (!IsSupported(implementation))
        {
            throw new PlatformNotSupportedException($"The {implementation} kernel is not supported on this CPU.");
        }

        _implementation = implementation;
        _maxDepth = maxDepth;
        _open = GC.AllocateUninitializedArray<ulong>(maxDepth, pinned: true);
        _document = new SimdJsonDocument();
    }

    /// <summary>The fastest kernel supported by the current CPU.</summary>
    public static SimdJsonImplementation BestImplementation => s_best;

    /// <summary>The kernel used by this parser.</summary>
    public SimdJsonImplementation Implementation => _implementation;

    /// <summary>Maximum nesting depth.</summary>
    public int MaxDepth => _maxDepth;

    /// <summary>Largest input length the current buffers can handle without growing.</summary>
    public int Capacity => _capacity;

    /// <summary>Whether a kernel can run on the current CPU.</summary>
    public static bool IsSupported(SimdJsonImplementation implementation) => implementation switch
    {
        SimdJsonImplementation.Auto or SimdJsonImplementation.Scalar => true,
        SimdJsonImplementation.Vector128 => Vector128Classifier.IsSupported,
        SimdJsonImplementation.Avx2 => Avx2Classifier.IsSupported,
        SimdJsonImplementation.Avx512 => Avx512Classifier.IsSupported,
        _ => false,
    };

    /// <summary>
    /// Pre-allocates the buffers for documents up to <paramref name="maxLength"/> bytes, so that parsing them never allocates.
    /// </summary>
    public void EnsureCapacity(int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxLength, MaxInputLength);
        if (maxLength > _capacity)
        {
            Grow(maxLength, exact: true);
        }
    }

    /// <summary>Parses a UTF-8 JSON document.</summary>
    /// <returns>The parser's document, valid until the next call on this parser.</returns>
    /// <exception cref="SimdJsonException">The input is not valid JSON.</exception>
    public SimdJsonDocument Parse(ReadOnlySpan<byte> utf8Json)
    {
        SimdJsonError error = TryParse(utf8Json, out SimdJsonDocument document);
        if (error != SimdJsonError.None)
        {
            ThrowParseError(error);
        }
        return document;
    }

    /// <summary>Parses a UTF-8 JSON document without throwing.</summary>
    /// <param name="utf8Json">The JSON text (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="document">The parser's document, valid until the next call on this parser.</param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryParse(ReadOnlySpan<byte> utf8Json, out SimdJsonDocument document)
    {
        document = _document;
        _document.Invalidate();

        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json[3..];
        }

        int len = utf8Json.Length;
        if (len == 0)
        {
            return SimdJsonError.Empty;
        }
        if (len > MaxInputLength)
        {
            return SimdJsonError.Capacity;
        }
        if (len > _capacity)
        {
            Grow(len, exact: false);
        }

        fixed (byte* buf = utf8Json)
        {
            uint* structurals = (uint*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_structurals));
            int n;
            SimdJsonError error = _implementation switch
            {
                SimdJsonImplementation.Avx512 => Stage1.Run(new Avx512Classifier(), buf, len, structurals, out n),
                SimdJsonImplementation.Avx2 => Stage1.Run(new Avx2Classifier(), buf, len, structurals, out n),
                SimdJsonImplementation.Vector128 => Stage1.Run(new Vector128Classifier(), buf, len, structurals, out n),
                _ => Stage1.Run(new ScalarClassifier(Utf8.IsValid(utf8Json)), buf, len, structurals, out n),
            };
            if (error != SimdJsonError.None)
            {
                return error;
            }

            byte first = buf[structurals[0]];
            if (first != (byte)'{' && first != (byte)'[')
            {
                // Root scalar: stage 2 parses it from a copy padded with spaces.
                int needed = len - (int)structurals[0] + 64;
                if (_scratch.Length < needed)
                {
                    _scratch = GC.AllocateUninitializedArray<byte>(Math.Max(needed, 256), pinned: true);
                }
            }

            Stage2Buffers buffers;
            buffers.Structurals = structurals;
            buffers.Tape = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_document.Tape));
            buffers.Strings = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_document.Strings));
            buffers.Open = (ulong*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_open));
            buffers.MaxDepth = _maxDepth;
            buffers.Scratch = (byte*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(_scratch));
            buffers.ScratchLength = _scratch.Length;

            error = TapeBuilder.Build(buf, len, n, in buffers, out int tapeLength);
            if (error != SimdJsonError.None)
            {
                return error;
            }

            _document.SetParsed(tapeLength);
            return SimdJsonError.None;
        }
    }

    private void Grow(int len, bool exact)
    {
        // Grow by 1.5x at least so that slowly increasing sizes do not reallocate on every parse.
        long target = exact ? len : Math.Max(len, Math.Min((long)_capacity * 3 / 2, MaxInputLength));
        int capacity = (int)target;

        // Structurals: at most one per input byte, plus slack.
        _structurals = GC.AllocateUninitializedArray<uint>(capacity + StructuralSlack, pinned: true);

        // Tape: count (words - bytes) per token: brackets 0, ',' and ':' -1, strings <= -1, literals <= -3,
        // numbers <= +1. In an array of k elements the k-1 commas offset the elements, so a container (closed or
        // interrupted by an error) adds at most +1; with the 2 root words, a document needs at most len + 3 words
        // (the bound simdjson uses).
        // Strings: a string of k input bytes (quotes included) followed by a separator produces at most k + 2 bytes
        // (4-byte length + content): bounded by 4/3 of the input, plus vector-store slack.
        long tapeLength = (long)capacity + 64;
        long stringsLength = (long)capacity + capacity / 3 + StringSlack;
        if (tapeLength > Array.MaxLength || stringsLength > Array.MaxLength)
        {
            throw new SimdJsonException(SimdJsonError.Capacity);
        }
        _document.Resize((int)tapeLength, (int)stringsLength);
        _capacity = capacity;
    }

    private static SimdJsonImplementation DetectBest()
    {
        if (Avx512Classifier.IsSupported)
        {
            return SimdJsonImplementation.Avx512;
        }
        if (Avx2Classifier.IsSupported)
        {
            return SimdJsonImplementation.Avx2;
        }
        if (Vector128Classifier.IsSupported)
        {
            return SimdJsonImplementation.Vector128;
        }
        return SimdJsonImplementation.Scalar;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowParseError(SimdJsonError error) => throw new SimdJsonException(error);
}
