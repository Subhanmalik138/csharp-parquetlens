namespace ParquetLens.Core;

// Enum values are the wire values from parquet-format's parquet.thrift.
public enum PhysicalType { Boolean = 0, Int32 = 1, Int64 = 2, Int96 = 3, Float = 4, Double = 5, ByteArray = 6, FixedLenByteArray = 7 }
public enum Repetition { Required = 0, Optional = 1, Repeated = 2 }
public enum ValueEncoding { Plain = 0, PlainDictionary = 2, Rle = 3, BitPacked = 4, DeltaBinaryPacked = 5, DeltaLengthByteArray = 6, DeltaByteArray = 7, RleDictionary = 8, ByteStreamSplit = 9 }
public enum Codec { Uncompressed = 0, Snappy = 1, Gzip = 2, Lzo = 3, Brotli = 4, Lz4 = 5, Zstd = 6, Lz4Raw = 7 }
public enum PageType { DataPage = 0, IndexPage = 1, DictionaryPage = 2, DataPageV2 = 3 }

public static class ConvertedTypes
{
    public static string Name(long v) => v switch
    {
        0 => "UTF8", 1 => "MAP", 2 => "MAP_KEY_VALUE", 3 => "LIST", 4 => "ENUM",
        5 => "DECIMAL", 6 => "DATE", 7 => "TIME", 8 => "TIME_MILLIS", 9 => "TIME_MICROS",
        10 => "TIMESTAMP_MILLIS", 11 => "TIMESTAMP_MICROS", 12 => "UINT_8", 13 => "UINT_16",
        14 => "UINT_32", 15 => "UINT_64", 16 => "INT_8", 17 => "INT_16", 18 => "INT_32",
        19 => "INT_64", 20 => "JSON", 21 => "BSON", 22 => "INTERVAL",
        _ => $"CONVERTED_{v}",
    };
}

/// <summary>Decoded logical-type annotation, normalised across the modern
/// LogicalType union and the legacy ConvertedType so display code has one shape.</summary>
public sealed record LogicalAnnotation(
    string Kind,                       // STRING, DECIMAL, DATE, TIMESTAMP, TIME, INTEGER, UUID, ...
    int? Scale = null, int? Precision = null,
    string? TimeUnit = null,           // MILLIS / MICROS / NANOS
    bool? AdjustedToUtc = null,
    int? BitWidth = null, bool? IsSigned = null)
{
    public override string ToString() => Kind switch
    {
        "DECIMAL" => $"DECIMAL({Precision},{Scale})",
        "TIMESTAMP" or "TIME" => $"{Kind}({TimeUnit?.ToLowerInvariant()}{(AdjustedToUtc == true ? ", utc" : "")})",
        "INTEGER" => $"{(IsSigned == true ? "INT" : "UINT")}_{BitWidth}",
        _ => Kind,
    };
}

public sealed class SchemaElement
{
    public PhysicalType? Type { get; init; }
    public int? TypeLength { get; init; }
    public Repetition Repetition { get; init; } = Repetition.Required;
    public required string Name { get; init; }
    public int NumChildren { get; init; }
    public long? ConvertedType { get; init; }
    public int? Scale { get; init; }
    public int? Precision { get; init; }
    public int? FieldId { get; init; }
    public LogicalAnnotation? Logical { get; init; }
    public List<SchemaElement> Children { get; } = [];
    public bool IsLeaf => Type is not null;

    public static SchemaElement FromThrift(TStruct s) => new()
    {
        Type = s.GetLong(1) is { } t ? (PhysicalType)t : null,
        TypeLength = (int?)s.GetLong(2),
        Repetition = s.GetLong(3) is { } r ? (Repetition)r : Repetition.Required,
        Name = s.GetString(4) ?? throw new ParquetException("schema element without a name"),
        NumChildren = (int)(s.GetLong(5) ?? 0),
        ConvertedType = s.GetLong(6),
        Scale = (int?)s.GetLong(7),
        Precision = (int?)s.GetLong(8),
        FieldId = (int?)s.GetLong(9),
        Logical = ParseLogical(s.GetStruct(10)) ?? FromConverted(s),
    };

    private static LogicalAnnotation? FromConverted(TStruct s) => s.GetLong(6) switch
    {
        0 => new("STRING"), 4 => new("ENUM"),
        5 => new("DECIMAL", Scale: (int?)s.GetLong(7), Precision: (int?)s.GetLong(8)),
        6 => new("DATE"),
        8 => new("TIME", TimeUnit: "MILLIS", AdjustedToUtc: true),
        10 => new("TIMESTAMP", TimeUnit: "MILLIS", AdjustedToUtc: true),
        11 => new("TIMESTAMP", TimeUnit: "MICROS", AdjustedToUtc: true),
        12 => new("INTEGER", BitWidth: 8, IsSigned: false),
        13 => new("INTEGER", BitWidth: 16, IsSigned: false),
        14 => new("INTEGER", BitWidth: 32, IsSigned: false),
        15 => new("INTEGER", BitWidth: 64, IsSigned: false),
        16 => new("INTEGER", BitWidth: 8, IsSigned: true),
        17 => new("INTEGER", BitWidth: 16, IsSigned: true),
        18 => new("INTEGER", BitWidth: 32, IsSigned: true),
        19 => new("INTEGER", BitWidth: 64, IsSigned: true),
        20 => new("JSON"), 21 => new("BSON"),
        _ => null,
    };

    private static LogicalAnnotation? ParseLogical(TStruct? union)
    {
        if (union is null || union.Fields.Count == 0) return null;
        var (id, value) = union.Fields.First();
        var inner = value as TStruct;
        string? Unit(TStruct? holder) => holder?.GetStruct(2)?.Fields.Keys.FirstOrDefault() switch
        {
            1 => "MILLIS", 2 => "MICROS", 3 => "NANOS", _ => null,
        };
        return id switch
        {
            1 => new("STRING"), 2 => new("MAP"), 3 => new("LIST"), 4 => new("ENUM"),
            5 => new("DECIMAL", Scale: (int?)inner?.GetLong(1), Precision: (int?)inner?.GetLong(2)),
            6 => new("DATE"),
            7 => new("TIME", TimeUnit: Unit(inner), AdjustedToUtc: inner?.GetBool(1)),
            8 => new("TIMESTAMP", TimeUnit: Unit(inner), AdjustedToUtc: inner?.GetBool(1)),
            10 => new("INTEGER", BitWidth: (int?)inner?.GetLong(1), IsSigned: inner?.GetBool(2)),
            11 => new("UNKNOWN"), 12 => new("JSON"), 13 => new("BSON"),
            14 => new("UUID"), 15 => new("FLOAT16"),
            _ => new($"LOGICAL_{id}"),
        };
    }
}

/// <summary>A leaf column with its schema path and max def/rep levels.</summary>
public sealed record LeafColumn(SchemaElement Element, string[] Path, int MaxDefLevel, int MaxRepLevel)
{
    public string DottedPath => string.Join(".", Path);
}

public sealed class Statistics
{
    public byte[]? MaxDeprecated { get; init; }
    public byte[]? MinDeprecated { get; init; }
    public long? NullCount { get; init; }
    public long? DistinctCount { get; init; }
    public byte[]? MaxValue { get; init; }
    public byte[]? MinValue { get; init; }
    public bool? IsMaxExact { get; init; }
    public bool? IsMinExact { get; init; }

    public static Statistics? FromThrift(TStruct? s) => s is null ? null : new Statistics
    {
        MaxDeprecated = s.GetBytes(1), MinDeprecated = s.GetBytes(2),
        NullCount = s.GetLong(3), DistinctCount = s.GetLong(4),
        MaxValue = s.GetBytes(5), MinValue = s.GetBytes(6),
        IsMaxExact = s.GetBool(7), IsMinExact = s.GetBool(8),
    };
}

internal static class ThriftInts
{
    public static long IntValue(TVal v) => v switch
    {
        TLong l => l.Value,
        TSmallInt i => i.Value,
        _ => throw new ParquetException($"expected integer in metadata, found {v.GetType().Name}"),
    };
}

public sealed class ColumnMetaData
{
    public required PhysicalType Type { get; init; }
    public List<ValueEncoding> Encodings { get; init; } = [];
    public List<string> PathInSchema { get; init; } = [];
    public Codec Codec { get; init; }
    public long NumValues { get; init; }
    public long TotalUncompressedSize { get; init; }
    public long TotalCompressedSize { get; init; }
    public long DataPageOffset { get; init; }
    public long? IndexPageOffset { get; init; }
    public long? DictionaryPageOffset { get; init; }
    public Statistics? Statistics { get; init; }
    public long? BloomFilterOffset { get; init; }

    /// <summary>First byte of the column chunk: dictionary page when present.</summary>
    public long StartOffset => DictionaryPageOffset ?? DataPageOffset;

    public static ColumnMetaData FromThrift(TStruct s) => new()
    {
        Type = (PhysicalType)(s.GetLong(1) ?? throw new ParquetException("column metadata without type")),
        Encodings = s.GetList(2).Select(v => (ValueEncoding)ThriftInts.IntValue(v)).ToList(),
        PathInSchema = s.GetList(3).OfType<TBinary>().Select(b => System.Text.Encoding.UTF8.GetString(b.Value)).ToList(),
        Codec = (Codec)(s.GetLong(4) ?? 0),
        NumValues = s.GetLong(5) ?? 0,
        TotalUncompressedSize = s.GetLong(6) ?? 0,
        TotalCompressedSize = s.GetLong(7) ?? 0,
        DataPageOffset = s.GetLong(9) ?? 0,
        IndexPageOffset = s.GetLong(10),
        DictionaryPageOffset = s.GetLong(11),
        Statistics = Statistics.FromThrift(s.GetStruct(12)),
        BloomFilterOffset = s.GetLong(14),
    };
}

public sealed class ColumnChunk
{
    public long FileOffset { get; init; }
    public ColumnMetaData? MetaData { get; init; }
    public static ColumnChunk FromThrift(TStruct s) => new()
    {
        FileOffset = s.GetLong(2) ?? 0,
        MetaData = s.GetStruct(3) is { } m ? ColumnMetaData.FromThrift(m) : null,
    };
}

public sealed class RowGroup
{
    public List<ColumnChunk> Columns { get; init; } = [];
    public long TotalByteSize { get; init; }
    public long NumRows { get; init; }
    public long? FileOffset { get; init; }
    public long? TotalCompressedSize { get; init; }
    public short? Ordinal { get; init; }

    public static RowGroup FromThrift(TStruct s) => new()
    {
        Columns = s.GetList(1).OfType<TStruct>().Select(ColumnChunk.FromThrift).ToList(),
        TotalByteSize = s.GetLong(2) ?? 0,
        NumRows = s.GetLong(3) ?? 0,
        FileOffset = s.GetLong(5),
        TotalCompressedSize = s.GetLong(6),
        Ordinal = (short?)s.GetLong(7),
    };
}

public sealed class FileMetaData
{
    public int Version { get; init; }
    public List<SchemaElement> Schema { get; init; } = [];       // flat, pre-order
    public long NumRows { get; init; }
    public List<RowGroup> RowGroups { get; init; } = [];
    public List<(string Key, string? Value)> KeyValues { get; init; } = [];
    public string? CreatedBy { get; init; }

    public static FileMetaData FromThrift(TStruct s) => new()
    {
        Version = (int)(s.GetLong(1) ?? 0),
        Schema = s.GetList(2).OfType<TStruct>().Select(SchemaElement.FromThrift).ToList(),
        NumRows = s.GetLong(3) ?? 0,
        RowGroups = s.GetList(4).OfType<TStruct>().Select(RowGroup.FromThrift).ToList(),
        KeyValues = s.GetList(5).OfType<TStruct>()
            .Select(kv => (kv.GetString(1) ?? "", kv.GetString(2))).ToList(),
        CreatedBy = s.GetString(6),
    };

    private SchemaElement? _root;

    /// <summary>Rebuild the schema tree from the flat pre-order list (cached:
    /// the flat elements are shared, so rebuilding would duplicate children).</summary>
    public SchemaElement SchemaRoot()
    {
        if (_root is not null) return _root;
        if (Schema.Count == 0) throw new ParquetException("empty schema in footer");
        int index = 0;
        SchemaElement Build()
        {
            if (index >= Schema.Count) throw new ParquetException("schema element count does not match num_children");
            var el = Schema[index++];
            for (int i = 0; i < el.NumChildren; i++) el.Children.Add(Build());
            return el;
        }
        var root = Build();
        if (index != Schema.Count)
            throw new ParquetException($"schema has {Schema.Count - index} trailing element(s) not reachable from the root");
        return _root = root;
    }

    public List<LeafColumn> Leaves()
    {
        var leaves = new List<LeafColumn>();
        void Walk(SchemaElement el, List<string> path, int def, int rep)
        {
            int d = def + (el.Repetition == Repetition.Optional ? 1 : 0);
            int r = rep + (el.Repetition == Repetition.Repeated ? 1 : 0);
            if (el.Repetition == Repetition.Repeated) d = def + 1;
            if (el.IsLeaf) { leaves.Add(new LeafColumn(el, [.. path, el.Name], d, r)); return; }
            foreach (var child in el.Children) Walk(child, [.. path, el.Name], d, r);
        }
        var root = SchemaRoot();
        foreach (var child in root.Children) Walk(child, [], 0, 0);
        return leaves;
    }
}

public sealed class PageHeader
{
    public PageType Type { get; init; }
    public int UncompressedSize { get; init; }
    public int CompressedSize { get; init; }
    public int? Crc { get; init; }
    // Data page v1
    public int NumValues { get; init; }
    public ValueEncoding Encoding { get; init; }
    public ValueEncoding DefLevelEncoding { get; init; }
    public ValueEncoding RepLevelEncoding { get; init; }
    public Statistics? Statistics { get; init; }
    // Dictionary page
    public bool? DictionaryIsSorted { get; init; }
    // Data page v2
    public int NumNulls { get; init; }
    public int NumRows { get; init; }
    public int DefLevelsByteLength { get; init; }
    public int RepLevelsByteLength { get; init; }
    public bool IsCompressed { get; init; } = true;

    public static PageHeader FromThrift(TStruct s)
    {
        var type = (PageType)(s.GetLong(1) ?? throw new ParquetException("page header without type"));
        var dph = s.GetStruct(5);
        var dict = s.GetStruct(7);
        var v2 = s.GetStruct(8);
        return new PageHeader
        {
            Type = type,
            UncompressedSize = (int)(s.GetLong(2) ?? 0),
            CompressedSize = (int)(s.GetLong(3) ?? 0),
            Crc = (int?)s.GetLong(4),
            NumValues = (int)(dph?.GetLong(1) ?? dict?.GetLong(1) ?? v2?.GetLong(1) ?? 0),
            Encoding = (ValueEncoding)(dph?.GetLong(2) ?? dict?.GetLong(2) ?? v2?.GetLong(4) ?? 0),
            DefLevelEncoding = (ValueEncoding)(dph?.GetLong(3) ?? (long)ValueEncoding.Rle),
            RepLevelEncoding = (ValueEncoding)(dph?.GetLong(4) ?? (long)ValueEncoding.Rle),
            Statistics = Statistics.FromThrift(dph?.GetStruct(5) ?? v2?.GetStruct(8)),
            DictionaryIsSorted = dict?.GetBool(3),
            NumNulls = (int)(v2?.GetLong(2) ?? 0),
            NumRows = (int)(v2?.GetLong(3) ?? 0),
            DefLevelsByteLength = (int)(v2?.GetLong(5) ?? 0),
            RepLevelsByteLength = (int)(v2?.GetLong(6) ?? 0),
            IsCompressed = v2?.GetBool(7) ?? true,
        };
    }
}
