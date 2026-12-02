using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SimdJson.Internal;

/// <summary>
/// Portable kernel without SIMD. Also used as the reference implementation by the tests.
/// UTF-8 is validated up front with <see cref="System.Text.Unicode.Utf8.IsValid(ReadOnlySpan{byte})"/>.
/// </summary>
internal unsafe struct ScalarClassifier : IBlockClassifier
{
    private const byte Backslash = 1;
    private const byte Quote = 2;
    private const byte Whitespace = 4;
    private const byte Operator = 8;
    private const byte Control = 16;

    private static readonly byte[] s_classes = BuildClasses();

    private readonly bool _utf8Error;

    public ScalarClassifier(bool isValidUtf8) => _utf8Error = !isValidUtf8;

    public void Classify(byte* block, out ulong backslash, out ulong quote, out ulong whitespace, out ulong op, out ulong control)
    {
        ulong bs = 0, q = 0, ws = 0, o = 0, ctl = 0;
        ref byte classes = ref MemoryMarshal.GetArrayDataReference(s_classes);
        for (int i = 0; i < 64; i++)
        {
            ulong c = Unsafe.Add(ref classes, block[i]);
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

    public readonly bool HasUtf8Error() => _utf8Error;

    private static byte[] BuildClasses()
    {
        var table = new byte[256];
        table['\\'] = Backslash;
        table['"'] = Quote;
        foreach (char c in " \t\n\r")
        {
            table[c] |= Whitespace;
        }
        foreach (char c in ",:[]{}")
        {
            table[c] |= Operator;
        }
        for (int c = 0; c < 0x20; c++)
        {
            table[c] |= Control;
        }
        return table;
    }
}
