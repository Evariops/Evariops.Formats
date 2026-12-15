# SimdJson performance

The READMEs give a few headline figures. This page has all of them: what each benchmark measures, where SimdJson is ahead and where it is not, and how to run the benchmarks yourself.

Two rules hold for every comparison on this page. Both sides do the same work on the same input, and their results are checked against each other: when the other side can do less, as simdjson's On-Demand API can, it is measured doing what SimdJson does. And every figure was measured on the machine below, for SimdJson as for the others: none comes from elsewhere.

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

On one core, the process is pinned to one logical processor whose SMT sibling is idle. A run is the best of 15 rounds of 100 ms, after 400 ms of warm-up, and each file is measured in processes of its own: the JIT shapes its code on the first documents it sees, and a file measured after another can come out up to 25 % apart. Runs differ by 2 to 5 % from one to the next; the comparisons with simdjson take the median of 3 processes per file and side.

The loads on many threads are timed as whole processes, from start to exit, and each figure is the median of 3 runs. Anything else running on the machine would show in them, so the scripts wait for the machine to be idle before each run, and run again any run after which it was not.

Throughput is in GB/s, 10⁹ bytes of JSON per second, and in MB/s for the loads, 10⁶ bytes of decompressed JSON per second. The reference files are simdjson's (`twitter.json`, `canada.json`...); [testing.md](testing.md#the-data) says where they come from.

## Parsing

### Against simdjson

[simdjson](https://github.com/simdjson/simdjson) is the C++ library whose algorithms SimdJson implements. Here both parse each file into their tape and stop there: simdjson's DOM parser, built with GCC, with the faster of its `icelake` and `haswell` kernels on each file, against SimdJson with its AVX-512 kernel. A [small C++ program](../../bench/compare/simdjson/harness.cpp) measures simdjson exactly as the benchmark program measures SimdJson.

| File | simdjson 5.0.1 | SimdJson | Difference |
|:--|--:|--:|--:|
| numbers | 2.07 | **2.91** | +41 % |
| canada | 1.76 | **2.25** | +28 % |
| mesh | 1.70 | **2.12** | +25 % |
| marine_ik | 1.87 | **2.09** | +12 % |
| twitterescaped | 3.72 | **3.74** | +1 % |
| github_events | **6.86** | 6.04 | −12 % |
| update-center | **5.23** | 4.52 | −14 % |
| citm_catalog | **6.67** | 5.70 | −15 % |
| gsoc-2018 | **9.64** | 7.71 | −20 % |
| twitter | **6.34** | 4.82 | −24 % |

The first four files are mostly floating-point numbers. Converting decimal text to the nearest `double` is the slow part of parsing them, and SimdJson converts eight numbers at a time with AVX-512 where simdjson converts them one by one ([how](architecture.md#numbers)). The other six are mostly strings and small objects. On twitterescaped, whose strings are full of `\u` escapes, the two are level; on the other five, simdjson is 12 to 24 % faster: its stage 2 reads memory without bounds checks, and the compiler keeps more of its state in registers than the JIT does for SimdJson's verifiable code.

The same comparison, reading the values after parsing, and without AVX-512:

| | Number files | Text files |
|:--|--:|--:|
| Parse only | +12 to +41 % | +1 to −24 % |
| Parse, then visit every value with elements (simdjson: its DOM elements) | −2 to +18 % | −10 to −27 % |
| Parse, then visit every value with `SimdJsonReader` | +14 to +43 % | −11 to −28 % |
| Parse only, without AVX-512 (`DOTNET_EnableAVX512=0`, against simdjson's `haswell` kernel) | +3 to +27 % | −15 to −30 % |

Both sides compute the same checksum over the values they visit, so they do the same work.

### Against System.Text.Json

System.Text.Json reads a document in two ways: `JsonDocument` builds a tree, as SimdJson does, and `Utf8JsonReader` walks the tokens. Both convert a value only when asked for it, so timing the parse alone would set all of SimdJson's work against part of theirs. Here every side parses, then reads every value: each string and property name as a .NET `string`, each number as a `double`. Before the benchmark runs, each side computes a checksum over the values it read, and the four must be equal. Measured with BenchmarkDotNet, .NET 10.0.16, in GB/s:

| File | `JsonDocument` | `Utf8JsonReader` | SimdJson, elements | SimdJson, `SimdJsonReader` | Elements against `JsonDocument` |
|:--|--:|--:|--:|--:|--:|
| numbers | 0.31 | 0.40 | 1.74 | **2.21** | 5.7× |
| canada | 0.27 | 0.41 | 1.42 | **1.74** | 5.3× |
| mesh | 0.24 | 0.33 | 1.18 | **1.54** | 4.9× |
| citm_catalog | 0.69 | 0.98 | 2.32 | **2.73** | 3.3× |
| twitterescaped | 0.55 | 0.73 | 1.16 | **1.20** | 2.1× |
| gsoc-2018 | 1.24 | 1.33 | 2.53 | **2.67** | 2.0× |
| twitter | 0.72 | 0.99 | 1.36 | **1.43** | 1.9× |
| github_events | 0.90 | 1.09 | 1.65 | **1.75** | 1.8× |
| update-center | 0.60 | 0.87 | 0.93 | **0.97** | 1.5× |

SimdJson's elements read every value 1.5 to 5.7 times as fast as `JsonDocument`, and `SimdJsonReader` 1.1 to 5.6 times as fast as `Utf8JsonReader`. The gap is widest on the files of numbers, which SimdJson converts eight at a time, and narrowest on text: there, much of the time goes to creating the .NET strings, the same ones on every side (0.14 to 6.7 MB per document). Read as UTF-8 spans in place, without a `string`, the same values go at 1.2 to 6.6 GB/s, and nothing is allocated (`SimdJson, UTF-8` in the benchmark).

### Numbers and allocations

- **Numbers.** Conversions are exact: every `double` matches `double.Parse` bit for bit. In a document made mostly of numbers, SimdJson leaves them aside while it builds the tape, then converts them eight at a time (`NumberBatch`). canada, mesh, numbers and marine_ik parse that way 1.6 to 1.9 times as fast as with one number at a time, with AVX-512 VBMI, and 1.4 to 2 times with AVX2 (`NumberBatchAvx2`, under `DOTNET_EnableAVX512=0`): the `phases` mode measures both, median of 3 runs.
- **Allocations.** None: parsing, walking the elements and reading with `SimdJsonReader` allocate 0 bytes on every file, once the parser's buffers have grown to the largest document.

## Typed reads and writes

Against System.Text.Json's source generator (`JsonSerializerContext`): the same models, the same inputs in memory, one core, the best of three runs of the `deserialize` and `serialize` modes. The models are in [`ReferenceModels.cs`](../../tests/Evariops.Formats.SimdJson.Tests/Serialization/ReferenceModels.cs).

| Read | System.Text.Json | SimdJson | Speedup | Allocated, STJ / SimdJson |
|:--|--:|--:|--:|--:|
| twitter (632 KB, 8 classes) | 0.635 ms | 0.292 ms | 2.2× | 365 / 359 KB |
| citm_catalog (1.7 MB, dictionaries) | 2.292 ms | 0.617 ms | 3.7× | 1,057 / 902 KB |
| canada (2.3 MB, `double[][][]`) | 11.03 ms | 2.30 ms | 4.8× | 8,734 / 2,620 KB |
| 30,000 points of 3 doubles | 7.62 ms | 2.33 ms | 3.3× | 1,919 / 1,406 KB |
| 100,000 records of D. Lemire's demo (NDJSON) | 42.9 ms | 17.2 ms | 2.5× | 85,100 / 36,818 KB |

| Write | System.Text.Json | SimdJson | Speedup |
|:--|--:|--:|--:|
| twitter | 0.161 ms | 0.080 ms | 2.0× |
| citm_catalog | 0.282 ms | 0.153 ms | 1.8× |
| canada | 8.10 ms | 3.31 ms | 2.4× |
| 30,000 points | 7.00 ms | 3.04 ms | 2.3× |

Reading allocates the objects it returns, and less than System.Text.Json does. Writing into a reused buffer allocates nothing, on both sides. System.Text.Json writes here with relaxed escaping, the closest to SimdJson's; its default escaping is slower still.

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

[JSONBench](https://github.com/ClickHouse/ClickBench/tree/main/json) loads a dataset of Bluesky events into databases, then times five queries over it. The dataset is 1,000 gzip files of one million JSON documents each, about 480 bytes per document: 134 GB compressed, 482 GB of JSON. A parser has no storage to load into, so SimdJson is compared with ClickHouse and with the parsing of DataFusion's loader on a job that they can also do straight from the files, with results that must agree: validating every document.

Each side may use all 32 threads. Below 1,000 files, the files are read once before the runs, so that every side finds them in the page cache; 1,000 files do not fit in memory, so every side reads them from the disk.

#### Validating every document

The job: decompress the first N files, split them into lines, check that each line is valid JSON, its UTF-8 included, with an object at its root, and count the valid ones.

- **SimdJson**: `bench/Evariops.Formats.SimdJson.JsonBench`, on .NET 11. Each thread claims a file, decompresses it with ManagedCompressions.Zlib in 4 MiB chunks, and parses the complete lines of each chunk while they are in its cache. A thread with no file left parses chunks that the others hand over, so that a single file, or the last files of a load, still use every core.
- **ClickHouse**, in `clickhouse local`: `countIf(isValidUTF8(line) AND JSONType(line) = 'Object')` over the lines of the files. Its JSON functions do not check UTF-8, hence `isValidUTF8`.
- **serde_json**: what JSONBench's DataFusion loader does to each line before it writes Parquet, in a [Rust program](../../bench/compare/jsonbench/datafusion/src/main.rs): check the UTF-8, then parse with serde_json. One thread per file, decompressed with flate2 on zlib-rs.

| Files | Documents | Valid | SimdJson | ClickHouse | serde_json |
|--:|--:|--:|--:|--:|--:|
| 1 | 1,000,000 | 1,000,000 | 0.55 s | **0.50 s** | 0.70 s |
| 10 | 10,000,000 | 9,999,994 | **0.64 s** | 1.04 s | 0.73 s |
| 100 | 100,000,000 | 99,999,968 | **3.33 s** | 5.78 s | 4.02 s |
| 1,000 | 1,000,000,000 | 999,999,241 | **30.6 s** | 52.6 s | 37.1 s |

Most of that time goes to decompression. The same runs without the validation, decompressing and splitting the lines only:

| Files | SimdJson | ClickHouse | Rust, flate2 |
|--:|--:|--:|--:|
| 1 | 0.51 s | **0.50 s** | **0.50 s** |
| 10 | 0.63 s | 0.86 s | **0.52 s** |
| 100 | 2.95 s | 4.36 s | **2.61 s** |
| 1,000 | 27.5 s | 39.1 s | **24.2 s** |

- **Parsing a billion documents** adds 3.0 s to SimdJson's run, 12.8 s to serde_json's and 13.5 s to ClickHouse's.
- **zlib-rs inflates faster** than ManagedCompressions.Zlib: 24.2 s against 27.5 s for the billion.
- **One file is one gzip stream**, which one thread inflates in about half a second. SimdJson and ClickHouse parse its lines on other threads meanwhile; the Rust program parses them on the thread that inflates them.
- **The 759 invalid lines**, which SimdJson and ClickHouse both reject. 755 are pieces of documents longer than 64 KiB, which the dataset cut every 65,535 bytes, at times in the middle of a UTF-8 character. The other 4 are valid JSON, nested 2,163 levels deep: SimdJson and ClickHouse stop at 1,024 levels by default, while serde_json's limit of 128 does not apply when it parses into `IgnoredAny`, as JSONBench's loader does, so it accepts them. `--crosscheck` validates every line with System.Text.Json's `Utf8JsonReader` as well, with the same maximum depth: it accepts and rejects the same lines as SimdJson, all billion of them.

## Running the benchmarks

The benchmarks read data that is not in the repository: [testing.md](testing.md#the-data) says how to fetch it.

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

The quick modes take a list of files (`$B walk twitter canada`). Measure one file per process, as above. They pin themselves to logical processor 4, or the one `SIMDJSON_BENCH_CORE` names: pick one whose SMT sibling is idle. They also raise their priority where the system allows it, which on Linux takes privileges; without them, they say so and go on.

The two loads:

```sh
# JSONBench: tools/download-bluesky.sh 1000 fetches the 1,000 files (134 GB)
J="dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.JsonBench --"
$J 1000                 # validate a billion documents
$J 1000 --crosscheck    # also with System.Text.Json
$J 100 --query 2        # JSONBench's second query, on 100 files

# D. Lemire's demo: make-data writes the files (.ndjson, .gz, .zst or .lz4), run reads them
C="dotnet run -c Release -f net11.0 --project bench/Evariops.Formats.SimdJson.CompressedNdjson --"
$C make-data .data/lemire/data.ndjson.zst 5000000
$C run --threads 32 .data/lemire/data.ndjson.zst
$C run --threads 32 --repeat 6 .data/lemire/data.ndjson.zst      # the first run, then five warm ones
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 -p:IlcInstructionSet=native            # Native AOT
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 --self-contained -p:PublishAot=false  # the JIT
```

`run` takes the demo's options (`--raw`, `--decompress-only`, `--threads`) and a few of its own; the comment at the top of its `Program.cs` lists them.

The other side of each comparison, simdjson's harness, the DOM build of D. Lemire's demo, ClickHouse and DataFusion, is in [`bench/compare`](../../bench/compare/README.md), with the scripts that run both sides and check their results.
