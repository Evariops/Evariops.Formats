# Evariops.Formats

[![CI](https://github.com/Evariops/Evariops.Formats/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/Evariops/Evariops.Formats/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10 | 11](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4.svg)](https://dotnet.microsoft.com/download)

Data formats for .NET, in fully managed C#: no native library and no P/Invoke, and code that the runtime can verify
(no `unsafe`, no `Unsafe` or `MemoryMarshal`).

## Packages

| Package | Format |
|:--|:--|
| [Evariops.Formats.SimdJson](src/Evariops.Formats.SimdJson/README.md) | JSON: SIMD parsing with the algorithms of simdjson, a forward reader, typed reads and writes generated at build time |

Nothing is on nuget.org yet: a release keeps its package as an artifact of its CI run.

## Getting started

```csharp
using Evariops.Formats.SimdJson;

var parser = new SimdJsonParser();                        // reusable, one per thread
SimdJsonElement root = parser.Parse(utf8Json);            // ReadOnlySpan<byte> in, no allocation
long id = root["user"u8]["id"u8].GetInt64();

User? user = parser.Deserialize<User>(utf8User);          // typed reads and writes
string json = SimdJsonSerializer.SerializeToString(user);

[SimdJsonSerializable]                                    // their code is generated at build time
public sealed partial record User(long Id, string Name);
```

The package's [README](src/Evariops.Formats.SimdJson/README.md) covers the API, the typed reads and writes, and how
they differ from System.Text.Json.

## Performance

On one core of an AMD Ryzen 9 7950X, SimdJson parses the reference files at 1.9 to 6.5 GB/s, 16% to 82% faster than
simdjson 4.6.11 (C++) measured the same way. Its typed reads are 2.3 to 5.7 times as fast as System.Text.Json's source
generator, its typed writes 1.8 to 3 times. Every figure and how to reproduce it:
[docs/simdjson/performance.md](docs/simdjson/performance.md).

## Requirements

.NET 10 or .NET 11. SimdJson has SIMD kernels for x64 (AVX-512, AVX2, SSSE3) and ARM64 (NEON), and a scalar kernel
for any other processor.

## Documentation

- [Evariops.Formats.SimdJson](src/Evariops.Formats.SimdJson/README.md): usage, the API, typed reads and writes, the
  known limitations.
- [How it works](docs/simdjson/architecture.md): stage 1, the tape, numbers and strings, the source generator, and why
  the library is memory-safe.
- [Performance](docs/simdjson/performance.md): every benchmark, the method, and how to run it.
- [Tests](docs/simdjson/testing.md): what the tests check, and the data they read.
- [Contributing](CONTRIBUTING.md): building, testing, pull requests and releases; [reporting a vulnerability](SECURITY.md).

## License

[MIT](LICENSE). SimdJson ports the algorithms of [simdjson](https://github.com/simdjson/simdjson) (MIT), the double
formatting of [Ryu](https://github.com/ulfjack/ryu) (Apache-2.0 or BSL-1.0), and the naming policies and ISO 8601
dates of [System.Text.Json](https://github.com/dotnet/runtime) (MIT): see the package's
[credits](src/Evariops.Formats.SimdJson/README.md#credits).

This project is not affiliated with or endorsed by the simdjson project.
