# SimdJson performance

The READMEs give a few headline figures. This page has all of them: what each benchmark measures, where SimdJson is ahead and where it is not, and how to run the benchmarks yourself.

Two rules hold for every comparison on this page. Both sides do the same work on the same input, and their results are checked against each other: when the other side can do less, as simdjson's On-Demand API can, it is measured doing what SimdJson does. And every figure was measured on the machine below, for SimdJson as for the others: none comes from elsewhere. The figures for ARM64 have their own machine and [their own section](#on-an-apple-m4-pro).

## How the figures were measured

| | |
|:--|:--|
| Processor | AMD Ryzen 9 7950X: Zen 4, 16 cores, 32 threads, AVX-512 with VBMI2 |
| Memory | 64 GB |
| Storage | Samsung 9100 PRO (NVMe), XFS: all the data of this page |
| System | Linux 7.3 |
| .NET | 10.0.16 on one core, 11.0.1 for the multithreaded loads |
| C++ | GCC 16.2, `-O3` |
| Rust | 1.100.1 |
| Databases | ClickHouse 26.11.20.21, DataFusion 56.0.0 |
| HTTP | Kestrel of ASP.NET Core 11.0.1, loaded by wrk 4.2.0 |

On one core, the process is pinned to one logical processor whose SMT sibling is idle. A run is the best of 15 rounds of 100 ms, after 400 ms of warm-up, and each file is measured in processes of its own: the JIT shapes its code on the first documents it sees, and a file measured after another can come out up to 25 % apart. Runs differ by 2 to 5 % from one to the next; the comparisons with simdjson take the median of 3 processes per file and side.

The loads on many threads are timed as whole processes, from start to exit, and each figure is the median of 3 runs. Anything else running on the machine would show in them, so the scripts wait for the machine to be idle before each run, and run again any run after which it was not.

Throughput is in GB/s, 10⁹ bytes of JSON per second, and in MB/s for the loads, 10⁶ bytes of decompressed JSON per second. The reference files are simdjson's (`twitter.json`, `canada.json`...); [testing.md](testing.md#the-data) says where they come from.

## Parsing

### Against simdjson

[simdjson](https://github.com/simdjson/simdjson) is the C++ library whose algorithms SimdJson implements. Here both parse each file into their tape and stop there: simdjson's DOM parser, built with GCC, with the faster of its `icelake` and `haswell` kernels on each file, against SimdJson with its AVX-512 kernel. A [small C++ program](../../bench/compare/simdjson/harness.cpp) measures simdjson exactly as the benchmark program measures SimdJson.

| File | simdjson 5.0.1 | SimdJson | Difference |
|:--|--:|--:|--:|
| numbers | 2.12 | **3.05** | +44 % |
| canada | 1.80 | **2.37** | +32 % |
| mesh | 1.76 | **2.23** | +27 % |
| marine_ik | 1.91 | **2.13** | +12 % |
| twitterescaped | 3.88 | **3.92** | +1 % |
| github_events | **6.97** | 6.34 | −9 % |
| update-center | **5.32** | 4.79 | −10 % |
| gsoc-2018 | **9.44** | 8.32 | −12 % |
| citm_catalog | **6.87** | 6.01 | −13 % |
| twitter | **6.58** | 5.09 | −23 % |

The first four files are mostly floating-point numbers. Converting decimal text to the nearest `double` is the slow part of parsing them, and SimdJson converts eight numbers at a time with AVX-512 where simdjson converts them one by one ([how](architecture.md#numbers)). The other six are mostly strings and small objects. On twitterescaped, whose strings are full of `\u` escapes, the two are level; on the other five, simdjson is 9 to 23 % faster: its stage 2 reads memory without bounds checks, and the compiler keeps more of its state in registers than the JIT does for SimdJson's verifiable code.

The same comparison, reading the values after parsing, and without AVX-512:

| | Number files | Text files |
|:--|--:|--:|
| Parse only | +12 to +44 % | +1 to −23 % |
| Parse, then visit every value with elements (simdjson: its DOM elements) | +2 to +20 % | −9 to −25 % |
| Parse, then visit every value with `SimdJsonReader` | +15 to +42 % | −8 to −26 % |
| Parse only, without AVX-512 (`DOTNET_EnableAVX512=0`, against simdjson's `haswell` kernel) | +3 to +29 % | −13 to −28 % |

Both sides compute the same checksum over the values they visit, so they do the same work.

### Strings in place on x64

Strings that [stay in place](architecture.md#strings) came to x64 after the other figures of this page, which do not have them. What they change, against the version just before, on the same machine; AVX2 is the same processor with `DOTNET_EnableAVX512=0`:

| Parse only | AVX-512 | AVX2 |
|:--|--:|--:|
| JSONBench's events, `ParseMany` | +18 % | +35 % |
| JSONBench's events, one by one | +11 % | +9 % |
| update-center | +17 % | +19 % |
| github_events | +5 % | +6 % |
| twitter | +3 % | +6 % |
| gsoc-2018 | +2 % | +5 % |
| twitterescaped | −2 % | +7 % |
| D. Lemire's records, `ParseMany` | +1 % | +11 % |

The files of numbers and citm_catalog, mostly whitespace, do not take this path: they stay within 2 %, the noise of the measure. With AVX-512, neither do twitterescaped and D. Lemire's records, full of escapes. JSONBench's second query over 32 files, decompression included, on 32 threads, goes 5 % faster with AVX-512 and 34 % faster with AVX2; counting the documents, 1 to 3 % slower.

### Against System.Text.Json

System.Text.Json reads a document in two ways: `JsonDocument` builds a tree, as SimdJson does, and `Utf8JsonReader` walks the tokens. Both convert a value only when asked for it, so timing the parse alone would set all of SimdJson's work against part of theirs. Here every side parses, then reads every value: each string and property name as a .NET `string`, each number as a `double`. Before the benchmark runs, each side computes a checksum over the values it read, and the four must be equal. Measured with BenchmarkDotNet, .NET 10.0.16, in GB/s:

| File | `JsonDocument` | `Utf8JsonReader` | SimdJson, elements | SimdJson, `SimdJsonReader` | Elements against `JsonDocument` |
|:--|--:|--:|--:|--:|--:|
| numbers | 0.30 | 0.39 | 1.79 | **2.19** | 5.9× |
| canada | 0.27 | 0.40 | 1.46 | **1.75** | 5.4× |
| mesh | 0.24 | 0.33 | 1.22 | **1.53** | 5.1× |
| citm_catalog | 0.69 | 1.00 | 2.41 | **2.75** | 3.5× |
| twitterescaped | 0.54 | 0.73 | 1.16 | **1.21** | 2.1× |
| gsoc-2018 | 1.24 | 1.31 | 2.62 | **2.70** | 2.1× |
| twitter | 0.72 | 1.00 | 1.36 | **1.43** | 1.9× |
| github_events | 0.90 | 1.07 | 1.69 | **1.79** | 1.9× |
| update-center | 0.60 | 0.86 | 0.92 | **0.95** | 1.5× |

SimdJson's elements read every value 1.5 to 5.9 times as fast as `JsonDocument`, and `SimdJsonReader` 1.1 to 5.6 times as fast as `Utf8JsonReader`. The gap is widest on the files of numbers, which SimdJson converts eight at a time, and narrowest on text: there, much of the time goes to creating the .NET strings, the same ones on every side (0.14 to 6.7 MB per document). Read as UTF-8 spans in place, without a `string`, the same values go at 1.3 to 6.7 GB/s, and nothing is allocated (`SimdJson, UTF-8` in the benchmark).

### Numbers and allocations

- **Numbers.** Conversions are exact: every `double` matches `double.Parse` bit for bit. In a document made mostly of numbers, SimdJson leaves them aside while it builds the tape, then converts them eight at a time (`NumberBatch`). canada, mesh, numbers and marine_ik parse that way 1.5 to 1.9 times as fast as with one number at a time, with AVX-512 VBMI, and 1.4 to 1.8 times with AVX2 (`NumberBatchAvx2`, under `DOTNET_EnableAVX512=0`): the `phases` mode measures both, median of 3 runs.
- **Allocations.** None: parsing, walking the elements and reading with `SimdJsonReader` allocate 0 bytes on every file, once the parser's buffers have grown to the largest document.

## Typed reads and writes

Against System.Text.Json's source generator (`JsonSerializerContext`): the same models, the same inputs in memory, one core, the best of three runs of the `deserialize` and `serialize` modes. The models are in [`ReferenceModels.cs`](../../tests/Evariops.Formats.SimdJson.Tests/Serialization/ReferenceModels.cs).

| Read | System.Text.Json | SimdJson | Speedup | Allocated, STJ / SimdJson |
|:--|--:|--:|--:|--:|
| twitter (632 KB, 8 classes) | 0.633 ms | 0.276 ms | 2.3× | 365 / 359 KB |
| citm_catalog (1.7 MB, dictionaries) | 2.264 ms | 0.579 ms | 3.9× | 1,057 / 902 KB |
| canada (2.3 MB, `double[][][]`) | 10.89 ms | 2.23 ms | 4.9× | 8,734 / 2,620 KB |
| 30,000 points of 3 doubles | 7.53 ms | 2.30 ms | 3.3× | 1,919 / 1,406 KB |
| 100,000 records of D. Lemire's demo (NDJSON) | 42.6 ms | 16.7 ms | 2.6× | 85,100 / 36,818 KB |

| Write | System.Text.Json | SimdJson | Speedup |
|:--|--:|--:|--:|
| twitter | 0.160 ms | 0.080 ms | 2.0× |
| citm_catalog | 0.282 ms | 0.149 ms | 1.9× |
| canada | 7.81 ms | 3.29 ms | 2.4× |
| 30,000 points | 6.93 ms | 3.04 ms | 2.3× |

Reading allocates the objects it returns, and less than System.Text.Json does. Writing into a reused buffer allocates nothing, on both sides. System.Text.Json writes here with relaxed escaping, the closest to SimdJson's; its default escaping is slower still.

## Behind Kestrel

The figures above time the library alone. An API also pays for Kestrel, routing and its own code, so the question for an application is what is left of the gain behind a real server. `bench/Evariops.Formats.SimdJson.Kestrel` answers it: one minimal API, the same model, each library on its idiomatic path. System.Text.Json reads a `[FromBody]` parameter and writes `TypedResults.Ok` with its source generator; SimdJson reads a `SimdJsonBody<T>` parameter and writes `SimdJsonResults.Json`, from [Evariops.Formats.SimdJson.AspNetCore](../../src/Evariops.Formats.SimdJson.AspNetCore/README.md). A read answers `{"count":N}`, the same bytes for both.

Each measure starts its own server, pinned to 4 cores whose SMT siblings stay idle, and loads it with wrk, 8 threads and 64 connections, from 8 cores of the other CCD. After a warm-up of 5 seconds, it takes the best of three runs of 10 seconds. The CPU time and the allocations are the server's, per request, Kestrel's included. The bodies are arrays of objects of about 90 bytes.

| Operation | Body | System.Text.Json | SimdJson | Gain | CPU per request | Allocated per request | Peak memory |
|:--|--:|--:|--:|--:|--:|--:|--:|
| read | 200 B | 271,082 req/s | 299,862 req/s | +11 % | 9.5 → 8.6 µs | 1.9 → 1.1 KB | 121 → 120 MB |
| read | 2 KB | 173,307 req/s | 237,519 req/s | +37 % | 17.0 → 11.6 µs | 7.6 → 6.1 KB | 130 → 121 MB |
| read | 200 KB | 4,455 req/s | 9,126 req/s | +105 % | 874 → 402 µs | 656 → 570 KB | 159 → 192 MB |
| read | 2 MB | 225 req/s | 364 req/s | +62 % | 16.5 → 10.1 ms | 6.6 → 6.0 MB | 2,583 → 2,885 MB |
| write | 200 B | 301,533 req/s | 321,923 req/s | +7 % | 8.5 → 7.8 µs | 768 → 144 B | 121 → 126 MB |
| write | 2 KB | 217,198 req/s | 278,191 req/s | +28 % | 13.0 → 9.5 µs | 768 → 144 B | 122 → 126 MB |
| write | 200 KB | 8,195 req/s | 15,369 req/s | +88 % | 463 → 239 µs | 39.3 → 2.5 KB | 154 → 144 MB |
| write | 2 MB | 751 req/s | 1,490 req/s | +98 % | 5.03 → 2.57 ms | 588 → 39 KB | 176 → 313 MB |

What the table says:

- **Even small bodies gain**, because the server's other costs are small too: at 200 bytes, JSON is a good part of the 9 µs a request costs. The writes of 200 bytes vary most from one session to the next: +7 % here, +12 % in an earlier session.
- **From 200 KB on, a request costs about half the CPU time**, and the server answers about twice as many.
- **Allocations are the objects read, and little else.** Reading allocates less than System.Text.Json; writing allocates almost nothing, where System.Text.Json allocates what it uses to stream its output.
- **SimdJson holds more memory for large bodies.** A read keeps the whole body and its parser buffers, about ten times its size, while it parses; the pool keeps a few such parsers for the next requests. A write of a single value fills the response's memory whole before sending it: at 2 MB with 64 connections, the peak is 313 MB against 176 MB. `SimdJsonResults.Array` sends a sequence as it writes, every 64 KB, for large responses.

## Newline-delimited JSON

### D. Lemire's compressed NDJSON

In [Parsing compressed JSON at 40 GB/s](https://lemire.me/blog/2026/10/01/parsing-compressed-json-at-40-gb-s/), D. Lemire decompresses and parses 5 million small records (812 MB of NDJSON, 162 bytes each), then answers a query over them: how many records, how many are active, and the sum of the scores of the active records whose user has the `admin` tag. `bench/Evariops.Formats.SimdJson.CompressedNdjson` is his C++ demo, [simdjson_compressed_demo](https://github.com/simdjson/simdjson_compressed_demo), ported to C#: the same data, the same readers, the same options.

- **zstd and lz4**: the file holds frames of 256 KiB of JSON, each cut after a newline. It is mapped into memory, and N threads take frames, decompress them and parse their documents with `ParseMany`.
- **gzip**: one stream. One thread decompresses it in chunks of 1 MiB, N threads parse them.
- **Uncompressed**: N threads read slices of the file.

The demo reads the records with simdjson's On-Demand API, which visits the three fields of the query and skips the rest without converting it. SimdJson has no On-Demand API: it parses every record whole, every string unescaped and every number converted, before the query reads its three fields. So the comparison below is with a second build of the demo, made with simdjson's DOM API, which parses every record whole as well; [`bench/compare/lemire-demo`](../../bench/compare/README.md#d-lemires-compressed-ndjson-demo) makes it. Both builds of the demo and SimdJson give the same answer.

The clock runs from the opening of the file to the last document. SimdJson's threads are started once per process, before the clock of its first run: a new .NET thread is not handed back until it runs, and 32 of them started inside a run of 29 ms were not all running before 6 to 12 ms. The demo starts its threads inside each run, which costs it little: `std::thread` starts 32 of them in 0.5 ms on this machine. SimdJson decompresses with [ManagedCompressions](https://github.com/Evariops/ManagedCompressions) 0.5.0, also written in C#: zstd, lz4, and gzip with ManagedCompressions.Zlib. The demo, at commit 960e878, links simdjson 5.0.1, zstd 1.5.7, lz4 1.10.0 and the system's zlib, which is zlib-ng 2.3.3. Both read the files the demo's `make_data` writes.

The demo's figure is the median of 5 runs, each a process of its own. SimdJson's is warm: in each process, the best of the 5 runs after the first, then the median of 3 processes; the first run has [a section of its own](#the-first-run-and-native-aot). In MB/s:

| Input | Threads | Demo, DOM | SimdJson | Difference |
|:--|--:|--:|--:|--:|
| gzip | 1 | 1,437 | **1,591** | +11 % |
| gzip | 1 + 4 parsing | 4,584 | **5,807** | +27 % |
| zstd | 1 | **1,282** | 1,281 | −0.1 % |
| zstd | 16 | 16,752 | **17,698** | +6 % |
| zstd | 32 | **20,746** | 20,377 | −2 % |
| lz4 | 1 | 1,445 | **1,587** | +10 % |
| lz4 | 16 | 18,007 | **21,051** | +17 % |
| lz4 | 32 | 23,387 | **24,437** | +4 % |
| uncompressed | 1 | 1,887 | **2,012** | +7 % |
| uncompressed | 16 | 24,344 | **28,466** | +17 % |
| uncompressed | 32 | **34,393** | 32,297 | −6 % |
| *decompression only:* gzip | 1 | 4,952 | **6,005** | +21 % |
| *decompression only:* zstd | 1 | **3,406** | 3,135 | −8 % |
| *decompression only:* lz4 | 1 | 4,852 | **5,922** | +22 % |

On 32 threads, the figures move by a few percent from one pass to the next. The three rows of 32 threads come from a second pass of these configurations alone: in the first, SimdJson's compressed runs came out 5 to 7 % lower, which direct A/B runs of the same builds did not confirm.

**Up to 16 threads, SimdJson is ahead of the demo where parsing dominates**, by 6 to 17 %, and level with it on one thread with zstd. These records are short strings and small objects, the kind of document where simdjson leads on one core ([above](#against-simdjson)), but SimdJson's stage 1 is faster on them, about 26 cycles per block of 64 bytes against 32, and its stage 2 builds a few records per call (see [architecture](architecture.md)). On one thread, uncompressed, the demo handles a record in 86 ns, SimdJson in 81 ns.

**On 32 threads, the demo is ahead uncompressed**, by 6 %, and with zstd, by 2 %; SimdJson stays ahead with lz4. Two threads then share each core, and its six operations per cycle. On one thread, both take about 425 cycles per record, but SimdJson executes about 2,000 operations in them where the demo executes 1,470. On 32 threads, SimdJson's two threads use all six operations per cycle of their core (2 × 2,000 operations in 670 cycles), while the demo's use 4.6 of them: the demo has room left for its second thread, SimdJson has none, and only fewer operations would help. The extra operations are the bounds checks of verifiable code, the values that the JIT keeps in memory rather than in registers, and the checks of the element API.

**Where decompression dominates, SimdJson is ahead.** ManagedCompressions.Zlib inflates the gzip stream 21 % faster than zlib-ng, so with one thread inflating for four parsing threads, SimdJson runs 27 % faster. .NET's own zlib-ng, through `--zlib-ng`, inflates it at 5,031 MB/s, the speed of the demo's. ManagedCompressions decodes these lz4 frames 1.2 times as fast as the demo's lz4frame, whose frames hold blocks of up to 4 MiB that it decodes into a buffer of its own and then copies; libzstd decodes the zstd frames 1.1 times as fast as ManagedCompressions.

**What On-Demand is worth.** The demo as published, with On-Demand, runs 1.2 to 1.6 times as fast as its DOM build wherever parsing dominates: that is what skipping the fields that the query does not read saves on these records. Uncompressed, on 32 threads, it reaches 48 GB/s.

### The first run, and Native AOT

A new process starts its methods in tier 0, and compiles the hot ones again in the background, with dynamic PGO. On one thread the first run loses 9 to 14 % to that; on 16 or 32 threads, where a run lasts a few dozen milliseconds, it takes 2.6 to 4.4 times as long as the next ones. Native AOT compiles everything ahead of time: its first run is within 4 % of the next ones on one thread, and 9 to 18 % slower on 16 or 32 threads. Once the JIT has optimized the hot code for what it saw of the run, though, Native AOT is 10 to 20 % behind it. Same files and method as above, in MB/s:

| Input | Threads | JIT, first run | JIT, warm | Native AOT, first run | Native AOT, warm |
|:--|--:|--:|--:|--:|--:|
| gzip | 1 | 1,446 | **1,591** | 1,287 | 1,288 |
| gzip | 1 + 4 parsing | 4,258 | **5,807** | 4,674 | 4,822 |
| zstd | 1 | 1,104 | **1,281** | 1,067 | 1,111 |
| zstd | 16 | 6,549 | **17,698** | 13,557 | 15,734 |
| zstd | 32 | 6,825 | **20,377** | 15,978 | 18,412 |
| lz4 | 1 | 1,370 | **1,587** | 1,298 | 1,353 |
| lz4 | 16 | 8,168 | **21,051** | 15,989 | 18,427 |
| lz4 | 32 | 7,434 | **24,437** | 19,586 | 21,433 |
| uncompressed | 1 | 1,807 | **2,012** | 1,623 | 1,613 |
| uncompressed | 16 | 9,665 | **28,466** | 19,270 | 23,598 |
| uncompressed | 32 | 7,344 | **32,297** | 22,381 | 27,008 |

The benchmark's project file sets two options that these figures depend on: `OptimizationPreference=Speed` for Native AOT, which halves the time of lz4 decoding on one thread, and a call counting delay of 0 for the JIT, so that the hot methods reach tier 1 within a run of less than a second. Each run is a no-GC region, though parsing allocates nothing per document anyway.

### JSONBench: one billion documents

[JSONBench](https://github.com/ClickHouse/ClickBench/tree/main/json) loads a dataset of Bluesky events into databases, then times five queries over it. The dataset is 1,000 gzip files of one million JSON documents each, about 480 bytes per document: 134 GB compressed, 482 GB of JSON. A parser has no storage to load into, so SimdJson is compared with ClickHouse and DataFusion on two jobs that they can also do straight from the files, with results that must agree: validating every document, and answering the five queries. JSONBench itself, run on this machine for both databases, comes last, for reference.

Each side may use all 32 threads. Below 1,000 files, the files are read once before the runs, so that every side finds them in the page cache; 1,000 files do not fit in memory, so every side reads them from the disk.

#### Validating every document

The job: decompress the first N files, split them into lines, check that each line is valid JSON, its UTF-8 included, with an object at its root, and count the valid ones.

- **SimdJson**: `bench/Evariops.Formats.SimdJson.JsonBench`, on .NET 11. Each thread claims a file, decompresses it with ManagedCompressions.Zlib in 4 MiB chunks, and parses the complete lines of each chunk while they are in its cache. A thread with no file left parses chunks that the others hand over, so that a single file, or the last files of a load, still use every core.
- **ClickHouse**, in `clickhouse local`: `countIf(isValidUTF8(line) AND JSONType(line) = 'Object')` over the lines of the files. Its JSON functions do not check UTF-8, hence `isValidUTF8`.
- **serde_json**: what JSONBench's DataFusion loader does to each line before it writes Parquet, in a [Rust program](../../bench/compare/jsonbench/datafusion/src/main.rs): check the UTF-8, then parse with serde_json. One thread per file, decompressed with flate2 on zlib-rs.

| Files | Documents | Valid | SimdJson | ClickHouse | serde_json |
|--:|--:|--:|--:|--:|--:|
| 1 | 1,000,000 | 1,000,000 | 0.54 s | **0.50 s** | 0.70 s |
| 10 | 10,000,000 | 9,999,994 | **0.68 s** | 1.02 s | 0.73 s |
| 100 | 100,000,000 | 99,999,968 | **3.29 s** | 5.60 s | 3.94 s |
| 1,000 | 1,000,000,000 | 999,999,241 | **29.9 s** | 51.5 s | 36.9 s |

Most of that time goes to decompression. The same runs without the validation, decompressing and splitting the lines only:

| Files | SimdJson | ClickHouse | Rust, flate2 |
|--:|--:|--:|--:|
| 1 | 0.52 s | **0.50 s** | **0.50 s** |
| 10 | 0.64 s | 0.88 s | **0.52 s** |
| 100 | 2.85 s | 4.20 s | **2.58 s** |
| 1,000 | 26.4 s | 37.2 s | **23.5 s** |

- **Parsing a billion documents** adds 3.4 s to SimdJson's run, 13.3 s to serde_json's and 14.4 s to ClickHouse's.
- **zlib-rs inflates faster** than ManagedCompressions.Zlib: 23.5 s against 26.4 s for the billion.
- **One file is one gzip stream**, which one thread inflates in about half a second. SimdJson and ClickHouse parse its lines on other threads meanwhile; the Rust program parses them on the thread that inflates them.
- **The 759 invalid lines**, which SimdJson and ClickHouse both reject. 755 are pieces of documents longer than 64 KiB, which the dataset cut every 65,535 bytes, at times in the middle of a UTF-8 character. The other 4 are valid JSON, nested 2,163 levels deep: SimdJson and ClickHouse stop at 1,024 levels by default, while serde_json's limit of 128 does not apply when it parses into `IgnoredAny`, as JSONBench's loader does, so it accepts them. `--crosscheck` validates every line with System.Text.Json's `Utf8JsonReader` as well, with the same maximum depth: it accepts and rejects the same lines as SimdJson, all billion of them.

#### The five queries

JSONBench's five queries, answered from the same files:

1. the number of events per collection;
2. for the events that create a record, the number of events and of distinct users per collection;
3. the posts, reposts and likes created per hour of the day;
4. the three users who posted first;
5. the three users with the longest time between their first and last post.

- **ClickHouse** reads the files with `file(..., JSONEachRow)` in `clickhouse local`, with the five fields the queries read as its schema, and runs JSONBench's SQL.
- **DataFusion** reads them with its NDJSON reader and the same five fields, and runs the same SQL in its dialect.
- **SimdJson** parses every document whole, then the query, written by hand in C# ([`Query.cs`](../../bench/Evariops.Formats.SimdJson.JsonBench/Query.cs)), reads the five fields. Its hash tables keep their keys as UTF-8 in a few large arrays, and split the users into partitions that the threads merge in parallel.

The three must return the same rows, which the script checks after every run. They read a copy of the dataset without its 759 invalid lines, since DataFusion's reader stops at the first one.

The billion documents, read from the disk:

| Query | SimdJson | ClickHouse | DataFusion |
|:--|--:|--:|--:|
| 1. Events per collection | **30.9 s** | 55.4 s | 68.5 s |
| 2. Events and users per collection | **46.9 s** | 63.0 s | 94.1 s |
| 3. Events per hour | **31.5 s** | 58.0 s | 77.1 s |
| 4. First posters | **34.0 s** | 58.1 s | 82.8 s |
| 5. Longest activity | **33.9 s** | 58.3 s | 82.9 s |

100 files, from the page cache:

| Query | SimdJson | ClickHouse | DataFusion |
|:--|--:|--:|--:|
| 1. Events per collection | **3.46 s** | 5.85 s | 6.80 s |
| 2. Events and users per collection | **5.64 s** | 6.58 s | 8.96 s |
| 3. Events per hour | **3.48 s** | 6.07 s | 7.32 s |
| 4. First posters | **4.06 s** | 6.09 s | 7.71 s |
| 5. Longest activity | **3.88 s** | 5.98 s | 7.76 s |

- **On the billion documents**, SimdJson answers 1.3 to 1.8 times as fast as ClickHouse, and 2.0 to 2.4 times as fast as DataFusion.
- **Most of SimdJson's time is still the validation run's**: query 1 takes 30.9 s, 1.0 s more than decompressing and validating the same files.
- **Query 2 costs the most**, for every side: counting the distinct users of each collection adds 16 s to SimdJson's run, against 8 s to ClickHouse's. It is the query where ClickHouse comes closest.
- **On 1 and 10 files**, the time to start counts as much as the work. ClickHouse takes 0.8 to 0.95 s and DataFusion 0.94 to 1.19 s whatever the query; SimdJson takes 0.55 to 0.65 s on one file, and 0.71 to 1.09 s on ten, where ClickHouse answers query 2 first, in 0.95 s against 1.09 s.

#### JSONBench itself

For reference, JSONBench as published, run on this machine with ClickBench's scripts and queries: each database loads the files into its own storage, then runs each query three times, the first time cold. Its loads also store the data for any later query, which SimdJson does not, so these times compare with nothing above.

The loads, with the size of what each database stored:

| Files | ClickHouse | DataFusion, to Parquet |
|--:|--:|--:|
| 1 | 2.9 s, 100 MB | 1.5 s, 127 MB |
| 10 | 28.3 s, 1.0 GB | 1.8 s, 1.3 GB |
| 100 | 282 s, 17.8 GB | 11.8 s, 12.3 GB |

The five queries on the 100 files once loaded, the first run then the best of the other two:

| Query | ClickHouse | DataFusion |
|:--|--:|--:|
| 1. Events per collection | 0.010 s, 0.007 s | 3.78 s, 3.79 s |
| 2. Events and users per collection | 0.331 s, 0.264 s | 6.69 s, 6.67 s |
| 3. Events per hour | 0.075 s, 0.060 s | 5.48 s, 5.46 s |
| 4. First posters | 0.092 s, 0.060 s | 5.77 s, 5.76 s |
| 5. Longest activity | 0.089 s, 0.064 s | 5.78 s, 5.76 s |

- **Once loaded, ClickHouse answers in milliseconds**: its table gives the fields that the queries read their own types, and keeps the rows sorted by them. DataFusion's Parquet files still take seconds.
- **The load is what costs**: 282 s for ClickHouse to store 100 files, where SimdJson answers any of the five queries from the files in 3.5 to 5.6 s.
- **Both keep the 99,999,968 valid documents.** ClickHouse's script loads the 9 files with invalid lines again with errors allowed; DataFusion's loader skips the 32 lines it cannot parse.
- **1,000 files were not run**: at about 2.9 s per file, ClickHouse's load alone would take some 48 minutes.

## On an Apple M4 Pro

The same programs and the same rules, on ARM64. .NET has 128-bit NEON on this processor and nothing wider: no SVE, and so none of the 256-bit and 512-bit code that the figures above come from. Numbers are converted [one at a time](architecture.md#numbers).

| | |
|:--|:--|
| Processor | Apple M4 Pro: 10 performance cores, 4 efficiency cores |
| Memory | 48 GB |
| System | macOS 27.3, in high power mode |
| .NET | 10.0.16 on one core, 11.0.1 on several |
| C++ | Apple clang 21.0.0, `-O3`, simdjson's `arm64` kernel |

macOS does not pin a thread to a core, so on one core the scheduler chooses which. The other comparisons of this page (reading every value against System.Text.Json, Kestrel, JSONBench, the compressed inputs) were not run on this machine.

**Against simdjson**, parsing alone, in GB/s, the median of 3 processes per file and side:

| File | simdjson 5.0.1 | SimdJson | Difference |
|:--|--:|--:|--:|
| numbers | 1.98 | **3.03** | +53 % |
| mesh | 1.63 | **2.16** | +33 % |
| twitterescaped | 3.44 | **3.95** | +15 % |
| marine_ik | 1.75 | **2.00** | +14 % |
| github_events | 5.51 | **6.12** | +11 % |
| update-center | 4.89 | **5.39** | +10 % |
| canada | 1.80 | **1.97** | +9 % |
| gsoc-2018 | 6.12 | **6.67** | +9 % |
| twitter | 4.96 | **5.13** | +3 % |
| citm_catalog | 5.54 | 5.56 | 0 % |

Reading the values after parsing, both sides with the same checksum:

| | Number files | Text files |
|:--|--:|--:|
| Parse only | +9 to +53 % | 0 to +15 % |
| Parse, then visit every value with elements (simdjson: its DOM elements) | −4 to +35 % | −8 to +12 % |
| Parse, then visit every value with `SimdJsonReader` | +4 to +62 % | −8 to +12 % |

Most of the lead on text comes from strings that [stay in place](architecture.md#strings), which pays more here than [on x64](#strings-in-place-on-x64). `SIMDJSON_BENCH_STRINGS_IN_PLACE=0` measures `walk` without it: twitter, for instance, then parses 15 % slower.

**Typed reads and writes**, against System.Text.Json's source generator, the best of three runs:

| | System.Text.Json | SimdJson | Speedup |
|:--|--:|--:|--:|
| Read twitter | 0.813 ms | 0.214 ms | 3.8× |
| Read citm_catalog | 3.377 ms | 0.539 ms | 6.3× |
| Read canada | 10.35 ms | 2.19 ms | 4.7× |
| Read 30,000 points | 8.07 ms | 1.73 ms | 4.7× |
| Write twitter | 0.147 ms | 0.060 ms | 2.4× |
| Write citm_catalog | 0.236 ms | 0.113 ms | 2.1× |
| Write canada | 7.83 ms | 0.91 ms | 8.6× |
| Write 30,000 points | 6.72 ms | 1.13 ms | 6.0× |

The garbage collector takes a part of the reads that make many arrays, since each result is garbage for the next. Without its background collections (`DOTNET_gcConcurrent=0`), SimdJson reads canada in 1.60 ms and the points in 1.42 ms; System.Text.Json gains too, with 8.04 ms on canada. twitter and citm_catalog hardly change.

With .NET 11.0.1, System.Text.Json reads twitter in 0.753 ms and citm_catalog in 2.12 ms, so that SimdJson is 3.4 and 4.0 times as fast there. SimdJson takes 2.51 ms on canada and 1.96 ms on the points, for the same reason: without the background collections, it takes as long with both versions.

**On several cores**, the 5 million records of [D. Lemire's demo](#d-lemires-compressed-ndjson), uncompressed, warm, the median of 3 processes:

| Threads | MB/s | Against one thread |
|--:|--:|--:|
| 1 | 1,133 | |
| 2 | 2,247 | 2.0× |
| 4 | 4,418 | 3.9× |
| 8 | 8,088 | 7.1× |
| 10 | 9,401 | 8.3× |
| 14 | 11,136 | 9.8× |

Past 10 threads, the efficiency cores take part: the four of them add 18 %.

## Running the benchmarks

The benchmarks read data that is not in the repository, and download or write it the first time they need it: [testing.md](testing.md#the-data) says where it comes from.

`bench/Evariops.Formats.SimdJson.Benchmarks` has quick modes, timed with a `Stopwatch`, and BenchmarkDotNet suites:

```sh
B="dotnet run -c Release -f net10.0 --project bench/Evariops.Formats.SimdJson.Benchmarks --"
$B quick              # parsing, every kernel, against System.Text.Json
$B walk               # parse; parse and visit every value; parse and read with SimdJsonReader
$B stage1             # stage 1 alone, per kernel
$B phases             # stage 1, the tape, the number batches
$B ndjson [file]      # small documents, ns per document (JSONBench's by default)
$B deserialize        # typed reads, against System.Text.Json
$B serialize          # typed writes, against System.Text.Json
$B --filter "*ParseAndReadBenchmarks*"                                   # BenchmarkDotNet: parse and read, against System.Text.Json
$B --filter "*DeserializeBenchmarks*" "*SerializeBenchmarks*"
```

The quick modes take a list of files (`$B walk twitter canada`). Measure one file per process, as above. They pin themselves to logical processor 4, or the one `SIMDJSON_BENCH_CORE` names: pick one whose SMT sibling is idle. On macOS, which has no such pinning, they say so and go on. `SIMDJSON_BENCH_STRINGS_IN_PLACE=1` makes `walk` leave the [strings in place](architecture.md#strings) in every document that has text, whatever the processor, and `0` in none; without it, the parser chooses. They also raise their priority where the system allows it, which on Linux takes privileges; without them, they say so and go on.

Behind Kestrel, which needs [wrk](https://github.com/wg/wrk) and `taskset`:

```sh
K="dotnet run -c Release --project bench/Evariops.Formats.SimdJson.Kestrel -- run"
$K                                              # every size, read and write
$K --sizes 2000 --server-cpus 0-3 --client-cpus 8-15 --connections 64 --duration 10
```

The two loads:

```sh
# JSONBench: the files it does not find are downloaded first, about 135 MB each (134 GB for all 1,000)
J="dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.JsonBench --"
$J                      # validate the first file's million documents
$J 1000                 # validate a billion documents
$J 1000 --crosscheck    # also with System.Text.Json
$J 100 --query 2        # JSONBench's second query, on 100 files

# D. Lemire's demo: make-data writes the files (.ndjson, .gz, .zst or .lz4), run reads them (and writes a missing one
# first, with 1,000,000 records; without a file, artifacts/data/lemire/data.ndjson.zst)
C="dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.CompressedNdjson --"
$C make-data artifacts/data/lemire/data.ndjson.zst 5000000
$C run --threads 32 artifacts/data/lemire/data.ndjson.zst
$C run --threads 32 --repeat 6 artifacts/data/lemire/data.ndjson.zst      # the first run, then five warm ones
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 -p:IlcInstructionSet=native            # Native AOT
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 --self-contained -p:PublishAot=false  # the JIT
```

`run` takes the demo's options (`--raw`, `--decompress-only`, `--threads`) and a few of its own; the comment at the top of its `Program.cs` lists them.

The other side of each comparison, simdjson's harness, the DOM build of D. Lemire's demo, ClickHouse and DataFusion, is in [`bench/compare`](../../bench/compare/README.md), with the scripts that run both sides and check their results.
