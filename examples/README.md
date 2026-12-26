# Examples

Generate the sample file and inspect it:

```bash
dotnet run --project src/ParquetLens.Cli -- demo --out demo.parquet
dotnet run --project src/ParquetLens.Cli -- schema demo.parquet
```

```
message schema {
  required INT64 id;  [max def 0, max rep 0]
  optional BYTE_ARRAY city (STRING);  [max def 1, max rep 0]
  optional DOUBLE temperature_c;  [max def 1, max rep 0]
  optional INT32 humidity_pct;  [max def 1, max rep 0]
  optional BOOLEAN raining;  [max def 1, max rep 0]
}
```

Read a few rows, selecting columns:

```bash
dotnet run --project src/ParquetLens.Cli -- rows demo.parquet --limit 3 --columns id,city,temperature_c
```

```
id | city      | temperature_c
---+-----------+--------------
1  | NULL      | 39.6
2  | Islamabad | 36.7
3  | Lahore    | 32.5
(3 rows of 1000)
```

Audit it (exit code 0 when clean, 1 on errors — CI-friendly):

```bash
dotnet run --project src/ParquetLens.Cli -- check demo.parquet
# check clean: 1000 rows, 3 row group(s), 5 columns verified
```

Machine-readable output and stdin:

```bash
dotnet run --project src/ParquetLens.Cli -- info demo.parquet --json
cat demo.parquet | dotnet run --project src/ParquetLens.Cli -- check -
```
