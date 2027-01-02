# Evariops.Formats

[![CI](https://github.com/Evariops/Evariops.Formats/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Evariops/Evariops.Formats/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10 | 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)](https://dotnet.microsoft.com/download)

Data formats for .NET, as fast as the best native code, in nothing but C#.

The libraries in this repository have no native library and no P/Invoke. They trim, compile with Native AOT, and run wherever .NET runs.

SimdJson goes further: it has no `unsafe` code either. The runtime can verify every line of it, so a bug can throw or return a wrong value, but never read or write memory it does not own: that matters for code that reads what the outside world sends it.

## SimdJson

The first of them is a JSON parser. It brings the algorithms of [simdjson](https://github.com/simdjson/simdjson) to .NET, and generates typed reads and writes at build time, under System.Text.Json's rules.

```csharp
var parser = new SimdJsonParser();                 // keep it and reuse it: once warm, it allocates nothing
SimdJsonElement root = parser.Parse(utf8Json);
long id = root["user"u8]["id"u8].GetInt64();

User? user = parser.Deserialize<User>(utf8User);   // generated for a [SimdJsonSerializable] partial type
```

On an AMD Ryzen 9 7950X:

| Doing the same work as | SimdJson is |
|:--|:--|
| simdjson 5.0.1, the C++ library it comes from, parsing on one core | 12 to 44 % faster on numbers, level to 23 % slower on text |
| System.Text.Json, parsing and reading every value on one core | 1.5 to 5.9 times as fast as `JsonDocument`, 1.1 to 5.6 times as fast as `Utf8JsonReader` |
| System.Text.Json's source generator, typed reads and writes | 2.3 to 4.9 times as fast to read, 1.9 to 2.4 times to write |
| System.Text.Json behind Kestrel, a minimal API on 4 cores | 7 to 37 % more requests per second for bodies of 200 bytes to 2 KB, 62 to 105 % more from 200 KB |
| ClickHouse and serde_json, decompressing and validating JSONBench's billion documents on 32 threads | 29.9 s, where ClickHouse takes 51.5 s and serde_json 36.9 s |
| ClickHouse and DataFusion, answering JSONBench's five queries from its files | 31 to 47 s for the billion documents, where ClickHouse takes 55 to 63 s and DataFusion 69 to 94 s |

Each comparison gives both sides the same input and the same job, and checks that they agree on the result. All were measured on the same machine: [the figures, and how to reproduce them](docs/simdjson/performance.md).

**[Start with SimdJson's README](src/Evariops.Formats.SimdJson/README.md)**, then [its recipes](docs/simdjson/recipes.md) for request bodies, streams and the like. For the curious: [how it works](docs/simdjson/architecture.md), [its performance](docs/simdjson/performance.md), [how it is tested](docs/simdjson/testing.md).

## Parquet

The bytes of [Apache Parquet](https://parquet.apache.org/), read and written: footers, page headers and indexes, every encoding, Snappy and GZIP, modular encryption. Spans in, spans out, with no I/O, no threads and no pooled memory: the layer an engine builds its reader and its writer on. **[Its README](src/Evariops.Formats.Parquet/README.md)** has an example and says what it leaves to its caller.

## Packages

| Package | Format |
|:--|:--|
| [Evariops.Formats.SimdJson](src/Evariops.Formats.SimdJson/README.md) | JSON: SIMD parsing, a forward reader, typed reads and writes generated at build time |
| [Evariops.Formats.SimdJson.AspNetCore](src/Evariops.Formats.SimdJson.AspNetCore/README.md) | JSON for ASP.NET Core: request bodies and responses read and written by SimdJson, in minimal APIs and MVC |
| [Evariops.Formats.Parquet](src/Evariops.Formats.Parquet/README.md) | Parquet's bytes: metadata, encodings, Snappy and GZIP, encryption |

Every package targets .NET 10 and .NET 11, and each release goes to [nuget.org](https://www.nuget.org/profiles/Evariops).

## Building from source

You need the .NET 11 SDK and the .NET 10 runtime. Nothing else: the tests read public data that the repository does not hold, and their first build downloads it, in a few seconds.

```sh
dotnet build Evariops.Formats.slnx -c Release
dotnet test --project tests/Evariops.Formats.SimdJson.Tests -c Release
dotnet test --project tests/Evariops.Formats.Parquet.Tests -c Release
```

[CONTRIBUTING.md](CONTRIBUTING.md) has the rest: the layout of the repository, pull requests and releases. [SECURITY.md](SECURITY.md) says how to report a vulnerability.

## License

[MIT](LICENSE). Each package's README credits the work it builds on: SimdJson's [credits](src/Evariops.Formats.SimdJson/README.md#credits). This project is not affiliated with or endorsed by the simdjson project.
