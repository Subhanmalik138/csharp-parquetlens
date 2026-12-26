using System.Text.Json;
using ParquetLens.Core;

return Cli.Run(args);

static class Cli
{
    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { PrintHelp(); return args.Length == 0 ? 2 : 0; }
        string command = args[0];
        var rest = args.Skip(1).ToList();
        bool json = rest.Remove("--json");
        try
        {
            return command switch
            {
                "info" => Info(Load(rest), json),
                "schema" => Schema(Load(rest), json),
                "rows" => Rows(rest, json),
                "stats" => Stats(Load(rest), json),
                "check" => Check(rest, json),
                "demo" => Demo(rest, json),
                _ => Unknown(command),
            };
        }
        catch (ParquetException ex) { Console.Error.WriteLine($"error: {ex.Message}"); return 1; }
        catch (IOException ex) { Console.Error.WriteLine($"error: {ex.Message}"); return 1; }
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"error: unknown command '{command}' (try --help)");
        return 2;
    }

    internal static ParquetFile Load(List<string> rest)
    {
        string? path = rest.FirstOrDefault(a => !a.StartsWith("--"));
        if (path is null) throw new ParquetException("missing file argument (use - for stdin)");
        byte[] data = path == "-"
            ? ReadAll(Console.OpenStandardInput())
            : File.ReadAllBytes(path);
        return ParquetFile.Open(data);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static int Info(ParquetFile file, bool json)
    {
        var m = file.Meta;
        if (json)
        {
            PrintJson(new
            {
                version = m.Version, numRows = m.NumRows, numRowGroups = m.RowGroups.Count,
                numColumns = file.Leaves.Count, createdBy = m.CreatedBy,
                fileSize = file.Data.Length, footerLength = file.FooterLength,
                keyValues = m.KeyValues.Select(kv => new { key = kv.Key, value = kv.Value }),
                rowGroups = m.RowGroups.Select((rg, i) => new
                {
                    index = i, numRows = rg.NumRows, totalByteSize = rg.TotalByteSize,
                    totalCompressedSize = rg.TotalCompressedSize,
                    columns = rg.Columns.Select(c => c.MetaData).Where(c => c is not null).Select(c => new
                    {
                        path = string.Join(".", c!.PathInSchema), type = c.Type.ToString(),
                        codec = c.Codec.ToString(), encodings = c.Encodings.Select(e => e.ToString()),
                        numValues = c.NumValues, compressedSize = c.TotalCompressedSize,
                        uncompressedSize = c.TotalUncompressedSize,
                    }),
                }),
            });
            return 0;
        }
        Console.WriteLine($"format version : {m.Version}");
        Console.WriteLine($"rows           : {m.NumRows}");
        Console.WriteLine($"row groups     : {m.RowGroups.Count}");
        Console.WriteLine($"leaf columns   : {file.Leaves.Count}");
        Console.WriteLine($"file size      : {file.Data.Length} bytes (footer {file.FooterLength})");
        if (m.CreatedBy is not null) Console.WriteLine($"created by     : {m.CreatedBy}");
        foreach (var (key, value) in m.KeyValues)
            Console.WriteLine($"metadata       : {key} = {Truncate(value ?? "", 120)}");
        for (int i = 0; i < m.RowGroups.Count; i++)
        {
            var rg = m.RowGroups[i];
            Console.WriteLine($"row group {i}: {rg.NumRows} rows, {rg.TotalByteSize} bytes uncompressed");
            foreach (var chunk in rg.Columns)
            {
                if (chunk.MetaData is not { } c) { Console.WriteLine("  (column without metadata)"); continue; }
                double ratio = c.TotalUncompressedSize > 0 ? (double)c.TotalCompressedSize / c.TotalUncompressedSize : 0;
                Console.WriteLine($"  {string.Join(".", c.PathInSchema),-28} {c.Type,-20} {c.Codec,-12} " +
                    $"{string.Join("+", c.Encodings),-34} values={c.NumValues} compressed={c.TotalCompressedSize} ({ratio:P0} of {c.TotalUncompressedSize})");
            }
        }
        return 0;
    }

    private static int Schema(ParquetFile file, bool json)
    {
        var root = file.Meta.SchemaRoot();
        if (json)
        {
            PrintJson(ToJson(root, file));
            return 0;
        }
        Console.WriteLine($"message {root.Name} {{");
        foreach (var child in root.Children) PrintElement(child, 1, file);
        Console.WriteLine("}");
        return 0;
    }

    private static object ToJson(SchemaElement el, ParquetFile file) => new
    {
        name = el.Name,
        repetition = el.Repetition.ToString().ToLowerInvariant(),
        type = el.Type?.ToString(),
        typeLength = el.TypeLength,
        logicalType = el.Logical?.ToString(),
        convertedType = el.ConvertedType is { } c ? ConvertedTypes.Name(c) : null,
        fieldId = el.FieldId,
        children = el.Children.Select(ch => ToJson(ch, file)),
    };

    private static void PrintElement(SchemaElement el, int depth, ParquetFile file)
    {
        string indent = new(' ', depth * 2);
        string rep = el.Repetition.ToString().ToLowerInvariant();
        string logical = el.Logical is { } l ? $" ({l})" : "";
        string fieldId = el.FieldId is { } id ? $" = {id}" : "";
        if (el.IsLeaf)
        {
            string type = el.Type == PhysicalType.FixedLenByteArray
                ? $"FIXED_LEN_BYTE_ARRAY({el.TypeLength})" : el.Type!.Value switch { PhysicalType.ByteArray => "BYTE_ARRAY", PhysicalType.FixedLenByteArray => "FIXED_LEN_BYTE_ARRAY", var t => t.ToString().ToUpperInvariant() };
            var leaf = file.Leaves.FirstOrDefault(lf => lf.Element == el);
            string levels = leaf is null ? "" : $"  [max def {leaf.MaxDefLevel}, max rep {leaf.MaxRepLevel}]";
            Console.WriteLine($"{indent}{rep} {type} {el.Name}{logical}{fieldId};{levels}");
        }
        else
        {
            Console.WriteLine($"{indent}{rep} group {el.Name}{logical}{fieldId} {{");
            foreach (var child in el.Children) PrintElement(child, depth + 1, file);
            Console.WriteLine($"{indent}}}");
        }
    }

    private static int Rows(List<string> rest, bool json)
    {
        int limit = 20;
        string? columnsArg = null;
        var positional = new List<string>();
        for (int i = 0; i < rest.Count; i++)
        {
            if (rest[i] == "--limit" && i + 1 < rest.Count) limit = int.Parse(rest[++i]);
            else if (rest[i].StartsWith("--limit=")) limit = int.Parse(rest[i]["--limit=".Length..]);
            else if (rest[i] == "--columns" && i + 1 < rest.Count) columnsArg = rest[++i];
            else if (rest[i].StartsWith("--columns=")) columnsArg = rest[i]["--columns=".Length..];
            else positional.Add(rest[i]);
        }
        var file = Load(positional);
        var indices = SelectColumns(file, columnsArg);
        var rows = ColumnDecoder.ReadRows(file, indices, limit);
        var leaves = indices.Select(i => file.Leaves[i]).ToList();
        if (json)
        {
            PrintJson(rows.Select(row => leaves.Select((leaf, i) => (leaf, i))
                .ToDictionary(x => x.leaf.DottedPath, x => row[x.i]?.ToJsonValue(x.leaf.Element.Logical))));
            return 0;
        }
        var cells = rows.Select(row => row.Select((v, i) =>
            v?.Format(leaves[i].Element.Logical) ?? "NULL").ToArray()).ToList();
        var widths = leaves.Select((leaf, i) => Math.Max(leaf.DottedPath.Length,
            cells.Select(c => c[i].Length).DefaultIfEmpty(0).Max())).ToArray();
        Console.WriteLine(string.Join(" | ", leaves.Select((leaf, i) => leaf.DottedPath.PadRight(widths[i]))));
        Console.WriteLine(string.Join("-+-", widths.Select(w => new string('-', w))));
        foreach (var row in cells)
            Console.WriteLine(string.Join(" | ", row.Select((c, i) => c.PadRight(widths[i]))));
        Console.WriteLine($"({rows.Count} row{(rows.Count == 1 ? "" : "s")}{(file.Meta.NumRows > rows.Count ? $" of {file.Meta.NumRows}" : "")})");
        return 0;
    }

    private static List<int> SelectColumns(ParquetFile file, string? columnsArg)
    {
        if (columnsArg is null) return Enumerable.Range(0, file.Leaves.Count).ToList();
        var indices = new List<int>();
        foreach (string name in columnsArg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            int index = file.Leaves.FindIndex(l => l.DottedPath == name || l.Element.Name == name);
            if (index < 0)
                throw new ParquetException($"no column '{name}'; columns are: {string.Join(", ", file.Leaves.Select(l => l.DottedPath))}");
            indices.Add(index);
        }
        return indices;
    }

    private static int Stats(ParquetFile file, bool json)
    {
        var entries = new List<(int RowGroup, LeafColumn Leaf, ColumnMetaData Meta)>();
        for (int rg = 0; rg < file.Meta.RowGroups.Count; rg++)
            for (int i = 0; i < file.Leaves.Count && i < file.Meta.RowGroups[rg].Columns.Count; i++)
                if (file.Meta.RowGroups[rg].Columns[i].MetaData is { } meta)
                    entries.Add((rg, file.Leaves[i], meta));
        string? FormatStat(LeafColumn leaf, byte[]? bytes) => bytes is null ? null
            : PValue.FromPlainBytes(leaf.Element.Type!.Value, bytes).Format(leaf.Element.Logical);
        if (json)
        {
            PrintJson(entries.Select(e => new
            {
                rowGroup = e.RowGroup, column = e.Leaf.DottedPath,
                min = FormatStat(e.Leaf, e.Meta.Statistics?.MinValue ?? e.Meta.Statistics?.MinDeprecated),
                max = FormatStat(e.Leaf, e.Meta.Statistics?.MaxValue ?? e.Meta.Statistics?.MaxDeprecated),
                nullCount = e.Meta.Statistics?.NullCount,
                distinctCount = e.Meta.Statistics?.DistinctCount,
                numValues = e.Meta.NumValues,
            }));
            return 0;
        }
        foreach (var e in entries)
        {
            var st = e.Meta.Statistics;
            Console.WriteLine($"row group {e.RowGroup}  {e.Leaf.DottedPath}");
            if (st is null) { Console.WriteLine("  (no statistics)"); continue; }
            Console.WriteLine($"  min={FormatStat(e.Leaf, st.MinValue ?? st.MinDeprecated) ?? "-"}  " +
                $"max={FormatStat(e.Leaf, st.MaxValue ?? st.MaxDeprecated) ?? "-"}  " +
                $"nulls={st.NullCount?.ToString() ?? "-"}  distinct={st.DistinctCount?.ToString() ?? "-"}  values={e.Meta.NumValues}");
        }
        return 0;
    }

    private static int Check(List<string> rest, bool json)
    {
        bool strict = rest.Remove("--strict");
        var file = Load(rest);
        var findings = Audit.Check(file);
        int errors = findings.Count(f => f.Severity == "error");
        int warnings = findings.Count(f => f.Severity == "warning");
        if (json)
        {
            PrintJson(new
            {
                ok = errors == 0 && (!strict || warnings == 0),
                errors, warnings,
                findings = findings.Select(f => new { severity = f.Severity, where = f.Where, message = f.Message }),
            });
        }
        else
        {
            foreach (var finding in findings) Console.WriteLine(finding);
            Console.WriteLine(findings.Count == 0
                ? $"check clean: {file.Meta.NumRows} rows, {file.Meta.RowGroups.Count} row group(s), {file.Leaves.Count} columns verified"
                : $"check finished: {errors} error(s), {warnings} warning(s)");
        }
        return errors > 0 || (strict && warnings > 0) ? 1 : 0;
    }

    private static int Demo(List<string> rest, bool json)
    {
        string outPath = "demo.parquet";
        for (int i = 0; i < rest.Count; i++)
        {
            if (rest[i] == "--out" && i + 1 < rest.Count) outPath = rest[++i];
            else if (rest[i].StartsWith("--out=")) outPath = rest[i]["--out=".Length..];
        }
        var cities = new[] { "Lahore", "Karachi", "Islamabad", "Faisalabad" };
        var rng = new Random(42);
        int n = 1000;
        var columns = new List<ColumnDef>
        {
            ColumnDef.Int64s("id", Enumerable.Range(1, n).Select(i => (long?)i), optional: false),
            ColumnDef.Strings("city", Enumerable.Range(0, n).Select(i => i % 97 == 0 ? null : cities[rng.Next(cities.Length)])),
            ColumnDef.Doubles("temperature_c", Enumerable.Range(0, n).Select(_ => (double?)Math.Round(18 + rng.NextDouble() * 24, 1))),
            ColumnDef.Int32s("humidity_pct", Enumerable.Range(0, n).Select(_ => (int?)rng.Next(15, 96))),
            ColumnDef.Bools("raining", Enumerable.Range(0, n).Select(_ => (bool?)(rng.NextDouble() < 0.18))),
        };
        byte[] bytes = ParquetWriter.Write(columns, new WriterOptions
        {
            Codec = Codec.Gzip, UseDictionary = true, RowGroupSize = 400,
            KeyValues = [("parquetlens.demo", "weather readings")],
        });
        File.WriteAllBytes(outPath, bytes);
        Console.WriteLine($"wrote {outPath} ({bytes.Length} bytes, {n} rows, dictionary + gzip, 3 row groups)");
        var file = ParquetFile.Open(bytes);
        Console.WriteLine();
        Info(file, json: false);
        Console.WriteLine();
        return Rows([outPath, "--limit", "5"], json);
    }

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    internal static void PrintJson(object value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

    private static void PrintHelp() => Console.WriteLine("""
        parquetlens - inspect and audit Apache Parquet files (zero dependencies)

        Usage: parquetlens <command> <file|-> [options]

        Commands:
          info     file metadata, row groups and column chunks
          schema   schema tree with logical types and def/rep levels
          rows     decoded rows as a table (flat columns only)
          stats    per-column min/max/null-count statistics from the footer
          check    audit structure, page walks and statistics vs decoded data
          demo     write a sample file, then inspect it

        Options:
          --json            machine-readable output
          --limit N         rows: maximum rows to print (default 20)
          --columns a,b,c   rows: only these columns (dotted paths)
          --strict          check: warnings also fail (exit 1)
          --out FILE        demo: where to write the sample (default demo.parquet)
        """);
}
