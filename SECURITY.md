# Security policy

## Reporting a vulnerability

Report it privately: open the repository's **Security** tab and choose **Report a vulnerability**. This creates an
advisory that only you and the maintainers can see. Please do not open a public issue, which cannot be taken back.

Include the input that reproduces the problem and the call that reads or writes it.

## What counts as a vulnerability

SimdJson is built to read untrusted JSON. Any of these is a bug, and is treated as one:

- on any input, an exception other than the documented ones, a hang, a stack overflow, or memory that grows beyond
  what the input and the documented limits explain;
- data of an earlier parse or of another document returned where the documentation promises an exception;
- invalid JSON accepted, or a typed read that runs a setter or a constructor with a value that stands for an error.

The library is verifiable code: no `unsafe`, no `Unsafe` or `MemoryMarshal` (a build-time check), so an access out of
its buffers is an exception, never a read or a write of other memory. How that holds, and what the source generator
writes into user assemblies, is set out in
[docs/simdjson/architecture.md](https://github.com/Evariops/Evariops.Formats/blob/main/docs/simdjson/architecture.md#safety).
