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

    internal static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...";

    internal static void PrintJson(object value) =>
        Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));

    private static void PrintHelp() => Console.WriteLine("""
        parquetlens - inspect and audit Apache Parquet files (zero dependencies)

        Usage: parquetlens <command> <file|-> [options]

        Commands:
          info     file metadata, row groups and column chunks
          schema   schema tree with logical types and def/rep levels

        Options:
          --json   machine-readable output
        """);
}
