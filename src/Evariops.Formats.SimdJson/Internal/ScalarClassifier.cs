namespace Evariops.Formats.SimdJson.Internal;

/// <summary>
/// Portable kernel without SIMD. Also used as the reference implementation by the tests.
/// UTF-8 is validated up front with <see cref="System.Text.Unicode.Utf8.IsValid(ReadOnlySpan{byte})"/>.
/// </summary>
internal readonly struct ScalarClassifier : IBlockClassifier<ScalarClassifier>
{
    private const byte Backslash = 1;
    private const byte Quote = 2;
    private const byte Whitespace = 4;
    private const byte Operator = 8;
    private const byte Control = 16;

    /// <summary>Bit flags per byte: 1 backslash, 2 quote, 4 whitespace, 8 operator, 16 control character.</summary>
    private static ReadOnlySpan<byte> Classes =>
    [
        16, 16, 16, 16, 16, 16, 16, 16, 16, 20, 20, 16, 16, 20, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16, 16,
        4, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 1, 8, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 0, 8, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
    ];

    private readonly bool _utf8Error;

    public ScalarClassifier(bool isValidUtf8) => _utf8Error = !isValidUtf8;

    public static ScalarClassifier Create(ReadOnlySpan<byte> input) => new(System.Text.Unicode.Utf8.IsValid(input));

    public static bool UsesCompressFlatten => false;

    public void Classify(ReadOnlySpan<byte> block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        ulong bs = 0, q = 0, ws = 0, o = 0, ctl = 0;
        ReadOnlySpan<byte> classes = Classes;
        block = block.Slice(0, 64);
        for (int i = 0; i < 64; i++)
        {
            ulong c = classes[block[i]];
            bs |= (c & Backslash) << i;
            q |= ((c & Quote) >> 1) << i;
            ws |= ((c & Whitespace) >> 2) << i;
            o |= ((c & Operator) >> 3) << i;
            ctl |= ((c & Control) >> 4) << i;
        }
        backslash = bs;
        quote = q;
        whitespace = ws;
        op = o;
        control = ctl;
    }

    public bool HasUtf8Error() => _utf8Error;
}
