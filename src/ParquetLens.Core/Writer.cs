using System.IO.Compression;
using System.Text;

namespace ParquetLens.Core;

public sealed record ColumnDef(
    string Name, PhysicalType Type, bool Optional,
    LogicalAnnotation? Logical, IReadOnlyList<PValue?> Values, int TypeLength = 0)
{
    public static ColumnDef Strings(string name, IEnumerable<string?> values, bool optional = true) =>
        new(name, PhysicalType.ByteArray, optional, new LogicalAnnotation("STRING"),
            values.Select(v => v is null ? null : PValue.OfBytes(Encoding.UTF8.GetBytes(v))).ToList());
    public static ColumnDef Int64s(string name, IEnumerable<long?> values, bool optional = true,
        LogicalAnnotation? logical = null) =>
        new(name, PhysicalType.Int64, optional, logical,
            values.Select(v => v is null ? null : PValue.OfInt64(v.Value)).ToList());
    public static ColumnDef Int32s(string name, IEnumerable<int?> values, bool optional = true,
        LogicalAnnotation? logical = null) =>
        new(name, PhysicalType.Int32, optional, logical,
            values.Select(v => v is null ? null : PValue.OfInt32(v.Value)).ToList());
    public static ColumnDef Doubles(string name, IEnumerable<double?> values, bool optional = true) =>
        new(name, PhysicalType.Double, optional, null,
            values.Select(v => v is null ? null : PValue.OfDouble(v.Value)).ToList());
    public static ColumnDef Bools(string name, IEnumerable<bool?> values, bool optional = true) =>
        new(name, PhysicalType.Boolean, optional, null,
            values.Select(v => v is null ? null : PValue.OfBool(v.Value)).ToList());
}

public sealed class WriterOptions
{
    public Codec Codec { get; init; } = Codec.Uncompressed;
    public bool UseDictionary { get; init; }
    public bool DataPageV2 { get; init; }
    public int RowGroupSize { get; init; } = int.MaxValue;
    public string CreatedBy { get; init; } = "parquetlens (C#)";
    public List<(string Key, string Value)> KeyValues { get; init; } = [];
}

/// <summary>
/// Deterministic Parquet writer for flat schemas. It exists so the demo and
/// the tests can produce real files (verified readable by other readers),
/// and so `check` has known-good input. Supports PLAIN and RLE_DICTIONARY
/// encodings, data pages v1/v2, and Uncompressed/Gzip/Brotli codecs.
/// </summary>
public static class ParquetWriter
{
    public static byte[] Write(IReadOnlyList<ColumnDef> columns, WriterOptions? options = null)
    {
        options ??= new WriterOptions();
        if (columns.Count == 0) throw new ArgumentException("at least one column is required");
        int rowCount = columns[0].Values.Count;
        foreach (var column in columns)
        {
            if (column.Values.Count != rowCount)
                throw new ArgumentException($"column {column.Name} has {column.Values.Count} values, expected {rowCount}");
            foreach (var value in column.Values)
            {
                if (value is null)
                {
                    if (!column.Optional) throw new ArgumentException($"required column {column.Name} contains null");
                }
                else if (value.Type != column.Type)
                    throw new ArgumentException($"column {column.Name} is {column.Type} but a value is {value.Type}");
                else if (column.Type == PhysicalType.FixedLenByteArray && value.AsBytes.Length != column.TypeLength)
                    throw new ArgumentException($"column {column.Name} expects {column.TypeLength}-byte values");
            }
        }
        if (options.Codec is not (Codec.Uncompressed or Codec.Gzip or Codec.Brotli))
            throw new ArgumentException($"writer does not support codec {options.Codec}");

        using var output = new MemoryStream();
        output.Write("PAR1"u8);
        var rowGroups = new List<TStruct>();
        int groupSize = Math.Max(1, options.RowGroupSize);
        for (int start = 0; start < Math.Max(rowCount, 1); start += groupSize)
        {
            int count = Math.Min(groupSize, rowCount - start);
            if (rowCount == 0) count = 0;
            var chunks = new List<TStruct>();
            long totalByteSize = 0, totalCompressed = 0;
            foreach (var column in columns)
            {
                var slice = column.Values.Skip(start).Take(count).ToList();
                var (chunk, uncompressed, compressed) = WriteColumn(output, column, slice, options);
                chunks.Add(chunk);
                totalByteSize += uncompressed;
                totalCompressed += compressed;
            }
            rowGroups.Add(T.Struct(
                (1, T.Structs(chunks)),
                (2, T.Long(totalByteSize)),
                (3, T.Long(count)),
                (6, T.Long(totalCompressed))));
            if (rowCount == 0) break;
        }

        var schema = new List<TStruct> { SchemaElementThrift("schema", null, columns.Count, null) };
        schema.AddRange(columns.Select(c => SchemaElementThrift(c.Name, c, 0, c.Logical)));
        var footer = T.Struct(
            (1, T.I32(1)),
            (2, T.Structs(schema)),
            (3, T.Long(rowCount)),
            (4, T.Structs(rowGroups)),
            (5, options.KeyValues.Count == 0 ? null
                : T.Structs(options.KeyValues.Select(kv => T.Struct((1, T.Str(kv.Key)), (2, T.Str(kv.Value)))))),
            (6, T.Str(options.CreatedBy)));
        var writer = new ThriftWriter();
        writer.WriteStruct(footer);
        byte[] footerBytes = writer.ToArray();
        output.Write(footerBytes);
        output.Write(BitConverter.GetBytes(footerBytes.Length));
        output.Write("PAR1"u8);
        return output.ToArray();
    }

    private static (TStruct Chunk, long Uncompressed, long Compressed) WriteColumn(
        MemoryStream output, ColumnDef column, List<PValue?> values, WriterOptions options)
    {
        var present = values.Where(v => v is not null).Select(v => v!).ToList();
        bool useDictionary = options.UseDictionary && column.Type != PhysicalType.Boolean && present.Count > 0;
        List<PValue> dictionary = [];
        var dictionaryIndex = new Dictionary<string, int>();
        if (useDictionary)
            foreach (var value in present)
            {
                string key = Convert.ToHexString(value.ToPlainBytes());
                if (!dictionaryIndex.ContainsKey(key))
                {
                    dictionaryIndex[key] = dictionary.Count;
                    dictionary.Add(value);
                }
            }

        long chunkStart = output.Position;
        long totalUncompressed = 0, totalCompressed = 0;
        long? dictionaryOffset = null;

        void WritePage(TStruct header, byte[] pageData, int uncompressedSize)
        {
            var w = new ThriftWriter();
            w.WriteStruct(header);
            byte[] headerBytes = w.ToArray();
            output.Write(headerBytes);
            output.Write(pageData);
            totalUncompressed += headerBytes.Length + uncompressedSize;
            totalCompressed += headerBytes.Length + pageData.Length;
        }

        if (useDictionary)
        {
            dictionaryOffset = output.Position;
            byte[] plain = PlainEncode(dictionary, column);
            byte[] compressed = Compress(options.Codec, plain);
            WritePage(T.Struct(
                (1, T.I32((long)PageType.DictionaryPage)),
                (2, T.I32(plain.Length)),
                (3, T.I32(compressed.Length)),
                (7, T.Struct((1, T.I32(dictionary.Count)), (2, T.I32((long)ValueEncoding.Plain))))),
                compressed, plain.Length);
        }

        long dataPageOffset = output.Position;
        byte[] levels = column.Optional
            ? RleHybridEncode(values.Select(v => v is null ? 0 : 1).ToArray(), 1)
            : [];
        byte[] valueData = useDictionary
            ? DictionaryEncode(present, dictionaryIndex, dictionary.Count)
            : PlainEncode(present, column);
        var encoding = useDictionary ? ValueEncoding.RleDictionary : ValueEncoding.Plain;

        if (options.DataPageV2)
        {
            byte[] compressedValues = Compress(options.Codec, valueData);
            var pageData = levels.Concat(compressedValues).ToArray();
            WritePage(T.Struct(
                (1, T.I32((long)PageType.DataPageV2)),
                (2, T.I32(levels.Length + valueData.Length)),
                (3, T.I32(pageData.Length)),
                (8, T.Struct(
                    (1, T.I32(values.Count)),
                    (2, T.I32(values.Count - present.Count)),
                    (3, T.I32(values.Count)),
                    (4, T.I32((long)encoding)),
                    (5, T.I32(levels.Length)),
                    (6, T.I32(0)),
                    (7, T.Bool(options.Codec != Codec.Uncompressed))))),
                pageData, levels.Length + valueData.Length);
        }
        else
        {
            byte[] pageBody = column.Optional
                ? BitConverter.GetBytes(levels.Length).Concat(levels).Concat(valueData).ToArray()
                : valueData;
            byte[] compressed = Compress(options.Codec, pageBody);
            WritePage(T.Struct(
                (1, T.I32((long)PageType.DataPage)),
                (2, T.I32(pageBody.Length)),
                (3, T.I32(compressed.Length)),
                (5, T.Struct(
                    (1, T.I32(values.Count)),
                    (2, T.I32((long)encoding)),
                    (3, T.I32((long)ValueEncoding.Rle)),
                    (4, T.I32((long)ValueEncoding.Rle))))),
                compressed, pageBody.Length);
        }

        var encodings = new List<long> { (long)ValueEncoding.Plain };
        if (column.Optional) encodings.Add((long)ValueEncoding.Rle);
        if (useDictionary) encodings.Add((long)ValueEncoding.RleDictionary);

        var meta = T.Struct(
            (1, T.I32((long)column.Type)),
            (2, T.Ints(encodings)),
            (3, T.Strings([column.Name])),
            (4, T.I32((long)options.Codec)),
            (5, T.Long(values.Count)),
            (6, T.Long(totalUncompressed)),
            (7, T.Long(totalCompressed)),
            (9, T.Long(dataPageOffset)),
            (11, dictionaryOffset is { } d ? T.Long(d) : null),
            (12, StatisticsThrift(column, values, present)));
        var chunk = T.Struct((2, T.Long(chunkStart)), (3, meta));
        return (chunk, totalUncompressed, totalCompressed);
    }

    private static TStruct StatisticsThrift(ColumnDef column, List<PValue?> values, List<PValue> present)
    {
        PValue? min = null, max = null;
        foreach (var value in present)
        {
            if (min is null || value.CompareTo(min, column.Logical) < 0) min = value;
            if (max is null || value.CompareTo(max, column.Logical) > 0) max = value;
        }
        long distinct = present.Select(v => Convert.ToHexString(v.ToPlainBytes())).Distinct().Count();
        return T.Struct(
            (3, T.Long(values.Count - present.Count)),
            (4, T.Long(distinct)),
            (5, max is null ? null : T.Bin(max.ToPlainBytes())),
            (6, min is null ? null : T.Bin(min.ToPlainBytes())));
    }

    private static TStruct SchemaElementThrift(string name, ColumnDef? column, int numChildren, LogicalAnnotation? logical)
    {
        if (column is null)
            return T.Struct((4, T.Str(name)), (5, T.I32(numChildren)));
        var (converted, scale, precision) = ConvertedFor(logical);
        return T.Struct(
            (1, T.I32((long)column.Type)),
            (2, column.Type == PhysicalType.FixedLenByteArray ? T.I32(column.TypeLength) : null),
            (3, T.I32(column.Optional ? 1 : 0)),
            (4, T.Str(name)),
            (6, converted is { } c ? T.I32(c) : null),
            (7, scale is { } s ? T.I32(s) : null),
            (8, precision is { } p ? T.I32(p) : null),
            (10, LogicalThrift(logical)));
    }

    private static (long? Converted, int? Scale, int? Precision) ConvertedFor(LogicalAnnotation? logical) =>
        logical?.Kind switch
        {
            "STRING" => (0, null, null),
            "ENUM" => (4, null, null),
            "DECIMAL" => (5, logical.Scale, logical.Precision),
            "DATE" => (6, null, null),
            "TIMESTAMP" when logical.TimeUnit == "MILLIS" => (10, null, null),
            "TIMESTAMP" when logical.TimeUnit == "MICROS" => (11, null, null),
            "INTEGER" => ((logical.IsSigned, logical.BitWidth) switch
            {
                (false, 8) => 12, (false, 16) => 13, (false, 32) => 14, (false, 64) => 15,
                (true, 8) => 16, (true, 16) => 17, (true, 32) => 18, (true, 64) => 19,
                _ => (long?)null,
            }, null, null),
            "JSON" => (20, null, null),
            _ => (null, null, null),
        };

    private static TStruct? LogicalThrift(LogicalAnnotation? logical)
    {
        if (logical is null) return null;
        TStruct Unit() => T.Struct((logical.TimeUnit switch { "MICROS" => (short)2, "NANOS" => (short)3, _ => (short)1 },
            T.Struct()));
        return logical.Kind switch
        {
            "STRING" => T.Struct((1, T.Struct())),
            "ENUM" => T.Struct((4, T.Struct())),
            "DECIMAL" => T.Struct((5, T.Struct(
                (1, T.I32(logical.Scale ?? 0)), (2, T.I32(logical.Precision ?? 0))))),
            "DATE" => T.Struct((6, T.Struct())),
            "TIME" => T.Struct((7, T.Struct((1, T.Bool(logical.AdjustedToUtc ?? false)), (2, Unit())))),
            "TIMESTAMP" => T.Struct((8, T.Struct((1, T.Bool(logical.AdjustedToUtc ?? false)), (2, Unit())))),
            "INTEGER" => T.Struct((10, T.Struct(
                (1, T.Byte(logical.BitWidth ?? 32)), (2, T.Bool(logical.IsSigned ?? true))))),
            "JSON" => T.Struct((12, T.Struct())),
            "UUID" => T.Struct((14, T.Struct())),
            _ => null,
        };
    }

    public static byte[] PlainEncode(IReadOnlyList<PValue> values, ColumnDef column)
    {
        using var ms = new MemoryStream();
        switch (column.Type)
        {
            case PhysicalType.Boolean:
            {
                var bytes = new byte[(values.Count + 7) / 8];
                for (int i = 0; i < values.Count; i++)
                    if (values[i].AsBool) bytes[i / 8] |= (byte)(1 << (i % 8));
                ms.Write(bytes);
                break;
            }
            case PhysicalType.ByteArray:
                foreach (var value in values)
                {
                    ms.Write(BitConverter.GetBytes(value.AsBytes.Length));
                    ms.Write(value.AsBytes);
                }
                break;
            default:
                foreach (var value in values) ms.Write(value.ToPlainBytes());
                break;
        }
        return ms.ToArray();
    }

    private static byte[] DictionaryEncode(List<PValue> present, Dictionary<string, int> index, int dictionarySize)
    {
        int bitWidth = Math.Max(1, Decoders.BitWidthFor(Math.Max(0, dictionarySize - 1)));
        var indices = present.Select(v => index[Convert.ToHexString(v.ToPlainBytes())]).ToArray();
        return [(byte)bitWidth, .. RleHybridEncode(indices, bitWidth)];
    }

    /// <summary>RLE/bit-packed hybrid encoder: runs of 8+ become RLE runs,
    /// everything else is packed in bit-packed groups of eight. Only the
    /// final group may be padded: a bit-packed group always yields eight
    /// values, so padding mid-stream would shift every later value.</summary>
    public static byte[] RleHybridEncode(int[] values, int bitWidth)
    {
        using var ms = new MemoryStream();
        void WriteUVarint(ulong v)
        {
            while (v >= 0x80) { ms.WriteByte((byte)(v | 0x80)); v >>= 7; }
            ms.WriteByte((byte)v);
        }
        void EmitBitPacked(IReadOnlyList<int> group)
        {
            int groups = (group.Count + 7) / 8;
            WriteUVarint((ulong)((groups << 1) | 1));
            var packed = new byte[groups * bitWidth];
            for (int i = 0; i < group.Count; i++)
                for (int b = 0; b < bitWidth; b++)
                    if (((group[i] >> b) & 1) == 1)
                    {
                        int bit = i * bitWidth + b;
                        packed[bit / 8] |= (byte)(1 << (bit % 8));
                    }
            ms.Write(packed);
        }
        var literals = new List<int>();
        void FlushFullGroups()
        {
            int full = literals.Count / 8 * 8;
            if (full == 0) return;
            EmitBitPacked(literals.Take(full).ToList());
            literals.RemoveRange(0, full);
        }
        int i = 0;
        while (i < values.Length)
        {
            int run = 1;
            while (i + run < values.Length && values[i + run] == values[i]) run++;
            if (run >= 8)
            {
                int remainder = literals.Count % 8;
                if (remainder != 0)
                {
                    int need = 8 - remainder;
                    for (int k = 0; k < need; k++) literals.Add(values[i]);
                    i += need;
                    run -= need;
                }
                FlushFullGroups();
                if (run >= 8)
                {
                    WriteUVarint((ulong)(run << 1));
                    int valueBytes = (bitWidth + 7) / 8;
                    for (int b = 0; b < valueBytes; b++) ms.WriteByte((byte)(values[i] >> (8 * b)));
                }
                else
                    for (int k = 0; k < run; k++) literals.Add(values[i]);
                i += run;
            }
            else
            {
                literals.Add(values[i]);
                i++;
                if (literals.Count >= 512) FlushFullGroups();
            }
        }
        FlushFullGroups();
        if (literals.Count > 0) EmitBitPacked(literals);
        return ms.ToArray();
    }

    private static byte[] Compress(Codec codec, byte[] data)
    {
        if (codec == Codec.Uncompressed) return data;
        using var ms = new MemoryStream();
        using (Stream stream = codec == Codec.Gzip
            ? new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)
            : new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            stream.Write(data);
        return ms.ToArray();
    }
}
