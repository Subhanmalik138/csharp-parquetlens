namespace ParquetLens.Core;

/// <summary>One leaf column decoded from one row group. Values aligns with
/// DefLevels: an entry is null exactly where def level &lt; max def level.</summary>
public sealed class ColumnData
{
    public required LeafColumn Leaf { get; init; }
    public required int[] DefLevels { get; init; }
    public required int[] RepLevels { get; init; }
    public required List<PValue?> Values { get; init; }
    public int DictionarySize { get; init; } = -1;
    public int NullCount => Values.Count(v => v is null);
}

public static class ColumnDecoder
{
    public static ColumnData Decode(ParquetFile file, int rowGroupIndex, int leafIndex)
    {
        var leaf = file.Leaves[leafIndex];
        var rowGroup = file.Meta.RowGroups[rowGroupIndex];
        if (leafIndex >= rowGroup.Columns.Count)
            throw new ParquetException($"row group {rowGroupIndex} has {rowGroup.Columns.Count} columns, schema has {file.Leaves.Count} leaves");
        var meta = rowGroup.Columns[leafIndex].MetaData
            ?? throw new ParquetException($"column {leaf.DottedPath} has no metadata (external column chunk?)");

        var defLevels = new List<int>();
        var repLevels = new List<int>();
        var values = new List<PValue?>();
        List<PValue>? dictionary = null;

        foreach (var page in file.Pages(meta))
        {
            var header = page.Header;
            var raw = file.Data.AsSpan((int)page.DataOffset, header.CompressedSize);
            switch (header.Type)
            {
                case PageType.DictionaryPage:
                {
                    var data = Decoders.Decompress(meta.Codec, raw, header.UncompressedSize);
                    dictionary = Decoders.PlainDecode(data, leaf.Element.Type!.Value,
                        leaf.Element.TypeLength ?? 0, header.NumValues, out _);
                    break;
                }
                case PageType.DataPage:
                {
                    var data = Decoders.Decompress(meta.Codec, raw, header.UncompressedSize);
                    int pos = 0;
                    var rep = DecodeLevels(data, pos, header.RepLevelEncoding, leaf.MaxRepLevel, header.NumValues, out int used);
                    pos += used;
                    var def = DecodeLevels(data, pos, header.DefLevelEncoding, leaf.MaxDefLevel, header.NumValues, out used);
                    pos += used;
                    AppendValues(data[pos..], header, leaf, def, dictionary, values);
                    repLevels.AddRange(rep);
                    defLevels.AddRange(def);
                    break;
                }
                case PageType.DataPageV2:
                {
                    // Levels sit uncompressed at the front of a v2 page and are
                    // RLE-hybrid without a length prefix; only values compress.
                    int levelsLength = header.RepLevelsByteLength + header.DefLevelsByteLength;
                    if (levelsLength > raw.Length)
                        throw new ParquetException($"data page v2 levels ({levelsLength} bytes) overrun the {raw.Length}-byte page", page.Offset);
                    var rep = DecodeLevelsV2(raw[..header.RepLevelsByteLength], leaf.MaxRepLevel, header.NumValues);
                    var def = DecodeLevelsV2(
                        raw.Slice(header.RepLevelsByteLength, header.DefLevelsByteLength), leaf.MaxDefLevel, header.NumValues);
                    var valueBytes = raw[levelsLength..];
                    int uncompressedValues = header.UncompressedSize - levelsLength;
                    var data = header.IsCompressed && meta.Codec != Codec.Uncompressed
                        ? Decoders.Decompress(meta.Codec, valueBytes, uncompressedValues)
                        : valueBytes.ToArray();
                    AppendValues(data, header, leaf, def, dictionary, values);
                    repLevels.AddRange(rep);
                    defLevels.AddRange(def);
                    break;
                }
                case PageType.IndexPage:
                    break; // column/offset index pages carry no values
                default:
                    throw new ParquetException($"unknown page type {(int)header.Type} in column {leaf.DottedPath}", page.Offset);
            }
        }

        return new ColumnData
        {
            Leaf = leaf,
            DefLevels = [.. defLevels],
            RepLevels = [.. repLevels],
            Values = values,
            DictionarySize = dictionary?.Count ?? -1,
        };
    }

    private static void AppendValues(ReadOnlySpan<byte> data, PageHeader header, LeafColumn leaf,
        int[] defLevels, List<PValue>? dictionary, List<PValue?> output)
    {
        int present = defLevels.Count(d => d == leaf.MaxDefLevel);
        var decoded = DecodeValues(data, header.Encoding, leaf, present, dictionary);
        int next = 0;
        foreach (int def in defLevels)
            output.Add(def == leaf.MaxDefLevel ? decoded[next++] : null);
    }

    public static List<PValue> DecodeValues(ReadOnlySpan<byte> data, ValueEncoding encoding,
        LeafColumn leaf, int count, List<PValue>? dictionary)
    {
        var type = leaf.Element.Type!.Value;
        int typeLength = leaf.Element.TypeLength ?? 0;
        switch (encoding)
        {
            case ValueEncoding.Plain:
                return Decoders.PlainDecode(data, type, typeLength, count, out _);
            case ValueEncoding.PlainDictionary or ValueEncoding.RleDictionary:
            {
                if (dictionary is null)
                    throw new ParquetException($"column {leaf.DottedPath} uses dictionary encoding but has no dictionary page");
                if (data.Length < 1) throw new ParquetException("dictionary-encoded page is empty");
                int bitWidth = data[0];
                var indices = Decoders.RleHybridDecode(data[1..], bitWidth, count, out _);
                var values = new List<PValue>(count);
                foreach (int index in indices)
                {
                    if (index < 0 || index >= dictionary.Count)
                        throw new ParquetException(
                            $"dictionary index {index} outside dictionary of {dictionary.Count} entries in column {leaf.DottedPath}");
                    values.Add(dictionary[index]);
                }
                return values;
            }
            case ValueEncoding.Rle:
            {
                // RLE-encoded booleans carry a 4-byte length prefix, like levels.
                if (type != PhysicalType.Boolean)
                    throw new ParquetException($"RLE value encoding is only defined for BOOLEAN, not {type}");
                if (data.Length < 4) throw new ParquetException("truncated RLE boolean page");
                int length = BitConverter.ToInt32(data);
                if (length < 0 || 4 + length > data.Length)
                    throw new ParquetException($"RLE boolean length {length} overruns page");
                var bits = Decoders.RleHybridDecode(data.Slice(4, length), 1, count, out _);
                return bits.Select(b => PValue.OfBool(b == 1)).ToList();
            }
            case ValueEncoding.BitPacked:
                throw new ParquetException("deprecated BIT_PACKED value encoding is not supported");
            case ValueEncoding.DeltaBinaryPacked:
            {
                var longs = Decoders.DeltaBinaryPackedDecode(data, count, out _);
                return type switch
                {
                    PhysicalType.Int32 => longs.Select(v => PValue.OfInt32(checked((int)v))).ToList(),
                    PhysicalType.Int64 => longs.Select(PValue.OfInt64).ToList(),
                    _ => throw new ParquetException($"DELTA_BINARY_PACKED is not defined for {type}"),
                };
            }
            case ValueEncoding.DeltaLengthByteArray:
                return Decoders.DeltaLengthByteArrayDecode(data, count, out _);
            case ValueEncoding.DeltaByteArray:
                return Decoders.DeltaByteArrayDecode(data, count, out _);
            case ValueEncoding.ByteStreamSplit:
                return Decoders.ByteStreamSplitDecode(data, type, typeLength, count, out _);
            default:
                throw new ParquetException($"unsupported value encoding {encoding} in column {leaf.DottedPath}");
        }
    }

    private static int[] DecodeLevels(ReadOnlySpan<byte> data, int offset, ValueEncoding encoding,
        int maxLevel, int count, out int consumed)
    {
        if (maxLevel == 0) { consumed = 0; return new int[count]; }
        int bitWidth = Decoders.BitWidthFor(maxLevel);
        var slice = data[offset..];
        switch (encoding)
        {
            case ValueEncoding.Rle:
            {
                if (slice.Length < 4) throw new ParquetException("truncated RLE level length", offset);
                int length = BitConverter.ToInt32(slice);
                if (length < 0 || 4 + length > slice.Length)
                    throw new ParquetException($"RLE level length {length} overruns page", offset);
                var levels = Decoders.RleHybridDecode(slice.Slice(4, length), bitWidth, count, out _);
                consumed = 4 + length;
                return levels;
            }
            case ValueEncoding.BitPacked:
                return Decoders.BitPackedMsbDecode(slice, bitWidth, count, out consumed);
            default:
                throw new ParquetException($"unsupported level encoding {encoding}", offset);
        }
    }

    private static int[] DecodeLevelsV2(ReadOnlySpan<byte> data, int maxLevel, int count)
    {
        if (maxLevel == 0) return new int[count];
        return Decoders.RleHybridDecode(data, Decoders.BitWidthFor(maxLevel), count, out _);
    }

    /// <summary>Assemble flat rows across row groups. Repeated (nested list)
    /// columns cannot be flattened honestly, so they are rejected by name.</summary>
    public static List<PValue?[]> ReadRows(ParquetFile file, IReadOnlyList<int> leafIndices, int limit)
    {
        foreach (int i in leafIndices)
            if (file.Leaves[i].MaxRepLevel > 0)
                throw new ParquetException(
                    $"column {file.Leaves[i].DottedPath} is repeated/nested (max rep level {file.Leaves[i].MaxRepLevel}); rows can only flatten non-repeated columns");
        var rows = new List<PValue?[]>();
        for (int rg = 0; rg < file.Meta.RowGroups.Count && rows.Count < limit; rg++)
        {
            var columns = leafIndices.Select(i => Decode(file, rg, i)).ToList();
            int rowCount = columns.Count == 0 ? 0 : columns[0].Values.Count;
            for (int r = 0; r < rowCount && rows.Count < limit; r++)
                rows.Add(columns.Select(c => c.Values[r]).ToArray());
        }
        return rows;
    }
}
