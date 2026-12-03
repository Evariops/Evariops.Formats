using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SimdJson;

/// <summary>
/// A parsed JSON document, owned by a <see cref="SimdJsonParser"/> and overwritten by its next parse.
/// </summary>
/// <remarks>
/// Values are stored on a "tape" of 64-bit words; strings are unescaped into a separate UTF-8 buffer.
/// Reading values never allocates (except the methods that explicitly return a <see cref="string"/>).
/// </remarks>
public sealed class SimdJsonDocument
{
    internal ulong[] Tape = [];
    internal byte[] Strings = [];
    internal int TapeLength;
    internal int Generation;

    internal SimdJsonDocument()
    {
    }

    /// <summary>Whether the document holds the result of a successful parse.</summary>
    public bool IsValid => TapeLength != 0;

    /// <summary>The root value of the document.</summary>
    /// <exception cref="InvalidOperationException">The last parse failed.</exception>
    public SimdJsonElement Root
    {
        get
        {
            if (TapeLength == 0)
            {
                ThrowInvalid();
            }
            return new SimdJsonElement(this, 1, Generation);
        }
    }

    /// <summary>A forward-only reader over the root value (see <see cref="SimdJsonReader"/>).</summary>
    /// <exception cref="InvalidOperationException">The last parse failed.</exception>
    public SimdJsonReader CreateReader() => Root.CreateReader();

    /// <summary>Number of 64-bit words on the tape (diagnostics).</summary>
    public int TapeWordCount => TapeLength;

    internal void Invalidate()
    {
        TapeLength = 0;
        Generation++;
    }

    internal void SetParsed(int tapeLength) => TapeLength = tapeLength;

    /// <summary>Grows the tape to at least <paramref name="words"/> (by 1.5x at least unless <paramref name="exact"/>).</summary>
    internal void EnsureTape(int words, bool exact)
    {
        if (Tape.Length < words)
        {
            int length = exact ? words : (int)Math.Min(Math.Max(words, (long)Tape.Length * 3 / 2), Array.MaxLength);
            Tape = GC.AllocateUninitializedArray<ulong>(length);
        }
    }

    internal void EnsureStrings(int bytes)
    {
        if (Strings.Length < bytes)
        {
            Strings = GC.AllocateUninitializedArray<byte>(bytes);
        }
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowInvalid() => throw new InvalidOperationException("The document does not hold a successfully parsed value.");
}
