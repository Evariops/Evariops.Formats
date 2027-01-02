using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Evariops.Formats.Parquet;

/// <summary>
/// The refusals of a file, kept out of line so that a check costs its branch and nothing of the
/// exception it would make. Every one goes through here, but for a codec's, which has one message for
/// all its checks and throws what its own <c>Corrupt</c> makes. What a caller got wrong is an
/// <see cref="ArgumentException"/>, thrown where it is found.
/// </summary>
internal static class ParquetThrow
{
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Format(string message) => throw new ParquetFormatException(message);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static T Format<T>(string message) => throw new ParquetFormatException(message);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Unsupported(string componentId, ParquetComponentKind kind, string detail) =>
        throw new ParquetUnsupportedException(componentId, kind, detail);

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Truncated(string what) =>
        throw new ParquetFormatException($"The {what} ends before its last byte.");

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static T Truncated<T>(string what) =>
        throw new ParquetFormatException($"The {what} ends before its last byte.");
}
