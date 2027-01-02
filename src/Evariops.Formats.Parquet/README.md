# Evariops.Formats.Parquet

The bytes of [Apache Parquet](https://parquet.apache.org/) for .NET 10 and 11, read and written: footers, page headers and page indexes, every encoding of the standard, Snappy and GZIP, modular encryption.

It is the layer under a Parquet reader or writer, not one: there is no `ReadTable` here. It takes spans and gives spans back. It opens no file, starts no thread, and keeps no memory pool: the caller reads the bytes, gives every destination and every working buffer, and decides what runs beside what. That is what an engine with its own I/O, memory budget and batches needs from a format library, and what makes each piece usable, and tested, alone.

The API may still change between releases before 1.0.

## Requirements

.NET 10 or .NET 11, and no native library. Its one dependency is [System.IO.Hashing](https://www.nuget.org/packages/System.IO.Hashing), the runtime's own, for GZIP's CRC-32.

```sh
dotnet add package Evariops.Formats.Parquet
```

## Reading a page

A Parquet file ends with its footer, the footer's length and a magic. The footer says where each column chunk lies, a chunk is pages one after the other, and a page is a header then its values:

```csharp
using Evariops.Formats.Parquet.Encodings;
using Evariops.Formats.Parquet.Metadata;

byte[] file = File.ReadAllBytes("customers.parquet");
int length = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(file.Length - 8));
ParquetFooter footer = ParquetFooter.Read(file.AsMemory(file.Length - 8 - length, length));

// The second column of the first row group: INT32, required, uncompressed, in one page.
ColumnChunkMetadata chunk = new ChunkDirectory(footer).Chunk(rowGroup: 0, column: 1);
ReadOnlySpan<byte> bytes = file.AsSpan((int)chunk.Start);
PageHeader page = PageHeader.Read(bytes);

int[] values = new int[page.ValueCount];
DeltaBinaryPacked.Decode32(bytes.Slice(page.HeaderLength, page.CompressedPageSize), values);
```

A real reader also checks what it slices, decompresses, and reads the levels that say where the nulls and the lists are. [WholeFile.cs](https://github.com/Evariops/Evariops.Formats/blob/main/tests/Evariops.Formats.Parquet.Tests/Files/WholeFile.cs), in the tests, does all of it for every type, encoding and page version, with this package's public API alone.

## What it holds

| Namespace | What is in it |
|:--|:--|
| `Metadata` | the footer, read by indexing it rather than whole, and written; the schema as a tree, with each column's path and levels; column chunks, statistics, page headers, the offset and column indexes, Bloom filter headers |
| `Encodings` | PLAIN's big-endian decimals, the RLE and bit-packing hybrid, the deprecated BIT_PACKED, DELTA_BINARY_PACKED, DELTA_LENGTH_BYTE_ARRAY, DELTA_BYTE_ARRAY, BYTE_STREAM_SPLIT, ALP; which of them the standard gives each type |
| `Codecs` | Snappy, both ways; GZIP and DEFLATE, decompression |
| `Encryption` | the modules of AES_GCM_V1 and AES_GCM_CTR_V1, their AAD, the file's algorithm |
| `Geospatial` | the bounding box and types of WKB values, as the statistics of GEOMETRY and GEOGRAPHY hold them |
| `Thrift` | the compact protocol the metadata is written in |

What it leaves to its caller:

- **ZSTD, LZ4_RAW, Brotli, and GZIP's compression**: the runtime and packages such as [ManagedCompressions](https://www.nuget.org/profiles/Evariops) have them, and which one to use, at which level, in how much memory, is the caller's choice.
- **The keys of an encrypted file**: where they come from and how long they live. `ChunkDirectory` asks for a column's metadata through `IChunkMetadataDecryptor`.
- **ALP's search**: `Alp.WriteVector` writes a vector from values already encoded as integers.

## Files nobody vouches for

Every length, offset, count and width a file gives is checked before it addresses anything. Two exceptions come out of a hostile file, `ParquetFormatException` and `ParquetUnsupportedException`, both of them `ParquetException`, and nothing else does.

The kernels of bit-packing, delta, byte stream split, Snappy and DEFLATE address memory through references and pointers, each past a check of its lengths: this package has `unsafe` code, unlike [Evariops.Formats.SimdJson](https://www.nuget.org/packages/Evariops.Formats.SimdJson).

## How it is tested

Against the [reference files of apache/parquet-testing](https://github.com/apache/parquet-testing), written by other implementations: every page of every column decoded and held to the values beside the files, to twin columns in another encoding, to checksums, statistics and page indexes; the encrypted ones with their documented keys; the malformed ones, and thousands of mutations, read or refused. The encodings and codecs are also held to their definitions, a value at a time, on every vector path: AVX-512, AVX2, 128-bit, NEON and scalar.

## License

[MIT](https://github.com/Evariops/Evariops.Formats/blob/main/LICENSE). Not affiliated with or endorsed by the Apache Software Foundation.
