# How SimdJson works

What happens between a span of UTF-8 bytes and the values your code reads, how typed reads and writes are generated, and why the library is memory-safe without giving up SIMD. The last section maps all of it to the source files.

## Two passes

SimdJson parses the way [simdjson](https://github.com/simdjson/simdjson) does, in two passes over the input.

**Stage 1** finds the structure of the document without understanding it. It reads the input 64 bytes at a time with SIMD instructions and marks the *structural* characters: braces, brackets, colons, commas, and the first character of every value. On the way, it validates the UTF-8.

```
{"id": 42, "tags": ["a", "b"], "ok": true}
^^   ^ ^ ^ ^     ^ ^^  ^ ^  ^^ ^   ^ ^   ^
```

**Stage 2** walks those marks in order and writes the *tape*: an array of 64-bit words, one per value, two for a number. The top byte of a word says what it is, the rest holds its payload. The tape of the document above:

```
 0  r  → 14             the root, and where the tape ends
 1  {  → 13, 3 members  an object, and the word after its end
 2  k  "id"             a property name: its offset and length in the string buffer
 3  l                   an int64, whose value is the next word
 4     42
 5  k  "tags"
 6  [  → 10, 2 items
 7  "  "a"              a string value
 8  "  "b"
 9  ]  → 6
10  k  "ok"
11  t                   true
12  }  → 1
13  r  → 0
```

Strings are unescaped into a second buffer, and the tape points to them. Once both are written, parsing is over, and everything else reads them: elements and the forward reader. Typed reads mostly do without stage 2 ([below](#typed-reads-and-writes)).

Two passes cost less than one would. Stage 1 does the same work on every block, with few branches that depend on the data, so the processor seldom guesses wrong; stage 2 then jumps from structural to structural instead of looking at every byte.

## Stage 1

Stage 1 exists in four versions, or *kernels*: AVX-512, AVX2, 128-bit (NEON on ARM64, SSSE3 on x64) and scalar. The parser picks the best one the processor supports when it starts. The runtime's switches turn kernels off: `DOTNET_EnableAVX512=0` falls back to AVX2, `DOTNET_EnableAVX2=0` to the 128-bit kernel, `DOTNET_EnableHWIntrinsic=0` to the scalar one, which the tests use as the reference.

For each block of 64 bytes, a SIMD kernel classifies every byte with table lookups on its two halves (`vpshufb` on x64, `TBL` on ARM64) and produces bit masks: one bit per byte for quotes, backslashes, operators and whitespace. From those masks, the rest is arithmetic on 64-bit integers. Backslashes tell which quotes are escaped. A carry-less multiplication by all ones (`PCLMULQDQ` on x64, `PMULL` on ARM64) turns the mask of real quotes into the mask of the bytes inside strings, so an operator inside a string is not taken for a structural. NEON has no instruction that gathers one bit per byte, as `pmovmskb` does on x64: on ARM64, the kernel turns the classes of the 64 bytes into their masks together, with a bit transposition (`UZP`, `SLI`, `SRI`). UTF-8 is validated on the same blocks, with J. Keiser and D. Lemire's algorithm.

The last step turns the mask of structurals into a list of their positions. With AVX-512 VBMI2, `vpcompressb` does it for a whole block at once; other processors find the set bits one by one. As in simdjson, a block's positions are written at the next turn of the loop, while the next block is classified: the long chain of that step then waits for nothing.

The loop is written once, generic over a struct that implements `IBlockClassifier<T>`. The JIT compiles a separate copy for each kernel and inlines the kernel into it, so the abstraction costs nothing. NEON alone has a loop of its own, which does the same work: in the shared one, the JIT keeps in memory what goes from a block to the next, and each block waited for the writes of the block before. The last block is a partial one. With AVX2, the last 64 bytes of the text are classified, or its two halves, which overlap, when it has less, and the bits are moved to their place: copied into a block a few bytes at a time, they would make the load that follows wait for every one of these writes, which a short document would feel. AVX2 does with the copy, onto the stack and padded with spaces, when the end of the text is beyond ASCII or when the text has less than 8 bytes, and the other kernels always do. NEON avoids the wait in a text of less than 128 bytes, where a table lookup puts the spaces after the end; behind two whole blocks the wait does not show, and the copy costs less. Stage 1 also copies the documents whose [strings stay in place](#strings).

## Stage 2 and the tape

Stage 2 is a state machine written with `goto`, which keeps it iterative: no recursion, whatever the depth of the document. Before it starts, it checks that the document ends with the closing bracket the first one calls for, which guarantees that every value is followed by another structural.

It needs no stack either. While a container is open, its opening word on the tape holds the position of the container around it; when the container closes, that word gets its final content, the position of the end and the number of items. Property names have a type of their own, `k`, distinct from string values, so every word says what it is, and the forward reader needs no stack either.

The parser owns three buffers and reuses them from one parse to the next: the structural positions, one `uint` per input byte; the tape, sized after stage 1 to `min(length + 3, 2 × structurals + 2)` words; and the strings, one byte per input byte. `ParseMany` adds a fourth, the structural characters, one byte per input byte, which it allocates the first time it needs them. Strings that [stay in place](#strings) add the backslashes of the input, one bit per byte. Once they have grown to the largest document, parsing allocates nothing.

All told, a parser holds about 10 bytes per byte of the largest document it has read, for JSON of short objects, and 13 at most, when every byte is a structural: 4 for the positions, 1 for the strings, and 8 per word of tape. `ParseMany` adds one when it needs the characters, and the strings that stay in place an eighth. When a buffer is too small, it grows by half at least, so that documents each a little larger than the last do not allocate every time: a parser that has read such a sequence holds up to half more than those figures, 19.5 bytes per byte at the very worst, or 21 with `ParseMany`. `EnsureCapacity` sizes the buffers exactly. `SimdJsonParser.RetainedBytes` gives the exact figure.

## Strings

Most strings have no escape, and are copied 32 bytes at a time, or 64 with AVX-512 past the first block, until the closing quote. When a block holds short escapes (`\n`, `\"`...), AVX-512 VBMI decodes all of them at once with a byte permutation and a compression (`vpermi2b`, `vpcompressb`). Without AVX2, strings are copied 16 bytes at a time; on ARM64, the quote is found in a mask of four bits per byte, which one `SHRN` makes. Runs of `\uXXXX` are decoded four at a time with SSSE3 or NEON. Surrogate pairs are joined, and a lone surrogate such as `\uD800` is refused.

**In place**, for documents that have text, on ARM64 and on x64 with AVX2 or AVX-512. There, stage 2 does not read the strings at all. Stage 1, which has the whole input in its registers anyway, writes it to the string buffer as it goes, with one bit per backslash. Each string is then already where the tape can point at it. Its length comes from the structurals: only whitespace separates a string from the next one, so the last quote before that position closes it. Stage 2 keeps the position of the next backslash, and one comparison per string tells whether it holds an escape. Only those strings are read: they are unescaped where they are, from the first backslash on, which always makes them shorter. The copying loop writes whole vectors, so the 64 bytes after the closing quote are then put back from the input.

The copy takes the whole input, numbers and whitespace included, so it does not pay everywhere, and where it pays depends on the processor. The parser looks at up to 32 samples of 64 bytes spread over the document and applies the rule of its platform:

- **ARM64** copies when an eighth of the bytes at least are letters.
- **AVX2** wants two fifths of letters. On Zen 4, whose L1 cache is four times smaller than the M4 Pro's, the copy costs more, and a document with many numbers would pay for it and then convert them [in batches](#numbers), which has no use of it.
- **AVX-512** also wants a backslash in less than one sample in twelve. Whether the next string has an escape is a branch that the processor cannot predict in a document full of them, and the AVX-512 string parser does without it.

On x64, documents of less than 256 bytes are left out too: the choice would cost them more than it saves. Stage 2 also differs there. Inlined whole, the number parser takes registers that x64 does not have (15, against 31 on ARM64), so only short numbers are converted inline and the others go through a call.

Everywhere else, and for inputs of 32 MiB or more, strings are copied one by one. Typed reads never copy: they do without the tape and take the strings from the text.

## Numbers

Converting decimal text into the nearest `double` is the slowest part of parsing a document full of numbers, so SimdJson has two ways to do it.

**One at a time**, as stage 2 meets them. Integers are parsed directly. A decimal number goes through Clinger's fast path when its digits and exponent are small enough for one exact floating-point operation, and through Eisel-Lemire's algorithm otherwise, with a table of 128-bit powers of five generated by `tools/GeneratePowersOfFive.cs`. On x86, a number of up to 16 characters is converted in a few SIMD instructions. On ARM64, which has no batches, stage 2 does so for the numbers of arrays, up to 21 characters: their length comes from the position of the next structural, one `TBL` lines the digits up without the point, and pairwise additions sum them. More than 19 significant digits take an exact slow path. The result matches `double.Parse` to the last bit, at about 10 ns for a 17-digit number.

**Eight at a time**, after stage 2, for documents full of numbers. Stage 1 tells which documents those are: three samples of 32 structurals show whether at least one structural in six starts a number. If so, stage 2 does not parse the numbers: it notes where each one is in the input and on the tape. `NumberBatch` then converts them eight at a time with AVX-512 VBMI. It reads their structure from per-byte class masks, lines their digits up with one byte permutation, sums them with `pmaddubsw` and `pmaddwd`, and divides by a power of ten with correct rounding. Without AVX-512 VBMI, `NumberBatchAvx2` does the same in 256-bit registers. The lanes they cannot handle (exponents, more than 18 digits, values next to a rounding boundary, invalid numbers) go back to the one-at-a-time parser. Number-heavy files parse 1.7 to 2 times faster this way.

Documents with scattered numbers keep parsing them in place, while their bytes are still in the L1 cache. So do documents with fewer than 64 structurals, without sampling: they hold at most 31 numbers, which would gain at most 7 % from a batch, while sampling costs about 18 % of a 480-byte document.

## Reading the tape

A `SimdJsonElement` is 16 bytes: the parser's buffers, a position on the tape, and the *generation* of the parse it came from. Each parse, successful or not, bumps the generation, so an element kept from an earlier parse throws instead of reading another document's values. Whatever else writes over the tape or replaces it does the same: the next document of a stream, `EnsureCapacity`. Its methods read the tape directly: an object's members are the words between its start and its end, and the number of items is in its first word.

`SimdJsonReader` walks the tape forward, token by token. Since every word says what it is, it keeps no stack and `Skip` jumps over a container in one step, using the end position its first word holds. It is the fastest way to visit every value of a parsed document.

`ParseMany` reads newline-delimited JSON and concatenated documents. It runs stage 1 once over the whole input, then stage 2 as the documents are read. For it, stage 1 also writes the character of each structural next to its position, in a fourth buffer, so that stage 2 reads the commas, colons and brackets in order rather than from the input at each position. When the strings stay in place, stage 1 does not write them, and stage 2 reads the input.

Stage 2 builds small documents a few at a time: one call goes on to the next document while it has written fewer than 64 tape words, and the documents lie one after the other on the tape. This saves the call and its checks for each record, about 3 % of the operations on D. Lemire's records of 162 bytes. It stops at a few documents on purpose. The code that reads a document right after its parse tests the same values that stage 2 just went through, a boolean or the length of an array, and the CPU predicts those branches from its recent history. With twenty documents per call, that history no longer holds the document's parse when its turn comes, and the mispredictions undo the gain.

A stream is a struct, and `foreach` enumerates a copy of it. The structural positions do not change while the copies go on, but the tape does: each copy remembers the generation it gave its last document, and when the parser's differs, another one has written over the tape, so it builds its next documents again from the positions.

`SimdJsonLines` reads one document per line on several cores. The input is cut at the first newline past every 128 KiB, and each task takes the next block with a parser of its own. Finding the cut needs no parse, because JSON allows no newline in a string; a document over several lines is refused wherever it falls, so that the result does not depend on the cuts. The block and what its parser writes stay in the L2 cache, which is why a single task already parses up to 15 % faster than `ParseMany` over 64 MiB. Larger blocks were no faster. A block that fails is read again line by line, from the line at fault: stage 1 checks its whole input first, and the caller must get the lines before. The blocks are taken in order, so once one has failed and those taken before it are read, the first failure is known. A parser belongs to a task's block and never to a thread, and goes back to the pool of the static methods at the end.

## Typed reads and writes

Typed reads and writes come from a Roslyn source generator that ships in the package. For each type marked `[SimdJsonSerializable]`, it applies System.Text.Json's rules at build time (members, names, constructors, attributes) and writes the implementation of `ISimdJsonSerializable<T>`: two static methods, one to read the type and one to write it.

**Reading** does without the tape. A typed read visits the document once, in order, and knows what it expects, so a tape would only be written to be read once. Stage 1 runs as for `Parse`, then the generated code goes from structural to structural with `SimdJsonReader`, which reads each value from the text when it is asked for it. This makes typed reads 1.1 to 1.5 times as fast as going through a tape, and twice as fast on arrays of floats.

For each object, the generated code loops over the properties, switches on the length of each name, then on its bytes read as a single integer, reads the value with the right type and assigns it. After a member, it first compares the text with the name of the next one: most documents have their members in the order of the type, and the switch is then never reached. Nested types call each other's generated code directly.

A type of more than 12 members is read, and written, by several methods of 12 members at most. The JIT follows 1024 locals in a method, those of the methods it inlines included, and stops inlining when it reaches them: in a single method for 40 members, every access to the reader and every assignment after the 14th was a call. Split, such a type is read 1.15 times as fast and written 1.25 times as fast.

The JIT also gives each method a budget for what it inlines, in proportion to its size. The write of an array or a list whose elements go to the writer one by one is therefore a method that it is told not to inline. Inlined in a small caller, which had spent its budget on the way, the loop was left with calls to the writer for each element, and for each comma too. Apart, arrays of `int`, `short` and `char` are written 1.5 to 2 times as fast, and those of small objects 1.3 to 1.7 times.

Nothing is accepted that a parse would refuse. The reader checks the commas, the colons, the closing brackets and the depth as it goes, literals when it reaches them, and what `Skip` passes over as thoroughly as the rest. When anything is wrong, whatever it is, the read does not say why. It is thrown away, stage 2 builds the tape from the same positions, and the generated code runs again on it. So a read that fails takes both ways, and errors, messages and paths come from the tape alone. The generated code is the same for both: `SimdJsonReader` tests which one it is on.

The tape is still the first choice in two cases:

- **A type written by hand** may need it, to look at a whole object with `GetElement` for instance. It says that it does not with `ReadsWithoutTape`. The first read that meets a type that needs the tape starts again on it, and the parser remembers it for the root type.
- **Coordinates**, on processors that have batches: when three samples of 16 structurals show that one in four starts a number of 17 characters or more, as in GeoJSON, the batches of the previous section gain more than the tape costs.

An array of numbers has a loop of its own. Its length is known in advance, since its numbers and commas alternate. The loop keeps the text and the positions in registers, where the general one writes the state of the reader for each number, and makes a number of up to 16 characters straight into the type of the elements. On x64, arrays of 20 `double` are read 1.2 times as fast as by the general loop, and arrays of 200 `int` or `long` 1.5 times as fast as in batches. Only arrays of 48 numbers or more, of which one in four at least is longer than that, go through the same batches, 128 at a time, without a tape: eight numbers along the array tell. The length of the other arrays is not known, unless they are short and of strings and numbers. After the first element, the reader knows how many structurals it took: if the others are made like it, as objects of one type often are, it finds their commas and the closing bracket at that distance from each other, up to 64 of them, and makes room for exactly as many. Otherwise, it makes room for as many as the rest of the text could hold, when that is at most 16 times what it has read, and doubles the room when it is not. An array that grows without a known length does so in arrays from the shared pool, and is copied once, at its exact size. A wrong guess costs a copy: the elements are read and checked one by one all the same.

A value whose text is asked for (`TryReadRawValue`) is a slice of the input: the reader skips the value, which validates it, and knows where it started and ended. On the tape, only numbers keep the place of their text, and the structural positions may be gone, used up by the batches. So the reader follows the tokens in both, the tape and the text, from the last one it found: whatever the number of values, the text is gone through once.

The strings of the members marked `[SimdJsonRepeated]` go through a table of 4,096 places that the whole process shares. The hash of a string's bytes gives its one place, and the string there is either the same, and returned, or replaced. Nothing is chained, so strings chosen to collide only make each other miss, and what the table holds never passes 1.2 MB. There is no lock: a string never changes, and .NET publishes a reference after the object it points to, so a thread sees a whole string or the one before.

A `decimal`, and a `float` in the rare case where rounding the `double` again would be off, is read from the number's text. The tape builder used for typed reads keeps that text's offset in the tape word, and the one behind `Parse` does not pay for it, since the choice is a type argument. A `decimal` of up to 18 digits and a `Guid`, read with two vectors, have a path of their own; .NET's `Utf8Parser` reads the other forms, or refuses them. A `decimal` of up to 16 characters and the usual forms of a date, `YYYY-MM-DDThh:mm:ss` with a fraction and an offset or without them, are read with one or two vectors and no loop. Stage 1 tells whether the document has any backslash to look for. The name of an enum value goes through a hash of its length and of three of its bytes, which the generator has chosen so that each name has a place of its own, then one comparison: with a switch, names in no particular order are mispredicted, and take 1.4 times as long.

A string that is all ASCII, as most are, is widened. The others have a transcoder of their own (`Utf8Text`), since .NET's validates the bytes again and then goes character by character. Each character is made where its last byte is, from that byte and the two before it, whatever its length: a block of 32 bytes is loaded four times, one byte apart, and each lane has all it needs. The lanes of the other bytes are then squeezed out, with `vpcompressw`, or 8 lanes at a time with a shuffle from a table. NEON makes the two bytes of each lane apart, sixteen lanes at a time, then zips them. Nothing depends on where characters start, so nothing branches on the text, but for characters beyond U+FFFF. With AVX-512, strings beyond ASCII are made 1.2 to 2.4 times as fast as by .NET. Without it, the longer ones are 1.2 to 1.6 times as fast, those of a word gain nothing, and short ones full of emoji are slower.

**Members that the type does not have** are skipped, but checked: the document has to be valid as a whole. A string without a backslash, a number or a literal is checked where it stands, since stage 1 has seen the bytes of the string and the literal was compared when it was reached. For the rest, with AVX2 or NEON, `SkippedText` does it without a look at each token. The first characters of 32 tokens go side by side in a register, or in two with NEON, and two shuffles give the kinds of tokens that may follow each of them, one bit per kind: one test checks 32 pairs. Two things depend on more than a pair: a comma is followed by a name in an object and by a value in an array, and a bracket closes one of its kind. The brackets, taken one by one, tell where containers start and end, and a mask checks all the commas between two of them. Numbers are checked and not converted, and escapes are looked for once the end is known. The first four members go one by one, since many objects have no more. A type that reads the identifier and the text of the tweets of twitter.json, and nothing else, reads it 1.3 times as fast as with a look at each token; one that reads only its last member, 1.45 times.

**Writing** copies each property name as a UTF-8 literal that already holds its quotes, colon and comma. Dates follow System.Text.Json's ISO 8601 format; the date and the time are seven numbers of two digits, converted and put between their separators together. A `decimal` of up to eight digits is converted at once, and its decimals written again one byte further to make room for the point. An integer of 13 digits or more, as identifiers and timestamps are, has its digits made 16 at a time. The names of an enum are in a table, by value, with 16 or 32 bytes each, all of which are copied: neither the value nor the length is a branch, and values in no particular order are written more than twice as fast as with a switch.

A `double` or a `float` is written with the shortest digits that parse back to the same value, byte for byte as `TryFormat` writes it. One product, value × 10^-k, gives an integer of 16 or 17 digits and a fraction, and tells whether the multiple of ten next to it still reads as the same number: that is the shortest form if so, the nearest integer otherwise. The digits are made 16 at a time in a register, a mask counts the zeros at their end, and a shuffle makes room for the point, so that nothing depends on a branch the CPU cannot predict. When a comparison is too close to call, which takes a value exactly halfway or a bad draw in 2⁵⁰, Ryu does the work again from the start, and .NET for a `float`. Integers skip all this, and so do numbers from 0.0001 to 10⁷ with up to eight decimals, as most are: the number is rounded to a multiple of 10⁻⁸, and if that multiple gives the same number again, its digits are the shortest form. Two doubles of that size are less than 10⁻⁸ apart, so that no other multiple does. A `float` below 2²⁰ does the same, with fewer decimals as it grows. Alone, such a `double` is written twice as fast as the general way, and such a `float` 1.4 times. Against Ryu and a layout byte by byte, numbers are written 1.4 to 2.2 times as fast, integers 2.6 times, and an embedding of 1,536 `float`, which .NET formatted before, 3 times.

An array or a list of `double` or `float` is written eight numbers at a time with AVX-512, four with AVX2, and one of `long` eight at a time with AVX-512 (`NumberArrayFormatter`). From 0.0001 to 2⁵³, or to 2²⁴ for a `float`, the power of ten fits in 64 bits, so the product and every comparison are exact, and all the numbers go through the same instructions. The place of each character then depends on three things only: the power of ten, how many digits are missing in front, and the sign. A table gives the shuffle for each combination, and one store writes the comma, the sign, the point and the digits. Other numbers are written alone. The coordinates of GeoJSON are arrays of two numbers: four of them are written at a time, brackets included. Against one number at a time, arrays of `double` are written 2.6 to 2.9 times as fast, those of `float` 3.8 times, canada.json 2.7 times, and timestamps in `long` 1.5 times. With AVX2, it is 1.3 to 1.4 times for `double`, 2.4 to 3.4 times for `float` and 1.7 times for canada.json. An array of fewer than 3 to 8 numbers gains nothing, nor do integers of 32 bits, which take a few cycles each: these are written one at a time. On ARM64, whose vectors hold two `double` and do not multiply them exactly, the numbers of an array go one at a time through the same product and the same table, in general-purpose registers, and neither the rounding nor the length is a branch. After four numbers of few decimals in a row, the next ones take the short path of a number alone, which is faster for them. On an Apple M4 Pro, arrays of long numbers are written 1.2 to 1.9 times as fast as one number at a time, and the others at the same speed.

A string is checked for escapes and narrowed to bytes in the same pass, up to 32 characters at a time. When it has something else than plain ASCII, `Utf16Text` starts again: each character gets a lane of 32 bits, where its one to three bytes are made, or the two characters of its short escape, or half of the four bytes of a surrogate pair, and `vpcompressb` squeezes out what the lanes do not use. Accents, Japanese and escapes are written 1.4 to 3 times as fast as with a search for the escapes and .NET's transcoder, and text full of emoji at about the same speed. Without AVX-512, lanes of 16 bits do the same for the characters below U+0800, and .NET transcodes the text from the first one past it. NEON has both: sixteen characters at a time in lanes of 16 bits below U+0800, eight at a time in lanes of 32 bits for any text, and `TBL` squeezes the bytes out with tables. On an Apple M4 Pro, strings of 100 characters are written 5 times as fast in French, 2.5 times in Russian and in Japanese, and 1.5 times when full of emoji. The same loops are compiled a second time for `EscapeHtml`, with two more comparisons for its characters; typed writes of text with it are about 1.9 times as fast as with a search for each escape. Strings given in UTF-8 are copied and checked the same way, 32 bytes at a time with AVX2 and 16 without (`Utf8StringWriter`), and only those that are not ASCII are then validated: by .NET, or with the checks of stage 1 on ARM64, where such strings are written 6 to 7 times as fast for it. A `decimal` of at most 64 bits of digits and 8 decimals, and a `DateTime` that is not local, are written eight digits at a time in a register. .NET writes the others, and the tests check that both give the same bytes.

**A document is written back** by `WriteTo` and `ToJsonString` in one loop over its tape, whose words alone say where commas and colons go. Strings are checked for escapes and copied in the same pass, 32 bytes at a time, or 16 without AVX2. Numbers that follow one another in an array, and arrays of two numbers, go to `NumberArrayFormatter`, but for a `double` that is an integer: it is written alone, with the `.0` that makes it a `double` again. With an `ISimdJsonItemOrder`, the same loop goes from item to item of each array in the order that it gives, and comes back after the array: the places of the items, in a pooled buffer, are all that is moved. `ToJsonString` writes into the buffer of a shared serializer, then makes the string at its exact size. Against a search for the escapes followed by a copy, and one number at a time, documents of text are written 1.1 to 1.8 times as fast, and documents of numbers 1.8 to 2.8 times with AVX-512, 1.5 to 1.9 times with AVX2.

The figures of this section come from x64, but for those of the Apple M4 Pro. The NEON versions of `SkippedText`, `Utf8Text`, the dates, the `decimal` values and the shuffles that lay out digits were chosen on the instructions that they save, counted under an emulator: they have not been compared on an ARM64 processor with what they replaced.

One trap of ARM64 costs time without a trace in the code: the JIT makes a vector of two general-purpose registers with `INS`, which keeps the rest of the register, and so waits for whatever was computed there before. In a loop, each turn then waits for the previous one. `FreshVector` clears the register first; arrays of `double` were written 10 to 15 % slower without it.

The static methods of `SimdJsonSerializer` keep parsers and serializers from one call to the next. Nothing belongs to a thread, since an `async` caller goes on with another one: any thread takes an instance and any thread puts it back. Documents up to 16 KB and writes use a few slots, with no counter to share, where a search starts at the slot of the current processor. The parsers of larger documents are counted, and hold 64 MiB together at most. A serializer keeps up to 1 MiB of output; past that, its buffer comes from the shared `ArrayPool` and goes back to it at the end of the call.

When a read fails, the generated code returns at once with an error code. The JSON path of the value at fault is computed from its tape position, and only when an exception is built: the `TryDeserialize` that returns the code alone never pays for it, and the one that gives the exception builds it without throwing it.

## Safety

The library is verifiable code. It compiles without `AllowUnsafeBlocks` and uses only constructs the runtime can check: spans, array indexers, `Vector*.Create(span)`, `CopyTo(span)`, `BinaryPrimitives` and constant `ReadOnlySpan<byte>` tables. An analyzer refuses the rest at build time: `Unsafe`, `MemoryMarshal`, `CollectionsMarshal`, `NativeMemory`, `Marshal`, and the unchecked `Vector*.LoadUnsafe` and `StoreUnsafe` ([`BannedSymbols.txt`](../../src/Evariops.Formats.SimdJson/BannedSymbols.txt)).

There is one exception, in `CodeUnits`: `MemoryMarshal.Cast` between `char` and `ushort`, because no vector loads from a span of `char`, or stores to one. The span it gives has the same length and the same bounds checks, and any two bytes make a valid `ushort` and a valid `char`, so it cannot reach other memory.

So every access to a buffer is checked. In valid use the checks never fail: the bounds each loop relies on are proven in comments, and the tests run 20,000 mutated documents through every kernel. If one of those proofs were ever wrong, the result would be an exception, never a read or a write outside the parser's buffers. [performance.md](performance.md#what-verifiable-code-cost) compares this code with a first version that used pointers.

The code the generator writes into your assemblies follows the same rules, and its tests check that it holds no unsafe code, pointer or banned API. Its one escape hatch is `[UnsafeAccessor]`, a type-checked call to a member C# would not let it call otherwise. It uses it in two places: to call an `init` accessor outside an object initializer, so that a member the JSON lacks keeps its initial value, and to call a constructor that does not set the type's `required` members, which the generated code then checks itself. That breaks encapsulation, not memory safety.

## Where the code is

| Path | What it holds |
|:--|:--|
| `SimdJsonParser.cs` | the entry point: buffers, kernel selection, `Parse`, `TryParse`, `ParseMany` |
| `SimdJsonParser.Deserialize.cs` | typed reads: `Deserialize`, `TryDeserialize`, root arrays, `DeserializeMany` |
| `SimdJsonLines.cs`, `Internal/LineBlocks.cs` | one document per line, on several cores |
| `SimdJsonElement.cs`, `SimdJsonEnumerators.cs` | random access to the tape, and the struct enumerators |
| `SimdJsonReader.cs` | the forward reader, and the typed reads the generated code calls |
| `SimdJsonReader.WithoutTape.cs` | the reader on the text and its structurals, without a tape |
| `SimdJsonReader.Numbers.cs`, `Internal/NumberScratch.cs` | arrays of numbers |
| `SimdJsonSerializer.cs`, `SimdJsonWriter.cs` | typed writes and the buffer they reuse; the minified UTF-8 writer |
| `SimdJsonWriter.Numbers.cs`, `Internal/NumberArrayFormatter.cs`, `NumberArrayFormatter.Avx2.cs`, `NumberArrayFormatter.Neon.cs`, `NumberArrays.cs` | writing arrays of numbers, and arrays of pairs |
| `SimdJsonWriter.Document.cs` | writing a parsed document back |
| `ISimdJsonSerializable.cs`, `SimdJsonSerializableAttribute.cs` | what the source generator implements |
| `SimdJsonRepeatedAttribute.cs`, `SimdJsonSkippableAttribute.cs` | the attributes that System.Text.Json does not have |
| `Internal/Stage1.cs`, `Stage1.Neon.cs` | the block loop of stage 1 and the one of ARM64, the bit arithmetic, the extraction of positions |
| `Internal/Avx512Classifier.cs`, `Avx2Classifier.cs`, `Vector128Classifier.cs`, `ScalarClassifier.cs` | the four kernels |
| `Internal/TapeBuilder.cs`, `TapeBuilder.InPlace.cs` | stage 2, its variant that leaves the numbers to the batches, and the one that leaves the strings in place |
| `Internal/StringParser.cs` | unescaping |
| `Internal/NumberParser.cs`, `NumberBatch.cs`, `NumberBatchAvx2.cs` | numbers, one at a time and eight at a time |
| `Internal/DoubleFormatter.cs`, `ValueFormatter.cs` | writing doubles and floats, decimals and dates |
| `Internal/Iso8601.cs` | reading dates, and dropping the zeros that .NET writes at the end of their fraction |
| `Internal/JsonStringWriter.cs`, `Utf16Text.cs`, `Utf16Text.Neon.cs`, `Utf8StringWriter.cs`, `Utf8Validation.cs` | writing strings: plain ASCII, the others, and those given in UTF-8 |
| `Internal/Escaping.cs` | the characters that strings escape, with `EscapeHtml` and without |
| `Internal/Utf8Text.cs` | making strings from the text |
| `Internal/CodeUnits.cs` | the one use of `MemoryMarshal`, and ASCII in UTF-16 to bytes |
| `Internal/ValueParser.cs` | reading decimals and GUIDs |
| `Internal/SkippedText.cs` | checking the values that nobody reads, 32 tokens at a time |
| `Internal/ByteMask.cs`, `FreshVector.cs` | what NEON and SSE do differently: the mask of a comparison, a vector made from two registers |
| `Internal/InlineBuffers.cs` | small buffers that are not a `stackalloc` |
| `Internal/RepeatedStrings.cs` | the strings of the members marked `[SimdJsonRepeated]` |
| `Internal/SharedSlots.cs`, `LargeParsers.cs` | what the static methods keep between calls, for any thread |
| `Internal/TapeType.cs` | the layout of a tape word |
| `Internal/TapePath.cs` | the JSON path of a tape position, for the errors of typed reads |
| `obj/tables/*.g.cs` | the tables of powers of five, of Ryu, and of the shuffles of text and numbers, which the build has the programs of `tools/` write (`tools/SimdJsonTables.proj`) |
| `PublicAPI.*.txt`, `BannedSymbols.txt` | the public API, which the build checks, and the APIs the library may not use |

These paths are under `src/Evariops.Formats.SimdJson/`. The source generator is in `src/Evariops.Formats.SimdJson.SourceGeneration/`: `ModelBuilder` applies System.Text.Json's rules, `Emitter` writes the code, `NamingPolicies` holds the naming algorithms, and `Diagnostics` the errors `SIMDJSON001` to `SIMDJSON007`. It targets netstandard2.0, as Roslyn requires, and ships in the package under `analyzers/dotnet/cs`.
