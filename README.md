# ParquetLens

A zero-dependency Apache Parquet inspector and auditor in C# (.NET 8). It
decodes the Thrift Compact footer and page headers itself, walks every
column chunk, decodes the values, and cross-checks what it finds against
the metadata — so a corrupt or lying file gets named, not just displayed.

Built for the moment a data pipeline says "the parquet is fine" and it
isn't: wrong row counts, statistics that don't match the data, dictionary
indices outside the dictionary, pages that overrun their chunk.

## Quick start

```bash
dotnet run --project src/ParquetLens.Cli -- demo --out demo.parquet
dotnet run --project src/ParquetLens.Cli -- info   demo.parquet
dotnet run --project src/ParquetLens.Cli -- schema demo.parquet
dotnet run --project src/ParquetLens.Cli -- rows   demo.parquet --limit 5
dotnet run --project src/ParquetLens.Cli -- stats  demo.parquet
dotnet run --project src/ParquetLens.Cli -- check  demo.parquet
```

Every command accepts `--json`; the file argument may be `-` for stdin
(binary), so it composes with pipes and object-store CLIs.

## Commands

| Command | What it does |
|---|---|
| `info` | Format version, row/row-group/column counts, created-by, key-value metadata, and per-column codec, encodings, value counts and compression ratio |
| `schema` | Schema tree in parquet.thrift style with logical types and each leaf's max definition/repetition levels |
| `rows` | Decoded rows as a table (`--limit N`, `--columns a,b,c`). Flat columns only — repeated/nested columns are rejected by name rather than flattened dishonestly |
| `stats` | Per-column min/max/null-count/distinct-count from the footer, formatted by logical type |
| `check` | Full audit (below). Exit 1 on errors; `--strict` also fails on warnings |
| `demo` | Writes a sample file (dictionary + gzip, 3 row groups) and inspects it |

## What `check` verifies

- Footer `num_rows` equals the sum of row-group rows; schema leaf count
  matches column chunks in every row group
- Chunk type and `path_in_schema` match the schema; `num_values` matches
  row-group rows for non-repeated columns
- Every page walk stays inside its chunk and outside the footer; data-page
  value counts sum to the chunk's `num_values`
- Dictionary encoding implies a dictionary page, first in the chunk
- **Full decode cross-check:** decoded entry count, null count, and actual
  min/max are compared against footer statistics (bound-aware, so legally
  truncated string statistics don't false-positive)
- Warnings (not errors) for missing statistics, deprecated encodings, and
  codecs this tool cannot decode (Zstd/LZO/LZ4-hadoop) whose pages were
  therefore not verified

## Format coverage

- **Encodings:** PLAIN, RLE_DICTIONARY / PLAIN_DICTIONARY, RLE (levels and
  booleans), deprecated BIT_PACKED levels, DELTA_BINARY_PACKED,
  DELTA_LENGTH_BYTE_ARRAY, DELTA_BYTE_ARRAY, BYTE_STREAM_SPLIT
- **Codecs:** Uncompressed, Snappy (raw block, hand-rolled), Gzip, Brotli,
  LZ4_RAW (hand-rolled). Zstd/LZO are reported, not silently skipped
- **Pages:** data page v1 and v2 (uncompressed level prefix), dictionary
  pages; index pages are walked past
- **Types:** all physical types incl. INT96 and FIXED_LEN_BYTE_ARRAY;
  logical formatting for STRING, DECIMAL, DATE, TIME, TIMESTAMP
  (millis/micros/nanos, UTC flag), unsigned/signed INTEGER, UUID, FLOAT16,
  ENUM, JSON — from both the modern LogicalType union and legacy
  ConvertedType
- **Nested schemas:** leaf paths and def/rep levels are computed for
  arbitrary nesting (LIST/MAP structures included); `info`, `schema`,
  `stats` and `check` work on nested files

Interoperability was verified both ways against Apache Arrow (pyarrow):
ParquetLens reads Arrow-written files across the encodings and codecs
above, and Arrow reads ParquetLens-written files.

## Design decisions

- **Generic Thrift first, typed model second.** Footer and page headers are
  decoded into a generic Thrift Compact value tree, then mapped to typed
  records. Unknown/future fields are parsed and ignored instead of
  breaking the read, and integer field widths (byte/i16/i32/i64) are
  preserved because Thrift readers silently skip type-mismatched fields.
- **Bounds-checked everywhere.** Every decoder validates lengths against
  the buffer and raises errors carrying byte offsets; a hostile footer
  cannot drive unbounded allocation (nesting and element caps).
- **Statistics are claims, not facts.** The audit decodes the data and
  compares; that is the difference between an inspector and a viewer.
- **A writer is included on purpose.** `ParquetWriter` produces flat-schema
  files (PLAIN/RLE_DICTIONARY, pages v1/v2, Gzip/Brotli/Uncompressed, row
  groups, statistics) so the demo and tests use real files, and so the
  round-trip is testable without fixtures. It is not a general-purpose
  Parquet writer — no nested schemas, no delta encodings on write.
- **RLE encoder correctness over cleverness.** Bit-packed groups always
  yield eight values, so only the final group is padded; runs that would
  need mid-stream padding are absorbed into literals first. (This bug is
  exactly the kind `check` exists to catch, and it did.)

## Project layout

```
src/ParquetLens.Core/   ThriftCompact, Model, Values, Decoders,
                        ColumnDecoder, ParquetFile, Writer, Audit
src/ParquetLens.Cli/    Program.cs (info/schema/rows/stats/check/demo)
tests/ParquetLens.Tests/ 38 xUnit tests
examples/               worked command examples
```

## Tests

```bash
dotnet test
```

38 xUnit tests: Thrift round-trips and wire-type preservation, RLE/delta/
Snappy/LZ4/byte-stream-split decoder vectors, writer→reader round-trips
across encodings/codecs/page versions, statistics accuracy, audit
detection of tampered footers, nested-schema level computation, and
logical-type formatting.

## Limitations

- No Zstd/LZO decompression (reported as a `check` warning)
- `rows` cannot flatten repeated/nested columns
- Encrypted files (PARE magic) are detected and rejected
- The writer covers flat schemas only

## License

MIT
