# Comparisons with other implementations

The programs and scripts behind the comparisons of [docs/simdjson/performance.md](../../docs/simdjson/performance.md): what each other implementation runs, so that it does the same work as SimdJson, on the same input, with a result that can be checked against SimdJson's. They need tools the rest of the repository does not: a C++ compiler and CMake, Rust, Python 3, and ClickHouse, which `jsonbench/setup.sh` downloads. All of them read their data from `$SIMDJSON_DATA_DIR`, `artifacts/data` by default, where the tests and benchmarks of the repository put theirs.

## simdjson

`simdjson/harness.cpp` measures simdjson's DOM parser exactly as the `walk` mode of `bench/Evariops.Formats.SimdJson.Benchmarks` measures SimdJson: the same warm-up and rounds, pinned to the same logical processor, the same checksum over every value. On macOS, which pins nothing, the scheduler chooses the core. On ARM64, the kernel is `arm64`, the default there.

```sh
# simdjson.h and simdjson.cpp from simdjson's release v5.0.1 (singleheader/)
g++ -O3 -DNDEBUG -std=c++17 -I. -o harness bench/compare/simdjson/harness.cpp simdjson.cpp
./harness artifacts/data/jsonexamples/twitter.json icelake haswell
dotnet bench/Evariops.Formats.SimdJson.Benchmarks/bin/Release/net10.0/Evariops.Formats.SimdJson.Benchmarks.dll walk twitter
```

## D. Lemire's compressed NDJSON demo

The demo reads its records with simdjson's On-Demand API, which skips what its query does not ask for; SimdJson parses every record whole. `lemire-demo/make-dom.py` adds a build of the demo with simdjson's DOM API, which parses every record whole too, and `lemire-demo/compare.py` runs both builds of the demo and SimdJson on the demo's own files.

```sh
git clone https://github.com/simdjson/simdjson_compressed_demo demo && git -C demo checkout 960e878
python3 bench/compare/lemire-demo/make-dom.py demo
cmake -S demo -B demo/build -DCMAKE_BUILD_TYPE=Release && cmake --build demo/build
mkdir -p artifacts/data/lemire-demo && cd artifacts/data/lemire-demo
../../../demo/build/make_data data.ndjson.gz 5000000 && gzip -dc data.ndjson.gz > data.ndjson
../../../demo/build/make_data data.ndjson.zst 5000000 && ../../../demo/build/make_data data.ndjson.lz4 5000000
cd ../../..
dotnet build bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release
dotnet publish bench/Evariops.Formats.SimdJson.CompressedNdjson -c Release -f net11.0 -r linux-x64 -p:IlcInstructionSet=native -o aot
LEMIRE_DEMO=demo SIMDJSON_AOT=aot/Evariops.Formats.SimdJson.CompressedNdjson python3 bench/compare/lemire-demo/compare.py
```

## JSONBench

[JSONBench](https://github.com/ClickHouse/ClickBench/tree/main/json) loads a billion Bluesky events into databases, then times five queries. A parser has no storage to load into, so `jsonbench/run.py` gives SimdJson, ClickHouse and the Rust side two tasks they can all do from the dataset's files, and checks that they get the same results:

- `count`: decompress, split the lines, validate every document (strict UTF-8, a JSON object, 1,024 levels at most) and count the valid ones. ClickHouse runs `isValidUTF8` and `JSONType` over the lines in `clickhouse local`; the Rust side, `jsonbench-files validate`, is the parsing of JSONBench's DataFusion loader without its Parquet: serde_json.
- `queries`: JSONBench's five queries, answered from the files. ClickHouse reads them with `JSONEachRow` in `clickhouse local`, DataFusion with its NDJSON reader (`jsonbench-files files-query`), SimdJson with the queries written by hand on its parsed documents (`--query` in `bench/Evariops.Formats.SimdJson.JsonBench`). They read the clean sets that `setup.sh` writes: the dataset without its 759 broken documents, at which DataFusion's reader would stop.

`jsonbench/official.py` runs JSONBench itself for ClickHouse and DataFusion, with ClickBench's scripts and queries: the load into each system's storage, then the queries.

```sh
tools/download-bluesky.sh 1000              # 134 GB
bench/compare/jsonbench/setup.sh            # ClickHouse, the Rust program, SimdJson's, the clean sets
python3 bench/compare/jsonbench/run.py count 1 10 100 1000
python3 bench/compare/jsonbench/run.py queries 1 10 100
python3 bench/compare/jsonbench/official.py 1 10 100 1000
```

The scripts wait for the machine to be quiet before each run, and run again any run after which it was not: other work on the machine shows in the figures of all three.
