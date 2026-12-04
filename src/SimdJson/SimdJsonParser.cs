using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using SimdJson.Internal;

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
/// The root element returned by <see cref="Parse(ReadOnlySpan{byte})"/> reads the parser's buffers, which the next parse
/// overwrites, successful or not: elements, enumerators and readers obtained from a previous parse throw
/// <see cref="InvalidOperationException"/>. A parser is not thread-safe: use one parser per thread.
/// </para>
/// </remarks>
public sealed class SimdJsonParser
{
    /// <summary>Default maximum nesting depth.</summary>
    public const int DefaultMaxDepth = 1024;

    /// <summary>Largest input accepted, in bytes (2^30 - 1). Internal: stated in the docs instead of baked into callers.</summary>
    internal const int MaxInputLength = int.MaxValue / 2;

    private const int StringSlack = 128;  // vector stores past the end of the last string
    private const int TapeSlack = 8;      // one speculative word after a literal, plus margin

    /// <summary>
    /// Documents with fewer structurals parse their numbers in place without sampling them (<see cref="ManyNumbers"/>):
    /// they hold at most 31 numbers, which gain 0% to 7% from a batch, while the sampling reads about 60 structurals
    /// (some twice) and costs a small document about 18% (35 ns of a 480-byte JSONBench document with 61 structurals).
    /// </summary>
    private const int MinBatchStructurals = 64;

    private static readonly SimdJsonImplementation s_best = DetectBest();

    private readonly SimdJsonImplementation _implementation;
    private readonly bool _numberBatches; // numbers parsed eight at a time after the tape builder
    private readonly bool _avx512Batches; // with NumberBatch (AVX-512 VBMI) rather than NumberBatchAvx2
    private readonly int _maxDepth;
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

    /// <summary>Creates a parser using a specific stage-1 kernel (tests and benchmarks).</summary>
    /// <param name="implementation">Kernel to use; <see cref="SimdJsonImplementation.Auto"/> picks the fastest.</param>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays.</param>
    /// <exception cref="PlatformNotSupportedException">The CPU does not support the requested kernel.</exception>
    internal SimdJsonParser(SimdJsonImplementation implementation, int maxDepth = DefaultMaxDepth)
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
        _numberBatches = (implementation is SimdJsonImplementation.Avx512 or SimdJsonImplementation.Avx2) && NumberBatchAvx2.IsSupported;
        _avx512Batches = implementation == SimdJsonImplementation.Avx512 && NumberBatch.IsSupported;
        _maxDepth = maxDepth;
        _document = new SimdJsonDocument();
    }

    /// <summary>The fastest kernel supported by the current CPU.</summary>
    internal static SimdJsonImplementation BestImplementation => s_best;

    /// <summary>The kernel used by this parser.</summary>
    internal SimdJsonImplementation Implementation => _implementation;

    /// <summary>Maximum nesting depth.</summary>
    public int MaxDepth => _maxDepth;

    /// <summary>The tape and string buffers of the last parse (tests).</summary>
    internal SimdJsonDocument Document => _document;

    /// <summary>Whether a kernel can run on the current CPU.</summary>
    internal static bool IsSupported(SimdJsonImplementation implementation) => implementation switch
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
    /// <param name="maxLength">Largest document to parse without allocating, in bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxLength"/> is negative or larger than the largest input accepted (2^30 - 1 bytes).
    /// </exception>
    public void EnsureCapacity(int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxLength, MaxInputLength);
        if (maxLength > _capacity)
        {
            Grow(maxLength, exact: true);
        }
        // Worst case for the tape: every byte a structural (see TryParse).
        _document.EnsureTape(maxLength + 3 + TapeSlack, exact: true);
    }

    /// <summary>Parses a UTF-8 JSON document.</summary>
    /// <param name="utf8Json">The JSON text, at most 2^30 - 1 bytes (a leading UTF-8 byte order mark is skipped).</param>
    /// <returns>The root value, valid until the next parse on this parser.</returns>
    /// <exception cref="SimdJsonException">The input is not valid JSON.</exception>
    public SimdJsonElement Parse(ReadOnlySpan<byte> utf8Json)
    {
        SimdJsonError error = TryParse(utf8Json, out SimdJsonElement root);
        if (error != SimdJsonError.None)
        {
            ThrowParseError(error);
        }
        return root;
    }

    /// <summary>Parses a UTF-8 JSON document without throwing.</summary>
    /// <param name="utf8Json">The JSON text, at most 2^30 - 1 bytes (a leading UTF-8 byte order mark is skipped).</param>
    /// <param name="root">
    /// The root value, valid until the next parse on this parser; <c>default</c> when the parse fails (its
    /// <see cref="SimdJsonElement.ValueKind"/> is <see cref="SimdJsonValueKind.Undefined"/>).
    /// </param>
    /// <returns><see cref="SimdJsonError.None"/> on success, the error code otherwise.</returns>
    public SimdJsonError TryParse(ReadOnlySpan<byte> utf8Json, out SimdJsonElement root)
    {
        root = default;
        _document.Invalidate();

        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        int len = utf8Json.Length;
        if (len == 0)
        {
            return SimdJsonError.Empty;
        }
        if (len > MaxInputLength)
        {
            return SimdJsonError.InputTooLarge;
        }
        if (len > _capacity)
        {
            Grow(len, exact: false);
        }

        int n;
        SimdJsonError error = _implementation switch
        {
            SimdJsonImplementation.Avx512 => Stage1.Run<Avx512Classifier>(utf8Json, _structurals, out n),
            SimdJsonImplementation.Avx2 => Stage1.Run<Avx2Classifier>(utf8Json, _structurals, out n),
            SimdJsonImplementation.Vector128 => Stage1.Run<Vector128Classifier>(utf8Json, _structurals, out n),
            _ => Stage1.Run<ScalarClassifier>(utf8Json, _structurals, out n),
        };
        if (error != SimdJsonError.None)
        {
            return error;
        }

        // Tape: each structural produces at most 2 words (numbers), plus the 2 root words; a document never
        // needs more than len + 3 words either (see Grow). Sizing it after stage 1 keeps it small for documents
        // made mostly of strings.
        _document.EnsureTape((int)Math.Min((long)len + 3, 2L * n + 2) + TapeSlack, exact: false);

        uint[] idx = _structurals;
        int tapeLength;
        byte first = utf8Json[(int)idx[0]];
        if (first == (byte)'{' || first == (byte)'[')
        {
            if (_numberBatches && n >= MinBatchStructurals && ManyNumbers(utf8Json, idx, n))
            {
                error = TapeBuilder.BuildDeferred(utf8Json, idx, n, _document.Tape, _document.Strings, _maxDepth, out TapeCounts counts);
                tapeLength = counts.TapeLength;
                if (error == SimdJsonError.None)
                {
                    if (counts.Numbers != 0)
                    {
                        error = _avx512Batches
                            ? NumberBatch.Parse(utf8Json, idx.AsSpan(0, 2 * counts.Numbers), _document.Tape)
                            : NumberBatchAvx2.Parse(utf8Json, idx.AsSpan(0, 2 * counts.Numbers), _document.Tape);
                    }
                }
                else
                {
                    // The numbers before the error were not checked, and the first error in document order may be one of
                    // them. Invalid documents only: redo stage 1 (the tape builder wrote into the index buffer) and the
                    // tape with numbers parsed in place, which reports exactly that first error.
                    _ = _implementation == SimdJsonImplementation.Avx512
                        ? Stage1.Run<Avx512Classifier>(utf8Json, _structurals, out n)
                        : Stage1.Run<Avx2Classifier>(utf8Json, _structurals, out n);
                    error = TapeBuilder.Build(utf8Json, idx, n, _document.Tape, _document.Strings, _maxDepth, out tapeLength);
                }
            }
            else
            {
                error = TapeBuilder.Build(utf8Json, idx, n, _document.Tape, _document.Strings, _maxDepth, out tapeLength);
            }
        }
        else
        {
            // Root scalar: parsed from a copy padded with spaces.
            int needed = len - (int)idx[0] + 64;
            if (_scratch.Length < needed)
            {
                _scratch = new byte[Math.Max(needed, 256)];
            }
            error = TapeBuilder.BuildScalarDocument(utf8Json, idx.AsSpan(0, n), _document.Tape, _document.Strings, _scratch, out tapeLength);
        }
        if (error != SimdJsonError.None)
        {
            return error;
        }

        _document.SetParsed(tapeLength);
        root = _document.Root;
        return SimdJsonError.None;
    }

    /// <summary>
    /// Whether numbers are dense enough for <see cref="NumberBatch"/>: at least one structural in six in three samples
    /// of 32 (at a quarter, half and three quarters of the document). Numbers scattered among strings are better parsed
    /// in place, while the tape builder has their bytes and their tape words in the L1 cache: the batch reads them again
    /// after the whole document (twitter and github_events lose 2% to 5% with it, mesh and canada gain 60% to 80%).
    /// </summary>
    private static bool ManyNumbers(ReadOnlySpan<byte> utf8Json, uint[] idx, int n)
    {
        const int Sample = 32;
        int sampled = 0, numbers = 0;
        for (int part = 1; part <= 3; part++)
        {
            int start = (int)((long)n * part / 4);
            int end = Math.Min(n, start + Sample);
            for (int i = start; i < end; i++)
            {
                byte c = utf8Json[(int)idx[i]];
                if ((uint)(c - '0') <= 9 || c == (byte)'-')
                {
                    numbers++;
                }
            }
            sampled += end - start;
        }
        return numbers * 6 >= sampled && numbers != 0;
    }

    private void Grow(int len, bool exact)
    {
        // Grow by 1.5x at least so that slowly increasing sizes do not reallocate on every parse.
        long target = exact ? len : Math.Max(len, Math.Min((long)_capacity * 3 / 2, MaxInputLength));
        int capacity = (int)target;

        // Structurals: at most one per input byte, plus the slack of the flattening step.
        _structurals = GC.AllocateUninitializedArray<uint>(capacity + Stage1.IndexSlack);

        // Tape (sized after stage 1): count (words - bytes) per token: brackets 0, ',' and ':' -1, strings <= -1,
        // literals <= -3, numbers <= +1. In an array of k elements the k-1 commas offset the elements, so a
        // container (closed or interrupted by an error) adds at most +1; with the 2 root words, a document needs
        // at most len + 3 words (the bound simdjson uses).
        // Strings: the unescaped content of a string is never longer than its input (escapes only shrink), and the
        // lengths live in the tape words: the input length is enough, plus vector-store slack (which also covers the
        // 4-byte length prefix of strings of 32 MiB or more: at most 32 of them in an input of up to 1 GiB).
        _document.EnsureStrings(capacity + StringSlack);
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
