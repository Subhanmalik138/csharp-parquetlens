using System.Text;
using ParquetLens.Core;

namespace ParquetLens.Tests;

public class WriterReaderTests
{
    private static List<ColumnDef> SampleColumns() =>
    [
        ColumnDef.Int64s("id", [1L, 2, 3, 4], optional: false),
        ColumnDef.Strings("name", ["ann", null, "cy", "ann"]),
        ColumnDef.Doubles("score", [1.5, 2.25, null, -0.0]),
        ColumnDef.Bools("ok", [true, false, true, null]),
        ColumnDef.Int32s("age", [30, 41, null, 22]),
    ];

    private static List<PValue?[]> RoundTripRows(WriterOptions options)
    {
        byte[] bytes = ParquetWriter.Write(SampleColumns(), options);
        var file = ParquetFile.Open(bytes);
        return ColumnDecoder.ReadRows(file, Enumerable.Range(0, file.Leaves.Count).ToList(), 100);
    }

    [Fact]
    public void PlainRoundTripPreservesValuesAndNulls()
    {
        var rows = RoundTripRows(new WriterOptions());
        Assert.Equal(4, rows.Count);
        Assert.Equal(1L, rows[0][0]!.AsLong);
        Assert.Equal("ann", rows[0][1]!.Format(new LogicalAnnotation("STRING")));
        Assert.Null(rows[1][1]);
        Assert.Null(rows[2][2]);
        Assert.True(rows[0][3]!.AsBool);
        Assert.Null(rows[3][3]);
        Assert.Equal(22L, rows[3][4]!.AsLong);
    }

    [Fact]
    public void DictionaryGzipRoundTrip()
    {
        var rows = RoundTripRows(new WriterOptions { UseDictionary = true, Codec = Codec.Gzip });
        Assert.Equal("cy", rows[2][1]!.Format(new LogicalAnnotation("STRING")));
        Assert.Equal(2.25, (double)rows[1][2]!.Raw);
    }

    [Fact]
    public void DataPageV2BrotliRoundTrip()
    {
        var rows = RoundTripRows(new WriterOptions
        {
            UseDictionary = true, Codec = Codec.Brotli, DataPageV2 = true,
        });
        Assert.Equal(4, rows.Count);
        Assert.Null(rows[1][1]);
        Assert.Equal(41L, rows[1][4]!.AsLong);
    }

    [Fact]
    public void RowGroupsSplitAndReassemble()
    {
        byte[] bytes = ParquetWriter.Write(SampleColumns(), new WriterOptions { RowGroupSize = 3 });
        var file = ParquetFile.Open(bytes);
        Assert.Equal(2, file.Meta.RowGroups.Count);
        Assert.Equal(3, file.Meta.RowGroups[0].NumRows);
        Assert.Equal(1, file.Meta.RowGroups[1].NumRows);
        Assert.Equal(4, ColumnDecoder.ReadRows(file, [0], 100).Count);
    }

    [Fact]
    public void EmptyTableWritesReadableFile()
    {
        byte[] bytes = ParquetWriter.Write(
            [ColumnDef.Int64s("id", Array.Empty<long?>())], new WriterOptions());
        var file = ParquetFile.Open(bytes);
        Assert.Equal(0, file.Meta.NumRows);
        Assert.Empty(ColumnDecoder.ReadRows(file, [0], 10));
        Assert.Empty(Audit.Check(file));
    }

    [Fact]
    public void StatisticsMatchData()
    {
        byte[] bytes = ParquetWriter.Write(SampleColumns(), new WriterOptions());
        var file = ParquetFile.Open(bytes);
        var nameStats = file.Meta.RowGroups[0].Columns[1].MetaData!.Statistics!;
        Assert.Equal(1, nameStats.NullCount);
        Assert.Equal(2, nameStats.DistinctCount);
        Assert.Equal("ann", Encoding.UTF8.GetString(nameStats.MinValue!));
        Assert.Equal("cy", Encoding.UTF8.GetString(nameStats.MaxValue!));
    }

    [Fact]
    public void LogicalTypesSurviveRoundTrip()
    {
        var columns = new List<ColumnDef>
        {
            ColumnDef.Int32s("d", [19723], logical: new LogicalAnnotation("DATE")),
            ColumnDef.Int64s("ts", [1704164645000L],
                logical: new LogicalAnnotation("TIMESTAMP", TimeUnit: "MILLIS", AdjustedToUtc: true)),
            ColumnDef.Int32s("u", [200], logical: new LogicalAnnotation("INTEGER", BitWidth: 8, IsSigned: false)),
        };
        var file = ParquetFile.Open(ParquetWriter.Write(columns, new WriterOptions()));
        Assert.Equal("DATE", file.Leaves[0].Element.Logical!.Kind);
        Assert.Equal("TIMESTAMP(millis, utc)", file.Leaves[1].Element.Logical!.ToString());
        Assert.Equal("UINT_8", file.Leaves[2].Element.Logical!.ToString());
    }

    [Fact]
    public void RequiredColumnRejectsNull()
    {
        Assert.Throws<ArgumentException>(() => ParquetWriter.Write(
            [ColumnDef.Int64s("id", [1L, null], optional: false)], new WriterOptions()));
    }

    [Fact]
    public void AuditIsCleanOnOwnFiles()
    {
        foreach (var options in new[]
        {
            new WriterOptions(),
            new WriterOptions { UseDictionary = true, Codec = Codec.Gzip, RowGroupSize = 2 },
            new WriterOptions { DataPageV2 = true, Codec = Codec.Brotli },
        })
        {
            var file = ParquetFile.Open(ParquetWriter.Write(SampleColumns(), options));
            Assert.Empty(Audit.Check(file));
        }
    }

    [Fact]
    public void AuditCatchesFooterRowCountMismatch()
    {
        byte[] bytes = ParquetWriter.Write(SampleColumns(), new WriterOptions());
        byte[] tampered = TamperFooter(bytes, footer => footer.Fields[3] = T.Long(999));
        var findings = Audit.Check(ParquetFile.Open(tampered));
        Assert.Contains(findings, f => f.Severity == "error" && f.Message.Contains("num_rows"));
    }

    [Fact]
    public void AuditCatchesWrongNullCountStatistic()
    {
        byte[] bytes = ParquetWriter.Write(SampleColumns(), new WriterOptions());
        byte[] tampered = TamperFooter(bytes, footer =>
        {
            var rowGroup = (TStruct)footer.GetList(4)[0];
            var chunk = (TStruct)rowGroup.GetList(1)[1];
            var stats = chunk.GetStruct(3)!.GetStruct(12)!;
            stats.Fields[3] = T.Long(0); // name column really has 1 null
        });
        var findings = Audit.Check(ParquetFile.Open(tampered));
        Assert.Contains(findings, f => f.Severity == "error" && f.Message.Contains("null_count"));
    }

    private static byte[] TamperFooter(byte[] bytes, Action<TStruct> edit)
    {
        int footerLength = BitConverter.ToInt32(bytes, bytes.Length - 8);
        int footerStart = bytes.Length - 8 - footerLength;
        var footer = new ThriftReader(bytes, footerStart, footerLength).ReadStruct();
        edit(footer);
        var writer = new ThriftWriter();
        writer.WriteStruct(footer);
        byte[] newFooter = writer.ToArray();
        return bytes[..footerStart]
            .Concat(newFooter)
            .Concat(BitConverter.GetBytes(newFooter.Length))
            .Concat("PAR1"u8.ToArray())
            .ToArray();
    }

    [Fact]
    public void BadMagicAndTruncationThrow()
    {
        Assert.Throws<ParquetException>(() => ParquetFile.Open(new byte[20]));
        byte[] bytes = ParquetWriter.Write(SampleColumns(), new WriterOptions());
        Assert.Throws<ParquetException>(() => ParquetFile.Open(bytes[..^20]));
    }

    [Fact]
    public void DictionaryIndexOutOfRangeThrows()
    {
        var leaf = new LeafColumn(
            new SchemaElement { Name = "s", Type = PhysicalType.ByteArray, Repetition = Repetition.Optional },
            ["s"], 1, 0);
        byte[] page = [3, .. ParquetWriter.RleHybridEncode([5], 3)];
        var dictionary = new List<PValue> { PValue.OfBytes("a"u8.ToArray()) };
        Assert.Throws<ParquetException>(() =>
            ColumnDecoder.DecodeValues(page, ValueEncoding.RleDictionary, leaf, 1, dictionary));
    }

    [Fact]
    public void NestedListSchemaLeavesGetDefAndRepLevels()
    {
        // message schema { optional group lst (LIST) { repeated group list {
        //   optional int32 element; } } }
        TStruct Element(string name, long? type, long repetition, int children, long? converted = null) =>
            T.Struct((1, type is { } t ? T.I32(t) : null), (3, T.I32(repetition)),
                (4, T.Str(name)), (5, children > 0 ? T.I32(children) : null),
                (6, converted is { } c ? T.I32(c) : null));
        var footer = T.Struct(
            (1, T.I32(1)),
            (2, T.Structs([
                T.Struct((4, T.Str("schema")), (5, T.I32(1))),
                Element("lst", null, 1, 1, converted: 3),
                Element("list", null, 2, 1),
                Element("element", 1, 1, 0),
            ])),
            (3, T.Long(0)),
            (4, T.Structs([])));
        var writer = new ThriftWriter();
        writer.WriteStruct(footer);
        byte[] footerBytes = writer.ToArray();
        byte[] file = "PAR1"u8.ToArray().Concat(footerBytes)
            .Concat(BitConverter.GetBytes(footerBytes.Length)).Concat("PAR1"u8.ToArray()).ToArray();
        var opened = ParquetFile.Open(file);
        var leaf = Assert.Single(opened.Leaves);
        Assert.Equal("lst.list.element", leaf.DottedPath);
        Assert.Equal(3, leaf.MaxDefLevel);
        Assert.Equal(1, leaf.MaxRepLevel);
        Assert.Throws<ParquetException>(() => ColumnDecoder.ReadRows(opened, [0], 10));
    }
}

public class ValueFormatTests
{
    [Fact]
    public void DecimalFormatsFromIntAndBytes()
    {
        var logical = new LogicalAnnotation("DECIMAL", Scale: 2, Precision: 10);
        Assert.Equal("12.34", PValue.OfInt64(1234).Format(logical));
        Assert.Equal("-0.05", PValue.OfInt32(-5).Format(logical));
        Assert.Equal("100.00", PValue.OfFixed([0x27, 0x10]).Format(logical)); // 10000 unscaled
    }

    [Fact]
    public void DateAndTimestampFormat()
    {
        Assert.Equal("2024-01-02",
            PValue.OfInt32(19724).Format(new LogicalAnnotation("DATE")));
        var ts = new LogicalAnnotation("TIMESTAMP", TimeUnit: "MILLIS", AdjustedToUtc: true);
        Assert.Equal("2024-01-02T03:04:05.000Z", PValue.OfInt64(1704164645000L).Format(ts));
    }

    [Fact]
    public void UnsignedAndUuidFormat()
    {
        var u8 = new LogicalAnnotation("INTEGER", BitWidth: 8, IsSigned: false);
        Assert.Equal("200", PValue.OfInt32(200).Format(u8));
        var uuid = new LogicalAnnotation("UUID");
        byte[] bytes = Convert.FromHexString("00112233445566778899aabbccddeeff");
        Assert.Equal("00112233-4455-6677-8899-aabbccddeeff", PValue.OfFixed(bytes).Format(uuid));
    }

    [Fact]
    public void Int96FormatsAsTimestamp()
    {
        // 2024-01-02 03:04:05 UTC: Julian day 2460312, nanos = 11045s
        var bytes = new byte[12];
        BitConverter.GetBytes(11045UL * 1_000_000_000UL).CopyTo(bytes, 0);
        BitConverter.GetBytes(2460312u).CopyTo(bytes, 8);
        var value = new PValue(PhysicalType.Int96, bytes);
        Assert.StartsWith("2024-01-02T03:04:05", value.Format(null));
    }

    [Fact]
    public void FloatOrderingPutsNegativeZeroFirstAndNanLast()
    {
        Assert.True(PValue.OfDouble(-0.0).CompareTo(PValue.OfDouble(0.0), null) < 0);
        Assert.True(PValue.OfDouble(double.NaN).CompareTo(PValue.OfDouble(1e308), null) > 0);
    }

    [Fact]
    public void ByteArrayOrderingIsUnsignedLexicographic()
    {
        Assert.True(PValue.OfBytes([0xFF]).CompareTo(PValue.OfBytes([0x01, 0x00]), null) > 0);
        Assert.True(PValue.OfBytes("ann"u8.ToArray()).CompareTo(PValue.OfBytes("cy"u8.ToArray()), null) < 0);
    }
}
