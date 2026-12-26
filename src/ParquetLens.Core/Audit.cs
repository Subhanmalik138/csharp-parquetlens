namespace ParquetLens.Core;

public sealed record Finding(string Severity, string Where, string Message)
{
    public override string ToString() => $"{Severity,-7} {Where}: {Message}";
}

/// <summary>
/// Structural audit of a Parquet file: footer consistency, column-chunk
/// bounds, page walks, and a full decode cross-checked against the footer
/// statistics. Errors are things a reader would trip over; warnings are
/// legal-but-suspicious states (unsupported codec for this tool, missing
/// statistics, deprecated encodings).
/// </summary>
public static class Audit
{
    public static List<Finding> Check(ParquetFile file)
    {
        var findings = new List<Finding>();
        void Error(string where, string msg) => findings.Add(new("error", where, msg));
        void Warn(string where, string msg) => findings.Add(new("warning", where, msg));
        var meta = file.Meta;

        List<LeafColumn> leaves;
        try { leaves = file.Leaves; }
        catch (ParquetException ex) { Error("schema", ex.Message); return findings; }

        if (meta.RowGroups.Sum(rg => rg.NumRows) != meta.NumRows)
            Error("footer", $"row groups hold {meta.RowGroups.Sum(rg => rg.NumRows)} rows but footer num_rows is {meta.NumRows}");
        if (meta.Version is < 1 or > 2)
            Warn("footer", $"format version {meta.Version} is outside the known 1-2 range");

        for (int rgIndex = 0; rgIndex < meta.RowGroups.Count; rgIndex++)
        {
            var rowGroup = meta.RowGroups[rgIndex];
            string rgWhere = $"row group {rgIndex}";
            if (rowGroup.Columns.Count != leaves.Count)
            {
                Error(rgWhere, $"{rowGroup.Columns.Count} column chunks for {leaves.Count} schema leaves");
                continue;
            }
            for (int i = 0; i < leaves.Count; i++)
            {
                var leaf = leaves[i];
                string where = $"{rgWhere} column {leaf.DottedPath}";
                var chunk = rowGroup.Columns[i].MetaData;
                if (chunk is null) { Error(where, "column chunk has no metadata"); continue; }
                if (chunk.Type != leaf.Element.Type)
                    Error(where, $"chunk type {chunk.Type} does not match schema type {leaf.Element.Type}");
                if (string.Join(".", chunk.PathInSchema) != leaf.DottedPath)
                    Error(where, $"chunk path_in_schema is '{string.Join(".", chunk.PathInSchema)}'");
                if (leaf.MaxRepLevel == 0 && chunk.NumValues != rowGroup.NumRows)
                    Error(where, $"chunk num_values {chunk.NumValues} != row group rows {rowGroup.NumRows} for a non-repeated column");
                if (chunk.Codec is Codec.Zstd or Codec.Lzo or Codec.Lz4)
                    Warn(where, $"codec {chunk.Codec} cannot be decoded by parquetlens; page contents were not verified");
                foreach (var encoding in chunk.Encodings)
                    if (encoding is ValueEncoding.PlainDictionary or ValueEncoding.BitPacked)
                        Warn(where, $"deprecated encoding {encoding} in use");
                if (chunk.Statistics is null)
                    Warn(where, "no column statistics in footer (predicate pushdown will not work)");

                List<ParquetFile.PageInfo> pages;
                try { pages = file.Pages(chunk); }
                catch (ParquetException ex) { Error(where, ex.Message); continue; }

                long pageValues = pages.Where(p => p.Header.Type is PageType.DataPage or PageType.DataPageV2)
                    .Sum(p => (long)p.Header.NumValues);
                if (pageValues != chunk.NumValues)
                    Error(where, $"data pages hold {pageValues} values but chunk num_values is {chunk.NumValues}");
                bool hasDictionaryPage = pages.Any(p => p.Header.Type == PageType.DictionaryPage);
                bool usesDictionary = chunk.Encodings.Any(e => e is ValueEncoding.RleDictionary or ValueEncoding.PlainDictionary);
                if (usesDictionary && !hasDictionaryPage)
                    Error(where, "dictionary encoding declared but no dictionary page in chunk");
                if (hasDictionaryPage && pages[0].Header.Type != PageType.DictionaryPage)
                    Error(where, "dictionary page is not the first page in the chunk");
                foreach (var page in pages)
                    if (page.EndOffset > file.FooterOffset)
                        Error(where, $"page at {page.Offset} extends into the footer");

                // Full decode cross-check, where this tool can decode the codec.
                if (chunk.Codec is Codec.Zstd or Codec.Lzo or Codec.Lz4) continue;
                ColumnData data;
                try { data = ColumnDecoder.Decode(file, rgIndex, i); }
                catch (ParquetException ex) { Error(where, $"decode failed: {ex.Message}"); continue; }
                if (data.Values.Count != chunk.NumValues)
                    Error(where, $"decoded {data.Values.Count} entries, chunk num_values is {chunk.NumValues}");
                var stats = chunk.Statistics;
                if (stats?.NullCount is { } nullCount && nullCount != data.NullCount)
                    Error(where, $"statistics null_count {nullCount} but decoded {data.NullCount} nulls");
                var present = data.Values.Where(v => v is not null).Select(v => v!).ToList();
                if (present.Count > 0 && stats is not null)
                {
                    var logical = leaf.Element.Logical;
                    var actualMin = present.Aggregate((a, b) => b.CompareTo(a, logical) < 0 ? b : a);
                    var actualMax = present.Aggregate((a, b) => b.CompareTo(a, logical) > 0 ? b : a);
                    CheckStatBound(stats.MinValue, actualMin, "min_value", isMin: true);
                    CheckStatBound(stats.MaxValue, actualMax, "max_value", isMin: false);
                    void CheckStatBound(byte[]? bound, PValue actual, string name, bool isMin)
                    {
                        if (bound is null) return;
                        PValue claimed;
                        try { claimed = PValue.FromPlainBytes(leaf.Element.Type!.Value, bound); }
                        catch { Error(where, $"statistics {name} is not a valid {leaf.Element.Type} value"); return; }
                        int cmp = actual.CompareTo(claimed, logical);
                        if (isMin && cmp < 0)
                            Error(where, $"decoded minimum {actual.Format(logical)} is below statistics {name} {claimed.Format(logical)}");
                        if (!isMin && cmp > 0)
                            Error(where, $"decoded maximum {actual.Format(logical)} is above statistics {name} {claimed.Format(logical)}");
                    }
                }
            }
        }
        return findings;
    }
}
