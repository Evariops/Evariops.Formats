; Shipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

## Release 0.1.0

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
SIMDJSON001 | SimdJson | Error | The type, and the types that contain it, must be partial
SIMDJSON002 | SimdJson | Error | The member cannot be serialized
SIMDJSON003 | SimdJson | Error | An attribute is not supported
SIMDJSON004 | SimdJson | Error | No constructor can be used
SIMDJSON005 | SimdJson | Error | Two members have the same JSON name
SIMDJSON006 | SimdJson | Error | The kind of type is not supported
SIMDJSON007 | SimdJson | Error | The generator failed on a type (a bug of the generator)
