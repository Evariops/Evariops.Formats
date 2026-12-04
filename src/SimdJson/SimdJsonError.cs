namespace SimdJson;

/// <summary>Error codes reported by <see cref="SimdJsonParser"/>. Parsing never allocates to report an error.</summary>
public enum SimdJsonError
{
    /// <summary>No error.</summary>
    None = 0,

    /// <summary>The input contains no JSON value (empty or only whitespace).</summary>
    Empty,

    /// <summary>The input is larger than the parser supports (2^30 - 1 bytes).</summary>
    InputTooLarge,

    /// <summary>The document nests objects/arrays deeper than the configured maximum depth.</summary>
    DepthExceeded,

    /// <summary>A string is opened but never closed.</summary>
    UnclosedString,

    /// <summary>A string contains an unescaped control character (below U+0020).</summary>
    UnescapedControlCharacter,

    /// <summary>The input is not valid UTF-8.</summary>
    InvalidUtf8,

    /// <summary>The document structure is invalid (unexpected character, missing comma, colon or bracket...).</summary>
    InvalidStructure,

    /// <summary>A string contains an invalid escape sequence or an invalid surrogate pair.</summary>
    InvalidEscape,

    /// <summary>Invalid literal: a value starting with 't', 'f' or 'n' is not <c>true</c>, <c>false</c> or <c>null</c>.</summary>
    InvalidLiteral,

    /// <summary>Invalid or out-of-range number.</summary>
    InvalidNumber,

    /// <summary>Unexpected content after the root value.</summary>
    TrailingContent,

    /// <summary>The document ends before an array or object is closed.</summary>
    IncompleteArrayOrObject,
}

/// <summary>Exception thrown by the throwing parse methods.</summary>
public sealed class SimdJsonException : Exception
{
    /// <summary>Creates an exception for the given error code (only the parser throws this exception).</summary>
    internal SimdJsonException(SimdJsonError error)
        : base(GetMessage(error))
    {
        Error = error;
    }

    /// <summary>The error code.</summary>
    public SimdJsonError Error { get; }

    internal static string GetMessage(SimdJsonError error) => error switch
    {
        SimdJsonError.None => "No error.",
        SimdJsonError.Empty => "The input contains no JSON value.",
        SimdJsonError.InputTooLarge => "The input is too large.",
        SimdJsonError.DepthExceeded => "The document exceeds the maximum nesting depth.",
        SimdJsonError.UnclosedString => "A string is not closed.",
        SimdJsonError.UnescapedControlCharacter => "A string contains an unescaped control character.",
        SimdJsonError.InvalidUtf8 => "The input is not valid UTF-8.",
        SimdJsonError.InvalidStructure => "The JSON document has an invalid structure.",
        SimdJsonError.InvalidEscape => "A string contains an invalid escape sequence.",
        SimdJsonError.InvalidLiteral => "Invalid literal (expected 'true', 'false' or 'null').",
        SimdJsonError.InvalidNumber => "Invalid number.",
        SimdJsonError.TrailingContent => "Unexpected content after the root value.",
        SimdJsonError.IncompleteArrayOrObject => "The document ends inside an array or object.",
        _ => "Unknown error.",
    };
}
