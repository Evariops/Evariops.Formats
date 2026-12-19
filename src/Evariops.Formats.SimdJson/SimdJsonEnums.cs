namespace Evariops.Formats.SimdJson;

/// <summary>The kind of a JSON value.</summary>
public enum SimdJsonValueKind : byte
{
    /// <summary>Default (uninitialized) element.</summary>
    Undefined = 0,

    /// <summary>A JSON object.</summary>
    Object,

    /// <summary>A JSON array.</summary>
    Array,

    /// <summary>A JSON string.</summary>
    String,

    /// <summary>A JSON number (see <see cref="SimdJsonNumberType"/>).</summary>
    Number,

    /// <summary>The literal <c>true</c>.</summary>
    True,

    /// <summary>The literal <c>false</c>.</summary>
    False,

    /// <summary>The literal <c>null</c>.</summary>
    Null,
}

/// <summary>How a JSON number is stored once parsed.</summary>
public enum SimdJsonNumberType : byte
{
    /// <summary>The value is not a number.</summary>
    None = 0,

    /// <summary>Integer that fits in a signed 64-bit integer.</summary>
    Int64,

    /// <summary>Integer larger than <see cref="long.MaxValue"/> that fits in an unsigned 64-bit integer.</summary>
    UInt64,

    /// <summary>Number with a fraction or exponent, or integer outside the 64-bit range.</summary>
    Double,
}

/// <summary>The kind of token a <see cref="SimdJsonReader"/> is positioned on.</summary>
public enum SimdJsonTokenType : byte
{
    /// <summary>No token: before the first <see cref="SimdJsonReader.Read"/> or after the last one.</summary>
    None,

    /// <summary>The start of an object.</summary>
    StartObject,

    /// <summary>The end of an object.</summary>
    EndObject,

    /// <summary>The start of an array.</summary>
    StartArray,

    /// <summary>The end of an array.</summary>
    EndArray,

    /// <summary>A property name; the next token is its value.</summary>
    PropertyName,

    /// <summary>A string value.</summary>
    String,

    /// <summary>A number.</summary>
    Number,

    /// <summary>The literal <c>true</c>.</summary>
    True,

    /// <summary>The literal <c>false</c>.</summary>
    False,

    /// <summary>The literal <c>null</c>.</summary>
    Null,
}

/// <summary>
/// The SIMD kernel used for stage 1 (structural indexing and UTF-8 validation). With AVX2 or AVX-512 it also selects the
/// number batches. Internal: the parser picks the fastest kernel, and the runtime switches (<c>DOTNET_EnableAVX512=0</c>,
/// <c>DOTNET_EnableAVX2=0</c>...) turn kernels off.
/// </summary>
internal enum SimdJsonImplementation
{
    /// <summary>Picks the fastest kernel supported by the current CPU.</summary>
    Auto = 0,

    /// <summary>Portable scalar kernel (reference implementation, no SIMD).</summary>
    Scalar,

    /// <summary>128-bit kernel: SSSE3 on x86/x64, AdvSimd (NEON) on ARM64.</summary>
    Vector128,

    /// <summary>256-bit AVX2 kernel (x86/x64).</summary>
    Avx2,

    /// <summary>512-bit AVX-512 kernel (x64, requires AVX-512 F + BW).</summary>
    Avx512,
}
