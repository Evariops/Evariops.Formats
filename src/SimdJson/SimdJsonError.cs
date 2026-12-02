namespace SimdJson;

/// <summary>Error codes reported by <see cref="SimdJsonParser"/>. Parsing never allocates to report an error.</summary>
public enum SimdJsonError
{
    /// <summary>No error.</summary>
    None = 0,

    /// <summary>The input contains no JSON value (empty or only whitespace).</summary>
    Empty,

    /// <summary>The input is larger than the parser supports.</summary>
    Capacity,

    /// <summary>The document nests objects/arrays deeper than the configured maximum depth.</summary>
    DepthError,

    /// <summary>A string is opened but never closed.</summary>
    UnclosedString,

    /// <summary>A string contains an unescaped control character (below U+0020).</summary>
    UnescapedChars,

    /// <summary>The input is not valid UTF-8.</summary>
    Utf8Error,

    /// <summary>The document structure is invalid (unexpected character, missing comma, colon or bracket...).</summary>
    TapeError,

    /// <summary>A string contains an invalid escape sequence or an invalid surrogate pair.</summary>
    StringError,

    /// <summary>Invalid literal starting with 't'.</summary>
    TrueAtomError,

    /// <summary>Invalid literal starting with 'f'.</summary>
    FalseAtomError,

    /// <summary>Invalid literal starting with 'n'.</summary>
    NullAtomError,

    /// <summary>Invalid or out-of-range number.</summary>
    NumberError,

    /// <summary>Unexpected content after the root value.</summary>
    TrailingContent,

    /// <summary>The document ends before an array or object is closed.</summary>
    IncompleteArrayOrObject,
}

/// <summary>Exception thrown by the throwing parse methods.</summary>
public sealed class SimdJsonException : Exception
{
    /// <summary>Creates an exception for the given error code.</summary>
    public SimdJsonException(SimdJsonError error)
        : base(GetMessage(error))
    {
        Error = error;
    }

    /// <summary>Creates an exception with a custom message.</summary>
    public SimdJsonException(SimdJsonError error, string message)
        : base(message)
    {
        Error = error;
    }

    /// <summary>The error code.</summary>
    public SimdJsonError Error { get; }

    internal static string GetMessage(SimdJsonError error) => error switch
    {
        SimdJsonError.None => "No error.",
        SimdJsonError.Empty => "The input contains no JSON value.",
        SimdJsonError.Capacity => "The input is too large.",
        SimdJsonError.DepthError => "The document exceeds the maximum nesting depth.",
        SimdJsonError.UnclosedString => "A string is not closed.",
        SimdJsonError.UnescapedChars => "A string contains an unescaped control character.",
        SimdJsonError.Utf8Error => "The input is not valid UTF-8.",
        SimdJsonError.TapeError => "The JSON document has an invalid structure.",
        SimdJsonError.StringError => "A string contains an invalid escape sequence.",
        SimdJsonError.TrueAtomError => "Invalid literal (expected 'true').",
        SimdJsonError.FalseAtomError => "Invalid literal (expected 'false').",
        SimdJsonError.NullAtomError => "Invalid literal (expected 'null').",
        SimdJsonError.NumberError => "Invalid number.",
        SimdJsonError.TrailingContent => "Unexpected content after the root value.",
        SimdJsonError.IncompleteArrayOrObject => "The document ends inside an array or object.",
        _ => "Unknown error.",
    };
}
