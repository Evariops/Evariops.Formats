using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Text.Unicode;

namespace Evariops.Formats.SimdJson.Internal;

/// <summary>Whether a string is valid UTF-8, with the checks of stage 1 on ARM64 and with .NET's elsewhere.</summary>
internal static class Utf8Validation
{
    /// <summary>Whether <paramref name="text"/> is valid UTF-8. For text beyond ASCII: nothing is made faster for the rest.</summary>
    public static bool IsValid(ReadOnlySpan<byte> text) => AdvSimd.Arm64.IsSupported && !text.IsEmpty ? IsValidNeon(text) : Utf8.IsValid(text);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsValidNeon(ReadOnlySpan<byte> text)
    {
        if (text.Length < 16)
        {
            // The zeros that follow the text are wrong after a character that is not whole.
            return Vector128Classifier.Utf8Errors(Utf8StringWriter.LoadLast(text, text.Length), Vector128<byte>.Zero) == Vector128<byte>.Zero;
        }
        Vector128<byte> previous = Vector128.Create(text);
        Vector128<byte> errors = Vector128Classifier.Utf8Errors(previous, Vector128<byte>.Zero);
        int at = 16;
        for (; at <= text.Length - 16; at += 16)
        {
            Vector128<byte> bytes = Vector128.Create(text.Slice(at));
            errors |= Vector128Classifier.Utf8Errors(bytes, previous);
            previous = bytes;
        }
        if (at != text.Length)
        {
            // The last bytes, then zeros.
            errors |= Vector128Classifier.Utf8Errors(Utf8StringWriter.LoadLast(text, text.Length - at), previous);
        }
        else
        {
            // A character that the last three bytes begin and do not end.
            errors |= AdvSimd.SubtractSaturate(previous, Vector128.Create((byte)0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0 - 1, 0xE0 - 1, 0xC0 - 1));
        }
        return errors == Vector128<byte>.Zero;
    }
}
