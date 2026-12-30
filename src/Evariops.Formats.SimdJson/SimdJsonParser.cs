using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson;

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
/// <see cref="InvalidOperationException"/>. A parser is not thread-safe: use one for each operation in progress.
/// </para>
/// </remarks>
public sealed partial class SimdJsonParser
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

    /// <summary>
    /// Inputs of <see cref="ParseMany"/> whose stage 1 runs a branch-free choice (<see cref="BranchFree"/>) before the
    /// next one measures again how the blocks take its branch.
    /// </summary>
    private const int BranchFreeInputs = 15;

    private static readonly SimdJsonImplementation s_best = DetectBest();

    private readonly SimdJsonImplementation _implementation;
    private readonly bool _numberBatches; // numbers parsed eight at a time after the tape builder
    private readonly bool _avx512Batches; // with NumberBatch (AVX-512 VBMI) rather than NumberBatchAvx2
    private readonly NumberScratch? _numbers; // when there are batches, for the typed reads without a tape
    private readonly int _maxDepth;
    private readonly int _deserializeMaxDepth;
    private readonly SimdJsonDocument _document;

    private uint[] _structurals = [];
    private byte[] _chars = []; // the structural characters, for streams only (allocated by the first one that needs them): _chars[k] is the input byte at _structurals[k]
    private byte[] _scratch = [];
    private readonly InPlaceState _inPlace = new(); // for the documents whose strings stay where stage 1 copies them
    private bool _copied;      // whether the current input is one of them
    private int _capacity;
    private InPlaceRule _inPlaceRule;
    private bool _mayEscape;   // whether the current input may have a backslash
    private int _inputVersion; // changes with every input given to the parser: a stream checks that the structurals are still its own

    // The stage 1 of ParseMany with AVX-512 (see StreamStage1): the branches per block that the last measured input
    // took both ways, and the inputs left before the next measure.
    private bool _branchFreeEscapes;
    private bool _branchFreeDense;
    private int _branchFreeInputsLeft;

    /// <summary>Creates a parser using the fastest kernel available.</summary>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays (<see cref="MaxDepth"/>).</param>
    /// <param name="deserializeMaxDepth">Maximum nesting depth of typed reads (<see cref="DeserializeMaxDepth"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">A depth is less than 1.</exception>
    public SimdJsonParser(int maxDepth = DefaultMaxDepth, int deserializeMaxDepth = SimdJsonSerializer.DefaultMaxDepth)
        : this(SimdJsonImplementation.Auto, maxDepth, deserializeMaxDepth)
    {
    }

    /// <summary>Creates a parser using a specific stage-1 kernel (tests and benchmarks).</summary>
    /// <param name="implementation">Kernel to use; <see cref="SimdJsonImplementation.Auto"/> picks the fastest.</param>
    /// <param name="maxDepth">Maximum nesting depth of objects and arrays.</param>
    /// <param name="deserializeMaxDepth">Maximum nesting depth of typed reads.</param>
    /// <exception cref="PlatformNotSupportedException">The CPU does not support the requested kernel.</exception>
    internal SimdJsonParser(SimdJsonImplementation implementation, int maxDepth = DefaultMaxDepth,
        int deserializeMaxDepth = SimdJsonSerializer.DefaultMaxDepth)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(deserializeMaxDepth, 1);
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
        _numbers = _numberBatches ? new NumberScratch(_avx512Batches) : null;
        _inPlaceRule = RuleFor(implementation);
        _maxDepth = maxDepth;
        _deserializeMaxDepth = deserializeMaxDepth;
        _document = new SimdJsonDocument();
    }

    /// <summary>The fastest kernel supported by the current CPU.</summary>
    internal static SimdJsonImplementation BestImplementation => s_best;

    /// <summary>
    /// Whether plain parses may leave strings where stage 1 copies them (<see cref="TapeBuilder.BuildInPlace"/>), as
    /// <see cref="InPlaceRule"/> says. Tests and benchmarks set it: true for every document that has text, whatever the CPU.
    /// </summary>
    internal bool StringsInPlace
    {
        get => _inPlaceRule != InPlaceRule.Never;
        set => _inPlaceRule = value ? InPlaceRule.Text : InPlaceRule.Never;
    }

    /// <summary>The documents whose strings stay in place: what pays differs from a CPU to another.</summary>
    private enum InPlaceRule
    {
        /// <summary>None: the 128-bit and scalar kernels of x64, where it was not measured.</summary>
        Never,

        /// <summary>Those that have text (<see cref="HasText"/>): ARM64.</summary>
        Text,

        /// <summary>Those that are mostly text (<see cref="HasPlainText"/>): AVX2.</summary>
        PlainText,

        /// <summary>Those that are mostly text, with few escapes: AVX-512.</summary>
        UnescapedText,
    }

    private static InPlaceRule RuleFor(SimdJsonImplementation implementation)
        => AdvSimd.Arm64.IsSupported ? InPlaceRule.Text : implementation switch
        {
            SimdJsonImplementation.Avx512 => InPlaceRule.UnescapedText,
            SimdJsonImplementation.Avx2 => InPlaceRule.PlainText,
            _ => InPlaceRule.Never,
        };

    /// <summary>The kernel used by this parser.</summary>
    internal SimdJsonImplementation Implementation => _implementation;

    /// <summary>Maximum nesting depth of <see cref="Parse(ReadOnlySpan{byte})"/> and <see cref="ParseMany"/>.</summary>
    public int MaxDepth => _maxDepth;

    /// <summary>
    /// Maximum nesting depth of the documents that typed reads accept (<see cref="Deserialize{T}"/> and the other
    /// <c>Deserialize</c> methods): 64 by default (<see cref="SimdJsonSerializer.DefaultMaxDepth"/>), as System.Text.Json.
    /// It replaces <see cref="MaxDepth"/> for them.
    /// </summary>
    /// <remarks>
    /// The parse itself needs no stack at any depth, but the code generated for a type that contains itself (a parent, a
    /// manager, a reply) calls itself once per level. Past this depth the read fails with
    /// <see cref="SimdJsonError.DepthExceeded"/>, as does a read that would leave too little stack to the thread.
    /// </remarks>
    public int DeserializeMaxDepth => _deserializeMaxDepth;

    /// <summary>
    /// Whether typed reads skip the members marked <see cref="SimdJsonSkippableAttribute"/>, as if the JSON did not have them.
    /// False by default: they are read like the others.
    /// </summary>
    /// <remarks>Set when the parser is created, once and for all: whoever is given the parser reads objects of one kind.</remarks>
    public bool SkipSkippableMembers
    {
        get => _document.SkipSkippableMembers;
        init => _document.SkipSkippableMembers = value;
    }

    /// <summary>
    /// The depth limit of a parse: <see cref="DeserializeMaxDepth"/> for typed reads, which are the parses that keep the
    /// number offsets, <see cref="MaxDepth"/> otherwise. Folded by the JIT, so that plain parses read <c>_maxDepth</c> as before.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MaxDepthOf<TOffsets>()
        where TOffsets : struct, INumberOffsets
        => TOffsets.Keep ? _deserializeMaxDepth : _maxDepth;

    /// <summary>The bytes that the parser's buffers hold, which it keeps from one parse to the next.</summary>
    /// <remarks>
    /// <para>
    /// The buffers grow to fit the largest document parsed, and are then reused: about 10 bytes per byte of that document
    /// for JSON of short objects, 13 at most (and an eighth on ARM64), and one more once <see cref="ParseMany"/> has needed
    /// it. They grow by half at least, so that documents each a little larger than the last do not allocate every time: up
    /// to half more than those figures after such a sequence. <see cref="EnsureCapacity"/> sizes them exactly, for the
    /// worst case.
    /// </para>
    /// <para>
    /// A caller that keeps parsers, in a pool for instance, compares this number with its own cap and drops a
    /// parser above it: the next parser starts small. The static methods of <see cref="SimdJsonSerializer"/> keep at most
    /// 64 MiB of parsers for documents above 16 KB.
    /// </para>
    /// </remarks>
    public long RetainedBytes => (_numbers?.Bytes ?? 0) + _document.Text.Bytes + _structurals.Length * 4L + _chars.Length + _scratch.Length + _inPlace.Escapes.Length * 8L + _document.Tape.Length * 8L + _document.Strings.Length;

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
    /// <remarks>
    /// <para>
    /// Call it before a parse. Larger buffers replace those of the last parse, whose elements and stream then throw
    /// <see cref="InvalidOperationException"/>, as after another parse; when the buffers are large enough, nothing changes.
    /// </para>
    /// <para>
    /// <see cref="ParseMany"/> may need one more byte per input byte, which the first call that does allocates; after it,
    /// this method sizes that buffer too.
    /// </para>
    /// </remarks>
    /// <param name="maxLength">Largest document to parse without allocating, in bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="maxLength"/> is negative or larger than the largest input accepted (2^30 - 1 bytes).
    /// </exception>
    public void EnsureCapacity(int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxLength, MaxInputLength);
        // Worst case for the tape: every byte a structural (see TryParse).
        int words = maxLength + 3 + TapeSlack;
        if (maxLength <= _capacity && words <= _document.Tape.Length)
        {
            return;
        }
        // The new buffers hold nothing of the last parse.
        _document.Invalidate();
        _inputVersion++;
        if (maxLength > _capacity)
        {
            Grow(maxLength, exact: true);
        }
        _document.EnsureTape(words, exact: true);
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
        => TryParseCore<NoNumberOffsets>(utf8Json, out root);

    /// <summary>
    /// <see cref="TryParse"/>, with the input offset of each number kept on the tape (<see cref="INumberOffsets"/>) when
    /// <typeparamref name="TOffsets"/> says so: typed reads use it.
    /// </summary>
    private SimdJsonError TryParseCore<TOffsets>(ReadOnlySpan<byte> utf8Json, out SimdJsonElement root)
        where TOffsets : struct, INumberOffsets
    {
        utf8Json = SkipByteOrderMark(utf8Json);
        SimdJsonError error = FindStructurals(utf8Json, copy: !TOffsets.Keep && StringsInPlace, out int n);
        if (error == SimdJsonError.None)
        {
            error = BuildTape<TOffsets>(utf8Json, n);
        }
        root = error == SimdJsonError.None ? _document.Root : default;
        return error;
    }

    /// <summary>
    /// Stage 1 of a document without its byte order mark: its <paramref name="n"/> structurals, one at least on success. With
    /// <paramref name="copy"/>, the document is copied to the string buffer when it is worth it (<see cref="IsWorthCopying"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SimdJsonError FindStructurals(ReadOnlySpan<byte> utf8Json, bool copy, out int n)
    {
        n = 0;
        _copied = false;
        _document.Invalidate();
        _inputVersion++;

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
        if (copy && len < TapeType.LongString && IsWorthCopying(utf8Json))
        {
            return FindStructuralsWithCopy(utf8Json, out n);
        }

        BlockCounts counts;
        SimdJsonError error = _implementation switch
        {
            SimdJsonImplementation.Avx512 => Stage1.Run<Avx512Classifier, Branching, Branching>(utf8Json, _structurals, out n, out counts),
            SimdJsonImplementation.Avx2 => Stage1.Run<Avx2Classifier, Branching, Branching>(utf8Json, _structurals, out n, out counts),
            SimdJsonImplementation.Vector128 => Stage1.Run<Vector128Classifier, Branching, Branching>(utf8Json, _structurals, out n, out counts),
            _ => Stage1.Run<ScalarClassifier, Branching, Branching>(utf8Json, _structurals, out n, out counts),
        };
        _mayEscape = counts.Escapes != 0;
        return error;
    }

    /// <summary><see cref="FindStructurals"/>, and what <see cref="BuildInPlace"/> needs.</summary>
    private SimdJsonError FindStructuralsWithCopy(ReadOnlySpan<byte> utf8Json, out int n)
    {
        int blocks = (utf8Json.Length + 63) >> 6;
        if (_inPlace.Escapes.Length < blocks)
        {
            AllocateEscapes(); // StringsInPlace was set after the buffers had grown
        }
        byte[] strings = _inPlace.Strings;
        ulong[] escapes = _inPlace.Escapes;
        SimdJsonError error = _implementation switch
        {
            SimdJsonImplementation.Avx512 => Stage1.RunWithCopy<Avx512Classifier>(utf8Json, _structurals, strings, escapes, out n, out _),
            SimdJsonImplementation.Avx2 => Stage1.RunWithCopy<Avx2Classifier>(utf8Json, _structurals, strings, escapes, out n, out _),
            SimdJsonImplementation.Vector128 => Stage1.RunWithCopy<Vector128Classifier>(utf8Json, _structurals, strings, escapes, out n, out _),
            _ => Stage1.RunWithCopy<ScalarClassifier>(utf8Json, _structurals, strings, escapes, out n, out _),
        };
        _copied = true;
        _inPlace.Reset(blocks);
        return error;
    }

    /// <summary>Stage 2 of a document that <see cref="FindStructuralsWithCopy"/> has copied: an array or an object.</summary>
    private SimdJsonError BuildInPlace(ReadOnlySpan<byte> utf8Json, int n)
    {
        uint[] idx = _structurals;
        ulong[] tape = _document.Tape;
        if (utf8Json[(int)idx[n - 1]] != utf8Json[(int)idx[0]] + 2) // '}' is '{' + 2, ']' is '[' + 2
        {
            return SimdJsonError.IncompleteArrayOrObject;
        }
        _inPlace.Start = 0;
        _inPlace.Bound = n;
        _inPlace.BatchWords = 0;
        _inPlace.MaxDepth = MaxDepth;
        int end = TapeBuilder.BuildInPlace(utf8Json, idx, tape, _inPlace);
        if (end != n)
        {
            return end < 0 ? (SimdJsonError)(-end) : SimdJsonError.TrailingContent;
        }
        tape[_inPlace.TapeLength - 1] = TapeType.Make(TapeType.Root, 0); // no document after it
        return SimdJsonError.None;
    }

    /// <summary>Stage 2 of the next documents of a stream (<see cref="TapeBuilder.BuildNext{TOffsets}"/>).</summary>
    internal int BuildNextInPlace(ReadOnlySpan<byte> utf8Json, int start, int bound)
    {
        _inPlace.Start = start;
        _inPlace.Bound = bound;
        _inPlace.BatchWords = TapeBuilder.BatchWords;
        _inPlace.MaxDepth = MaxDepth;
        return TapeBuilder.BuildInPlace(utf8Json, _structurals, _document.Tape, _inPlace);
    }

    /// <summary>Whether the strings of the current input stay where stage 1 copied them.</summary>
    internal bool IsInPlace => _copied;

    /// <summary>Whether a document is worth the copy that <see cref="TapeBuilder.BuildInPlace"/> needs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsWorthCopying(ReadOnlySpan<byte> utf8Json)
        => _inPlaceRule switch
        {
            InPlaceRule.Never => false,
            InPlaceRule.Text => HasText(utf8Json),
            InPlaceRule rule => HasPlainText(utf8Json, fewEscapes: rule == InPlaceRule.UnescapedText),
        };

    /// <summary>The shortest document whose strings stay in place on x64 (<see cref="HasPlainText"/>).</summary>
    private const int MinPlainText = 256;

    /// <summary>
    /// <see cref="HasText"/> for x64, where the copy costs more: at least two bytes in five above <c>'@'</c> and, with
    /// <paramref name="fewEscapes"/>, a backslash in less than one sample in twelve, in up to 32 samples of 64 bytes spread
    /// from the start of the document to its end.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On Zen 4, whose L1 cache has 32 KB, the copy takes 3 to 8 cycles per 64 bytes. citm_catalog (15% of such bytes, mostly
    /// whitespace) loses 11% to 16% with it. instruments (35%) pays for it and has no use of it, since its many numbers go to
    /// <see cref="TapeBuilder.BuildDeferred"/>. The files that gain have 51% at least.
    /// </para>
    /// <para>
    /// A string with an escape is read in any case, and whether the next one has any is a branch that the CPU cannot predict.
    /// With AVX-512, whose string parser takes such strings without that branch, documents full of them lose (D. Lemire's
    /// records, half of whose blocks have a backslash: 16%); with AVX2 they gain.
    /// </para>
    /// <para>
    /// Below <see cref="MinPlainText"/> bytes, the choice and the preparation of the copy cost more than they save: the same
    /// records parsed one by one, of 160 bytes, lose 6% to 11%, while JSONBench's, of 480 bytes, gain 5% to 15%.
    /// </para>
    /// </remarks>
    internal static bool HasPlainText(ReadOnlySpan<byte> utf8Json, bool fewEscapes)
    {
        const int Size = 64;
        if (utf8Json.Length < MinPlainText)
        {
            return false;
        }
        int samples = Math.Min(utf8Json.Length / Size, 32);
        int step = (utf8Json.Length - Size) / (samples - 1);
        Vector256<byte> limit = Vector256.Create((byte)'@');
        Vector256<byte> backslash = Vector256.Create((byte)'\\');
        int text = 0;
        int escaped = 0;
        for (int i = 0; i < samples; i++)
        {
            ReadOnlySpan<byte> sample = utf8Json.Slice(i * step, Size);
            Vector256<byte> low = Vector256.Create(sample);
            Vector256<byte> high = Vector256.Create(sample.Slice(32));
            text += BitOperations.PopCount(Vector256.GreaterThan(low, limit).ExtractMostSignificantBits())
                + BitOperations.PopCount(Vector256.GreaterThan(high, limit).ExtractMostSignificantBits());
            escaped += (Vector256.Equals(low, backslash) | Vector256.Equals(high, backslash)) == Vector256<byte>.Zero ? 0 : 1;
        }
        return text * 5 >= samples * Size * 2 && (!fewEscapes || escaped * 12 < samples);
    }

    /// <summary>
    /// Whether a document has enough text for its strings to be worth a copy of the whole
    /// (<see cref="TapeBuilder.BuildInPlace"/>): at least one byte in eight above <c>'@'</c> (letters, and what is not ASCII)
    /// in up to 32 samples of 64 bytes spread over it.
    /// </summary>
    /// <remarks>
    /// Of simdjson's files, on an Apple M4 Pro, those that lose with the copy have at most 7% of such bytes (canada, mesh,
    /// numbers: 1% to 2% slower), and those that gain, 17% at least (citm_catalog, mostly whitespace: 3% faster). marine_ik,
    /// with 10%, is as fast both ways.
    /// </remarks>
    internal static bool HasText(ReadOnlySpan<byte> utf8Json)
    {
        const int Size = 64;
        if (utf8Json.Length < Size)
        {
            return true; // the copy costs nothing
        }
        int samples = Math.Clamp(utf8Json.Length / (2 * Size), 1, 32);
        int step = (utf8Json.Length - Size) / samples;
        Vector128<byte> counts = default; // 128 at most in each lane
        for (int i = 0; i < samples; i++)
        {
            ReadOnlySpan<byte> sample = utf8Json.Slice(i * step, Size);
            Vector128<byte> limit = Vector128.Create((byte)'@');
            counts -= Vector128.GreaterThan(Vector128.Create(sample), limit) + Vector128.GreaterThan(Vector128.Create(sample.Slice(16)), limit)
                + Vector128.GreaterThan(Vector128.Create(sample.Slice(32)), limit) + Vector128.GreaterThan(Vector128.Create(sample.Slice(48)), limit);
        }
        int text = Vector128.Sum(Vector128.WidenLower(counts) + Vector128.WidenUpper(counts));
        return text * 8 >= samples * Size;
    }

    /// <summary>
    /// Stage 2 of the document whose structurals <see cref="FindStructurals"/> has found. <paramref name="manyNumbers"/> says
    /// that it is known to have many numbers (<see cref="ManyNumbers"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private SimdJsonError BuildTape<TOffsets>(ReadOnlySpan<byte> utf8Json, int n, bool manyNumbers = false)
        where TOffsets : struct, INumberOffsets
    {
        // Tape: each structural produces at most 2 words (numbers), plus the 2 root words; a document never
        // needs more than len + 3 words either (see Grow). Sizing it after stage 1 keeps it small for documents
        // made mostly of strings.
        int len = utf8Json.Length;
        _document.EnsureTape((int)Math.Min((long)len + 3, 2L * n + 2) + TapeSlack, exact: false);

        uint[] idx = _structurals;
        SimdJsonError error;
        int tapeLength;
        byte first = utf8Json[(int)idx[0]];
        if (first == (byte)'{' || first == (byte)'[')
        {
            if (_numberBatches && (manyNumbers || (n >= MinBatchStructurals && ManyNumbers(utf8Json, idx, n))))
            {
                error = TapeBuilder.BuildDeferred(utf8Json, idx, n, _document.Tape, _document.Strings, MaxDepthOf<TOffsets>(), out TapeCounts counts);
                tapeLength = counts.TapeLength;
                if (error == SimdJsonError.None)
                {
                    if (counts.Numbers != 0)
                    {
                        error = _avx512Batches
                            ? NumberBatch.Parse<TOffsets>(utf8Json, idx.AsSpan(0, 2 * counts.Numbers), _document.Tape)
                            : NumberBatchAvx2.Parse<TOffsets>(utf8Json, idx.AsSpan(0, 2 * counts.Numbers), _document.Tape);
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
                    error = TapeBuilder.Build<TOffsets>(utf8Json, idx, n, _document.Tape, _document.Strings, MaxDepthOf<TOffsets>(), out tapeLength);
                }
            }
            else if (_copied)
            {
                error = BuildInPlace(utf8Json, n);
                tapeLength = _inPlace.TapeLength;
            }
            else
            {
                error = TapeBuilder.Build<TOffsets>(utf8Json, idx, n, _document.Tape, _document.Strings, MaxDepthOf<TOffsets>(), out tapeLength);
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
        return SimdJsonError.None;
    }

    /// <summary>
    /// Parses a sequence of UTF-8 JSON documents separated by whitespace, or by nothing: newline-delimited JSON
    /// (NDJSON, JSON Lines) and concatenated JSON. Enumerate the result with <c>foreach</c>.
    /// </summary>
    /// <param name="utf8Json">The documents, at most 2^30 - 1 bytes in all (a leading UTF-8 byte order mark is skipped).</param>
    /// <returns>
    /// The documents, parsed one at a time as the stream advances. Each is valid until the next one, or the next parse on
    /// this parser.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Faster than parsing the documents one by one when they are small (JSONBench-like lines of 160 bytes: 20%): the
    /// structural characters of the whole input are found in one pass (stage 1), and the strings near the end of a
    /// document are copied a vector at a time, the following documents being there to read past it.
    /// </para>
    /// <para>
    /// The documents are validated as <see cref="Parse(ReadOnlySpan{byte})"/> validates one, except that a newline
    /// between two tokens of a document is whitespace like any other: a document may span lines. Stage 1 checks the
    /// whole input at once: invalid UTF-8, an unescaped control character in a string or an unclosed string anywhere is
    /// reported before the first document. The stream ends at the first invalid document.
    /// </para>
    /// <para>
    /// The stream reads the input and this parser's buffers: parsing anything else with this parser ends it
    /// (<see cref="SimdJsonDocumentStream.MoveNext"/> then throws <see cref="InvalidOperationException"/>).
    /// </para>
    /// </remarks>
    public SimdJsonDocumentStream ParseMany(ReadOnlySpan<byte> utf8Json) => StartStream(utf8Json, copy: StringsInPlace);

    /// <summary><see cref="ParseMany"/>; typed reads do without the <paramref name="copy"/> of the input.</summary>
    private SimdJsonDocumentStream StartStream(ReadOnlySpan<byte> utf8Json, bool copy)
    {
        _copied = false;
        _document.Invalidate();
        int version = ++_inputVersion;

        utf8Json = SkipByteOrderMark(utf8Json);

        int len = utf8Json.Length;
        if (len == 0)
        {
            return new SimdJsonDocumentStream(this, utf8Json, version, 0, 0, SimdJsonError.None);
        }
        if (len > MaxInputLength)
        {
            return new SimdJsonDocumentStream(this, utf8Json, version, 0, 0, SimdJsonError.InputTooLarge);
        }
        if (len > _capacity)
        {
            Grow(len, exact: false);
        }
        SimdJsonError error = copy && len < TapeType.LongString && IsWorthCopying(utf8Json)
            ? FindStructuralsWithCopy(utf8Json, out int n)
            : FindStructuralsWithChars(utf8Json, out n);
        if (error != SimdJsonError.None)
        {
            // Whitespace only: no documents.
            return new SimdJsonDocumentStream(this, utf8Json, version, 0, 0, error == SimdJsonError.Empty ? SimdJsonError.None : error);
        }

        // The documents built in one call on the tape: the words of any one of them (the bound of the whole input, see
        // TryParse), after those of the documents before it in the call (see TapeBuilder.BuildNext).
        _document.EnsureTape((int)Math.Min((long)len + 3, 2L * n + 2) + TapeSlack + TapeBuilder.BatchWords, exact: false);

        // Containers are built with the structurals up to the last closing bracket: what keeps the tape builder's reads
        // in range (see TapeBuilder.Build). Only scalars and incomplete containers can follow it.
        uint[] idx = _structurals;
        int bound = n;
        while (bound > 0 && (utf8Json[(int)idx[bound - 1]] | 0x20) != (byte)'}')
        {
            bound--; // ']' | 0x20 == '}'
        }
        return new SimdJsonDocumentStream(this, utf8Json, version, n, bound, SimdJsonError.None);
    }

    /// <summary><see cref="FindStructurals"/>, and what <see cref="TapeBuilder.BuildNext{TOffsets}"/> needs.</summary>
    private SimdJsonError FindStructuralsWithChars(ReadOnlySpan<byte> utf8Json, out int n)
    {
        if (_chars.Length < _structurals.Length)
        {
            _chars = GC.AllocateUninitializedArray<byte>(_structurals.Length);
        }

        BlockCounts counts;
        SimdJsonError error = _implementation switch
        {
            SimdJsonImplementation.Avx512 => StreamStage1(utf8Json, out n, out counts),
            SimdJsonImplementation.Avx2 => Stage1.Run<Avx2Classifier, Branching, Branching>(utf8Json, _structurals, _chars, out n, out counts),
            SimdJsonImplementation.Vector128 => Stage1.Run<Vector128Classifier, Branching, Branching>(utf8Json, _structurals, _chars, out n, out counts),
            _ => Stage1.Run<ScalarClassifier, Branching, Branching>(utf8Json, _structurals, _chars, out n, out counts),
        };
        _mayEscape = counts.Escapes != 0;
        return error;
    }

    /// <summary>
    /// Stage 1 of <see cref="ParseMany"/> with AVX-512. Each per-block branch whose outcomes the last measured input
    /// mixed (see <see cref="Mixed"/>) runs branch-free for the next <see cref="BranchFreeInputs"/> inputs; the input
    /// after them, run with branches, measures again.
    /// </summary>
    /// <remarks>
    /// The inputs of a stream are alike: slices of one file, records of one kind. Records of 160 bytes that each have
    /// an escaped string (the compressed-JSON demo's) put a backslash in half the blocks, and more than 16 structurals
    /// in a third of them, both in no order the CPU can learn: branch-free, they parse 4% faster. Where most blocks take
    /// the same way, the branches cost nothing and the branch-free code is extra work (Bluesky posts: 3% slower).
    /// </remarks>
    private SimdJsonError StreamStage1(ReadOnlySpan<byte> utf8Json, out int n, out BlockCounts counts)
    {
        if (_branchFreeInputsLeft > 0)
        {
            _branchFreeInputsLeft--;
            SimdJsonError branchFree = _branchFreeEscapes
                ? _branchFreeDense
                    ? Stage1.Run<Avx512Classifier, BranchFree, BranchFree>(utf8Json, _structurals, _chars, out n, out counts)
                    : Stage1.Run<Avx512Classifier, BranchFree, Branching>(utf8Json, _structurals, _chars, out n, out counts)
                : Stage1.Run<Avx512Classifier, Branching, BranchFree>(utf8Json, _structurals, _chars, out n, out counts);
            if (_branchFreeEscapes)
            {
                counts.Escapes = counts.Blocks; // not counted: any of them may have one
            }
            return branchFree;
        }

        SimdJsonError error = Stage1.Run<Avx512Classifier, Branching, Branching>(utf8Json, _structurals, _chars, out n, out counts);
        _branchFreeEscapes = Mixed(counts.Escapes, counts.Blocks);
        _branchFreeDense = Mixed(counts.Dense, counts.Blocks);
        _branchFreeInputsLeft = _branchFreeEscapes || _branchFreeDense ? BranchFreeInputs : 0;
        return error;
    }

    /// <summary>The branch-free choices of the next stage 1 of <see cref="ParseMany"/> with AVX-512 (tests).</summary>
    internal (bool Escapes, bool Dense) NextStreamStage1 =>
        _branchFreeInputsLeft > 0 ? (_branchFreeEscapes, _branchFreeDense) : (false, false);

    /// <summary>
    /// Whether a branch taken by <paramref name="taken"/> of <paramref name="blocks"/> blocks mixes its outcomes enough to
    /// be mispredicted often: between 1/8 and 7/8 of at least 64 blocks.
    /// </summary>
    private static bool Mixed(int taken, int blocks) => blocks >= 64 && 8L * taken >= blocks && 8L * taken <= 7L * blocks;

    /// <summary>
    /// Parses the document of a stream that starts at structural <paramref name="next"/>, with the input offsets of its
    /// numbers (typed reads), and moves <paramref name="next"/> past it. On success, the document is the root of
    /// <see cref="Document"/> (tape index 1).
    /// </summary>
    internal SimdJsonError ParseNextKeepingNumberOffsets(ReadOnlySpan<byte> utf8Json, int version, ref int next, int count, int bound)
    {
        if (version != _inputVersion)
        {
            ThrowStreamReplaced();
        }
        _document.Generation++; // no tape length: nothing reads it for the documents of a stream

        uint[] idx = _structurals;
        int start = next;
        int end = TapeBuilder.BuildNext<KeepNumberOffsets>(utf8Json, idx, _chars, _document.Tape, _document.Strings, start, bound, _deserializeMaxDepth);
        if (end > 0)
        {
            next = end;
            return SimdJsonError.None;
        }
        if (end < 0)
        {
            return (SimdJsonError)(-end);
        }
        return ParseScalarNext(utf8Json, start, ref next, count);
    }

    /// <summary>
    /// The document of a stream at structural <paramref name="start"/> when it is not an array or an object: a scalar, or
    /// a misplaced <c>,</c> <c>:</c> <c>}</c> or <c>]</c>; a document of one structural, read up to the next one. Moves
    /// <paramref name="next"/> past it.
    /// </summary>
    internal SimdJsonError ParseScalarNext(ReadOnlySpan<byte> utf8Json, int start, ref int next, int count)
    {
        uint[] idx = _structurals;
        int limit = start + 1 < count ? (int)idx[start + 1] : utf8Json.Length;
        int needed = limit - (int)idx[start] + 64;
        if (_scratch.Length < needed)
        {
            _scratch = new byte[Math.Max(needed, 256)];
        }
        next = start + 1;
        SimdJsonError error = TapeBuilder.BuildScalarDocument(utf8Json.Slice(0, limit), idx.AsSpan(start, 1), _document.Tape, _document.Strings, _scratch, out _);
        if (_copied)
        {
            // A string goes to the start of the buffer, with up to 64 bytes past its end: put back what they covered of the
            // next documents (its own bytes end before its closing quote).
            ReadOnlySpan<byte> after = utf8Json.Slice(limit, Math.Min(64, utf8Json.Length - limit));
            after.CopyTo(_document.Strings.AsSpan(limit));
        }
        return error;
    }

    /// <summary>The input offset of structural <paramref name="k"/> of the current input.</summary>
    internal int StructuralOffset(int k) => (int)_structurals[k];

    /// <summary>The version of the current input, which a stream compares with its own.</summary>
    internal int InputVersion => _inputVersion;

    /// <summary>The structural indices of the current input.</summary>
    internal uint[] Structurals => _structurals;

    /// <summary>The structural characters of the current input (streams only): <c>Chars[k]</c> is the byte at <c>Structurals[k]</c>.</summary>
    internal byte[] Chars => _chars;

    [DoesNotReturn]
    internal static void ThrowStreamReplaced() =>
        throw new InvalidOperationException("The parser has parsed another input since this stream was created.");

    /// <summary>
    /// Whether numbers are dense enough for <see cref="NumberBatch"/>: at least one structural in six in three samples
    /// of 32 (at a quarter, half and three quarters of the document). Numbers scattered among strings are better parsed
    /// in place, while the tape builder has their bytes and their tape words in the L1 cache: the batch reads them again
    /// after the whole document (twitter and github_events lose 2% to 5% with it, mesh and canada gain 60% to 80%).
    /// </summary>
    private static bool ManyNumbers(ReadOnlySpan<byte> utf8Json, uint[] idx, int n)
        => CountNumbers(utf8Json, idx, n, 32, 0, out int sampled) is int numbers and not 0 && numbers * 6 >= sampled;

    /// <summary>
    /// Whether numbers of <see cref="LongNumber"/> bytes at least are one structural in four, as in arrays of coordinates.
    /// </summary>
    private static bool ManyLongNumbers(ReadOnlySpan<byte> utf8Json, uint[] idx, int n)
        => CountNumbers(utf8Json, idx, n, 16, LongNumber, out int sampled) * 4 >= sampled;

    /// <summary>
    /// Counts the numbers of <paramref name="minLength"/> bytes at least, up to the next structural, in three samples of
    /// <paramref name="size"/> structurals. Without a branch on the text: signs and lengths are random.
    /// </summary>
    private static int CountNumbers(ReadOnlySpan<byte> utf8Json, uint[] idx, int n, int size, uint minLength, out int sampled)
    {
        sampled = 0;
        int numbers = 0;
        for (int part = 1; part <= 3; part++)
        {
            // One more entry than the sample, for the length of its last value: stage 1 leaves room for it after the last one.
            ReadOnlySpan<uint> sample = idx.AsSpan((int)((long)n * part / 4), size + 1);
            int count = Math.Min(size, n - 1 - (int)((long)n * part / 4));
            for (int i = 0; i < count; i++)
            {
                uint at = sample[i];
                byte c = utf8Json[(int)at];
                numbers += ((uint)(c - '0') <= 9 | c == (byte)'-') & sample[i + 1] - at >= minLength ? 1 : 0;
            }
            sampled += count;
        }
        return numbers;
    }

    private void Grow(int len, bool exact)
    {
        // Grow by 1.5x at least so that slowly increasing sizes do not reallocate on every parse.
        long target = exact ? len : Math.Max(len, Math.Min((long)_capacity * 3 / 2, MaxInputLength));
        int capacity = (int)target;

        // Structurals: at most one per input byte, plus the slack of the flattening step. Their characters only for a
        // parser that has run ParseMany, which allocates them the first time.
        _structurals = GC.AllocateUninitializedArray<uint>(capacity + Stage1.IndexSlack);
        _chars = _chars.Length == 0 ? [] : GC.AllocateUninitializedArray<byte>(capacity + Stage1.IndexSlack);

        // Tape (sized after stage 1): count (words - bytes) per token: brackets 0, ',' and ':' -1, strings <= -1,
        // literals <= -3, numbers <= +1. In an array of k elements the k-1 commas offset the elements, so a
        // container (closed or interrupted by an error) adds at most +1; with the 2 root words, a document needs
        // at most len + 3 words (the bound simdjson uses).
        // Strings: the unescaped content of a string is never longer than its input (escapes only shrink), and the
        // lengths live in the tape words: the input length is enough, plus vector-store slack (which also covers the
        // 4-byte length prefix of strings of 32 MiB or more: at most 32 of them in an input of up to 1 GiB).
        _document.EnsureStrings(capacity + StringSlack);
        _inPlace.Strings = _document.Strings;
        _capacity = capacity;
        if (StringsInPlace)
        {
            AllocateEscapes();
        }
    }

    /// <summary>The backslashes of the longest document whose strings may stay in place: one bit per byte.</summary>
    private void AllocateEscapes()
        => _inPlace.Escapes = GC.AllocateUninitializedArray<ulong>((Math.Min(_capacity, (int)TapeType.LongString) + 63) >> 6);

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
    private static void ThrowParseError(SimdJsonError error) => throw new SimdJsonException(error);
}
