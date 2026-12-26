namespace ParquetLens.Core;

/// <summary>An opened Parquet file: raw bytes plus the decoded footer.
/// Column data is decoded on demand from the same buffer.</summary>
public sealed class ParquetFile
{
    public required byte[] Data { get; init; }
    public required FileMetaData Meta { get; init; }
    public required int FooterLength { get; init; }
    public long FooterOffset => Data.Length - 8L - FooterLength;

    private List<LeafColumn>? _leaves;
    public List<LeafColumn> Leaves => _leaves ??= Meta.Leaves();

    public static ParquetFile Open(byte[] data)
    {
        if (data.Length < 12)
            throw new ParquetException($"file is {data.Length} bytes; a parquet file needs at least 12");
        if (!data.AsSpan(0, 4).SequenceEqual("PAR1"u8))
            throw new ParquetException("missing PAR1 magic at start of file", 0);
        if (data.AsSpan(data.Length - 4, 4).SequenceEqual("PARE"u8))
            throw new ParquetException("encrypted parquet file (PARE magic); decryption is not supported", data.Length - 4);
        if (!data.AsSpan(data.Length - 4, 4).SequenceEqual("PAR1"u8))
            throw new ParquetException("missing PAR1 magic at end of file", data.Length - 4);
        int footerLength = BitConverter.ToInt32(data, data.Length - 8);
        if (footerLength <= 0 || footerLength > data.Length - 12)
            throw new ParquetException($"footer length {footerLength} does not fit in a {data.Length}-byte file", data.Length - 8);
        int footerStart = data.Length - 8 - footerLength;
        var reader = new ThriftReader(data, footerStart, footerLength);
        var footer = reader.ReadStruct();
        if (reader.Pos != data.Length - 8)
            throw new ParquetException($"footer thrift ended {data.Length - 8 - reader.Pos} byte(s) before the footer length field", reader.Pos);
        return new ParquetFile
        {
            Data = data,
            Meta = FileMetaData.FromThrift(footer),
            FooterLength = footerLength,
        };
    }

    public sealed record PageInfo(long Offset, PageHeader Header, int HeaderLength)
    {
        public long DataOffset => Offset + HeaderLength;
        public long EndOffset => DataOffset + Header.CompressedSize;
    }

    /// <summary>Walk the pages of one column chunk using the chunk's total
    /// compressed size as the boundary, exactly as a reader must.</summary>
    public List<PageInfo> Pages(ColumnMetaData column)
    {
        var pages = new List<PageInfo>();
        long offset = column.StartOffset;
        long end = offset + column.TotalCompressedSize;
        if (offset < 4 || end > Data.Length)
            throw new ParquetException(
                $"column {string.Join(".", column.PathInSchema)} chunk [{offset}, {end}) lies outside the {Data.Length}-byte file", offset);
        while (offset < end)
        {
            var reader = new ThriftReader(Data, (int)offset, (int)(end - offset));
            PageHeader header;
            try { header = PageHeader.FromThrift(reader.ReadStruct()); }
            catch (ParquetException ex) { throw new ParquetException($"bad page header in column {string.Join(".", column.PathInSchema)}: {ex.Message}", offset); }
            int headerLength = reader.Pos - (int)offset;
            if (header.CompressedSize < 0 || offset + headerLength + header.CompressedSize > end)
                throw new ParquetException(
                    $"page at {offset} claims {header.CompressedSize} compressed bytes, overrunning its column chunk", offset);
            pages.Add(new PageInfo(offset, header, headerLength));
            offset += headerLength + header.CompressedSize;
            if (pages.Count > 1_000_000) throw new ParquetException("implausible page count in one column chunk", offset);
        }
        return pages;
    }
}
