using System.IO.Compression;

namespace ParquetLens.Core;

/// <summary>Byte-level decoders for Parquet value/level encodings and page
/// compression codecs. Everything is bounds-checked: a corrupt page raises
/// ParquetException with an offset instead of reading past the buffer.</summary>
public static class Decoders
{
    public static int BitWidthFor(int maxValue)
    {
        int width = 0;
        while ((1 << width) <= maxValue) width++;
        return width;
    }

    // ---- RLE / bit-packed hybrid (parquet-format Encodings.md) ----
    public static int[] RleHybridDecode(ReadOnlySpan<byte> data, int bitWidth, int count, out int consumed)
    {
        var result = new int[count];
        int pos = 0, filled = 0;
        int valueBytes = (bitWidth + 7) / 8;
        while (filled < count)
        {
            if (pos >= data.Length)
                throw new ParquetException($"RLE stream ended after {filled} of {count} values", pos);
            ulong header = ReadUVarint(data, ref pos);
            if ((header & 1) == 0)
            {
                int runLength = (int)(header >> 1);
                if (runLength > count - filled)
                    throw new ParquetException($"RLE run of {runLength} overruns {count} expected values", pos);
                if (pos + valueBytes > data.Length) throw new ParquetException("truncated RLE run value", pos);
                int value = 0;
                for (int i = 0; i < valueBytes; i++) value |= data[pos + i] << (8 * i);
                pos += valueBytes;
                for (int i = 0; i < runLength; i++) result[filled++] = value;
            }
            else
            {
                int groups = (int)(header >> 1);
                int total = groups * 8;
                int byteCount = groups * bitWidth;
                if (pos + byteCount > data.Length)
                    throw new ParquetException("truncated bit-packed run in RLE stream", pos);
                var reader = new BitReader(data.Slice(pos, byteCount));
                for (int i = 0; i < total && filled < count; i++)
                    result[filled++] = reader.Read(bitWidth);
                pos += byteCount;
            }
        }
        consumed = pos;
        return result;
    }

    public static ulong ReadUVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (pos >= data.Length) throw new ParquetException("truncated varint", pos);
            if (shift >= 70) throw new ParquetException("varint too long", pos);
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }
    }

    public static long ReadZigzag(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong v = ReadUVarint(data, ref pos);
        return (long)(v >> 1) ^ -(long)(v & 1);
    }

    /// <summary>Deprecated BIT_PACKED level encoding: MSB-first packing.</summary>
    public static int[] BitPackedMsbDecode(ReadOnlySpan<byte> data, int bitWidth, int count, out int consumed)
    {
        int byteCount = (count * bitWidth + 7) / 8;
        if (byteCount > data.Length) throw new ParquetException("truncated BIT_PACKED data", 0);
        var result = new int[count];
        int bitPos = 0;
        for (int i = 0; i < count; i++)
        {
            int value = 0;
            for (int b = 0; b < bitWidth; b++)
            {
                int byteIndex = bitPos / 8, bitIndex = 7 - bitPos % 8;
                value = (value << 1) | ((data[byteIndex] >> bitIndex) & 1);
                bitPos++;
            }
            result[i] = value;
        }
        consumed = byteCount;
        return result;
    }

    private static void Need(ReadOnlySpan<byte> data, int pos, int n, string what)
    {
        if (n < 0 || pos + n > data.Length)
            throw new ParquetException($"truncated PLAIN {what}: need {n} bytes at {pos}, have {data.Length - pos}", pos);
    }

    // ---- PLAIN ----
    public static List<PValue> PlainDecode(ReadOnlySpan<byte> data, PhysicalType type, int typeLength, int count, out int consumed)
    {
        var values = new List<PValue>(count);
        int pos = 0;
        switch (type)
        {
            case PhysicalType.Boolean:
            {
                int byteCount = (count + 7) / 8;
                Need(data, pos, byteCount, "boolean");
                for (int i = 0; i < count; i++)
                    values.Add(PValue.OfBool(((data[pos + i / 8] >> (i % 8)) & 1) == 1));
                pos += byteCount;
                break;
            }
            case PhysicalType.Int32:
                Need(data, pos, count * 4, "int32");
                for (int i = 0; i < count; i++) { values.Add(PValue.OfInt32(BitConverter.ToInt32(data[pos..]))); pos += 4; }
                break;
            case PhysicalType.Int64:
                Need(data, pos, count * 8, "int64");
                for (int i = 0; i < count; i++) { values.Add(PValue.OfInt64(BitConverter.ToInt64(data[pos..]))); pos += 8; }
                break;
            case PhysicalType.Int96:
                Need(data, pos, count * 12, "int96");
                for (int i = 0; i < count; i++) { values.Add(new PValue(type, data.Slice(pos, 12).ToArray())); pos += 12; }
                break;
            case PhysicalType.Float:
                Need(data, pos, count * 4, "float");
                for (int i = 0; i < count; i++) { values.Add(PValue.OfFloat(BitConverter.ToSingle(data[pos..]))); pos += 4; }
                break;
            case PhysicalType.Double:
                Need(data, pos, count * 8, "double");
                for (int i = 0; i < count; i++) { values.Add(PValue.OfDouble(BitConverter.ToDouble(data[pos..]))); pos += 8; }
                break;
            case PhysicalType.ByteArray:
                for (int i = 0; i < count; i++)
                {
                    Need(data, pos, 4, "byte array length");
                    int len = BitConverter.ToInt32(data[pos..]); pos += 4;
                    if (len < 0) throw new ParquetException($"negative byte array length {len}", pos - 4);
                    Need(data, pos, len, "byte array");
                    values.Add(PValue.OfBytes(data.Slice(pos, len).ToArray())); pos += len;
                }
                break;
            case PhysicalType.FixedLenByteArray:
                if (typeLength <= 0) throw new ParquetException("FIXED_LEN_BYTE_ARRAY without type_length");
                Need(data, pos, count * typeLength, "fixed byte array");
                for (int i = 0; i < count; i++) { values.Add(PValue.OfFixed(data.Slice(pos, typeLength).ToArray())); pos += typeLength; }
                break;
        }
        consumed = pos;
        return values;
    }

    // ---- DELTA_BINARY_PACKED ----
    public static long[] DeltaBinaryPackedDecode(ReadOnlySpan<byte> data, int expectedCount, out int consumed)
    {
        int pos = 0;
        int blockSize = checked((int)ReadUVarint(data, ref pos));
        int miniblocks = checked((int)ReadUVarint(data, ref pos));
        int total = checked((int)ReadUVarint(data, ref pos));
        if (blockSize <= 0 || miniblocks <= 0 || blockSize % miniblocks != 0)
            throw new ParquetException($"bad DELTA_BINARY_PACKED block geometry {blockSize}/{miniblocks}", 0);
        if (expectedCount >= 0 && total != expectedCount)
            throw new ParquetException($"DELTA_BINARY_PACKED header says {total} values, page expects {expectedCount}", 0);
        var result = new long[total];
        if (total == 0) { consumed = pos; return result; }
        result[0] = ReadZigzag(data, ref pos);
        int perMiniblock = blockSize / miniblocks;
        int filled = 1;
        while (filled < total)
        {
            long minDelta = ReadZigzag(data, ref pos);
            if (pos + miniblocks > data.Length) throw new ParquetException("truncated DELTA_BINARY_PACKED bit widths", pos);
            var widths = data.Slice(pos, miniblocks).ToArray();
            pos += miniblocks;
            foreach (byte width in widths)
            {
                int byteCount = (perMiniblock * width + 7) / 8;
                if (pos + byteCount > data.Length) throw new ParquetException("truncated DELTA_BINARY_PACKED miniblock", pos);
                var reader = new BitReader(data.Slice(pos, byteCount));
                for (int i = 0; i < perMiniblock && filled < total; i++)
                {
                    long delta = minDelta + (width == 0 ? 0 : reader.ReadLong(width));
                    result[filled] = result[filled - 1] + delta;
                    filled++;
                }
                pos += byteCount;
                if (filled >= total) break;
            }
        }
        consumed = pos;
        return result;
    }

    // ---- DELTA_LENGTH_BYTE_ARRAY / DELTA_BYTE_ARRAY ----
    public static List<PValue> DeltaLengthByteArrayDecode(ReadOnlySpan<byte> data, int count, out int consumed)
    {
        var lengths = DeltaBinaryPackedDecode(data, count, out int pos);
        var values = new List<PValue>(count);
        foreach (long len in lengths)
        {
            if (len < 0 || pos + len > data.Length) throw new ParquetException($"DELTA_LENGTH_BYTE_ARRAY length {len} overruns page", pos);
            values.Add(PValue.OfBytes(data.Slice(pos, (int)len).ToArray()));
            pos += (int)len;
        }
        consumed = pos;
        return values;
    }

    public static List<PValue> DeltaByteArrayDecode(ReadOnlySpan<byte> data, int count, out int consumed)
    {
        var prefixLengths = DeltaBinaryPackedDecode(data, count, out int pos);
        var suffixLengths = DeltaBinaryPackedDecode(data[pos..], count, out int used);
        pos += used;
        var values = new List<PValue>(count);
        byte[] previous = [];
        for (int i = 0; i < count; i++)
        {
            long prefix = prefixLengths[i], suffix = suffixLengths[i];
            if (prefix < 0 || prefix > previous.Length)
                throw new ParquetException($"DELTA_BYTE_ARRAY prefix length {prefix} exceeds previous value length {previous.Length}", pos);
            if (suffix < 0 || pos + suffix > data.Length)
                throw new ParquetException($"DELTA_BYTE_ARRAY suffix length {suffix} overruns page", pos);
            var value = new byte[prefix + suffix];
            previous.AsSpan(0, (int)prefix).CopyTo(value);
            data.Slice(pos, (int)suffix).CopyTo(value.AsSpan((int)prefix));
            pos += (int)suffix;
            values.Add(PValue.OfBytes(value));
            previous = value;
        }
        consumed = pos;
        return values;
    }

    // ---- BYTE_STREAM_SPLIT ----
    public static List<PValue> ByteStreamSplitDecode(ReadOnlySpan<byte> data, PhysicalType type, int typeLength, int count, out int consumed)
    {
        int width = type switch
        {
            PhysicalType.Float or PhysicalType.Int32 => 4,
            PhysicalType.Double or PhysicalType.Int64 => 8,
            PhysicalType.FixedLenByteArray => typeLength,
            _ => throw new ParquetException($"BYTE_STREAM_SPLIT is not defined for {type}"),
        };
        if (width <= 0 || data.Length < width * count)
            throw new ParquetException("truncated BYTE_STREAM_SPLIT data", 0);
        var values = new List<PValue>(count);
        var raw = new byte[width];
        for (int i = 0; i < count; i++)
        {
            for (int b = 0; b < width; b++) raw[b] = data[b * count + i];
            values.Add(PValue.FromPlainBytes(type, raw));
        }
        consumed = width * count;
        return values;
    }

    // ---- Compression ----
    public static byte[] Decompress(Codec codec, ReadOnlySpan<byte> data, int expectedSize)
    {
        byte[] result = codec switch
        {
            Codec.Uncompressed => data.ToArray(),
            Codec.Gzip => Inflate(data, s => new GZipStream(s, CompressionMode.Decompress)),
            Codec.Brotli => Inflate(data, s => new BrotliStream(s, CompressionMode.Decompress)),
            Codec.Snappy => SnappyDecompress(data),
            Codec.Lz4Raw => Lz4BlockDecompress(data, expectedSize),
            _ => throw new ParquetException(
                $"compression codec {codec} is not supported by parquetlens (supported: Uncompressed, Snappy, Gzip, Brotli, Lz4Raw)"),
        };
        if (expectedSize >= 0 && result.Length != expectedSize)
            throw new ParquetException($"{codec} page decompressed to {result.Length} bytes, header says {expectedSize}");
        return result;
    }

    private static byte[] Inflate(ReadOnlySpan<byte> data, Func<Stream, Stream> wrap)
    {
        using var input = new MemoryStream(data.ToArray());
        using var stream = wrap(input);
        using var output = new MemoryStream();
        try { stream.CopyTo(output); }
        catch (InvalidDataException ex) { throw new ParquetException($"corrupt compressed page: {ex.Message}"); }
        return output.ToArray();
    }

    /// <summary>Raw Snappy block format (not the framed .sz format).</summary>
    public static byte[] SnappyDecompress(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        int expected = checked((int)ReadUVarint(data, ref pos));
        var output = new List<byte>(Math.Min(expected, 1 << 20));
        while (pos < data.Length)
        {
            byte tag = data[pos++];
            switch (tag & 0x03)
            {
                case 0: // literal
                {
                    int len = tag >> 2;
                    if (len >= 60)
                    {
                        int extra = len - 59;
                        if (pos + extra > data.Length) throw new ParquetException("truncated snappy literal length", pos);
                        len = 0;
                        for (int i = 0; i < extra; i++) len |= data[pos++] << (8 * i);
                    }
                    len += 1;
                    if (pos + len > data.Length) throw new ParquetException("snappy literal overruns input", pos);
                    output.AddRange(data.Slice(pos, len).ToArray());
                    pos += len;
                    break;
                }
                case 1:
                {
                    if (pos >= data.Length) throw new ParquetException("truncated snappy copy", pos);
                    int len = 4 + ((tag >> 2) & 0x7);
                    int offset = ((tag & 0xE0) << 3) | data[pos++];
                    CopyFromOutput(output, offset, len, pos);
                    break;
                }
                case 2:
                {
                    if (pos + 2 > data.Length) throw new ParquetException("truncated snappy copy", pos);
                    int len = 1 + (tag >> 2);
                    int offset = data[pos] | (data[pos + 1] << 8);
                    pos += 2;
                    CopyFromOutput(output, offset, len, pos);
                    break;
                }
                default:
                {
                    if (pos + 4 > data.Length) throw new ParquetException("truncated snappy copy", pos);
                    int len = 1 + (tag >> 2);
                    int offset = BitConverter.ToInt32(data[pos..]);
                    pos += 4;
                    CopyFromOutput(output, offset, len, pos);
                    break;
                }
            }
        }
        if (output.Count != expected)
            throw new ParquetException($"snappy stream produced {output.Count} bytes, header says {expected}");
        return [.. output];
    }

    private static void CopyFromOutput(List<byte> output, int offset, int length, int at)
    {
        if (offset <= 0 || offset > output.Count)
            throw new ParquetException($"snappy copy offset {offset} outside {output.Count} decoded bytes", at);
        for (int i = 0; i < length; i++) output.Add(output[^offset]);
    }

    /// <summary>Raw LZ4 block format (the LZ4_RAW codec).</summary>
    public static byte[] Lz4BlockDecompress(ReadOnlySpan<byte> data, int expectedSize)
    {
        var output = new List<byte>(Math.Max(0, Math.Min(expectedSize, 1 << 20)));
        int pos = 0;
        while (pos < data.Length)
        {
            byte token = data[pos++];
            int literalLength = token >> 4;
            if (literalLength == 15)
            {
                byte b;
                do
                {
                    if (pos >= data.Length) throw new ParquetException("truncated LZ4 literal length", pos);
                    b = data[pos++];
                    literalLength += b;
                } while (b == 255);
            }
            if (pos + literalLength > data.Length) throw new ParquetException("LZ4 literals overrun input", pos);
            output.AddRange(data.Slice(pos, literalLength).ToArray());
            pos += literalLength;
            if (pos >= data.Length) break; // last sequence is literals only
            if (pos + 2 > data.Length) throw new ParquetException("truncated LZ4 match offset", pos);
            int offset = data[pos] | (data[pos + 1] << 8);
            pos += 2;
            int matchLength = token & 0x0F;
            if (matchLength == 15)
            {
                byte b;
                do
                {
                    if (pos >= data.Length) throw new ParquetException("truncated LZ4 match length", pos);
                    b = data[pos++];
                    matchLength += b;
                } while (b == 255);
            }
            matchLength += 4;
            if (offset <= 0 || offset > output.Count)
                throw new ParquetException($"LZ4 match offset {offset} outside {output.Count} decoded bytes", pos);
            for (int i = 0; i < matchLength; i++) output.Add(output[^offset]);
        }
        return [.. output];
    }

    /// <summary>LSB-first bit reader used by bit-packed runs.</summary>
    public ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _bitPos;
        public int Read(int bitWidth) => (int)ReadLong(bitWidth);
        public long ReadLong(int bitWidth)
        {
            long value = 0;
            for (int i = 0; i < bitWidth; i++)
            {
                int byteIndex = _bitPos / 8;
                if (byteIndex >= _data.Length) throw new ParquetException("bit-packed data overruns buffer", byteIndex);
                value |= (long)((_data[byteIndex] >> (_bitPos % 8)) & 1) << i;
                _bitPos++;
            }
            return value;
        }
    }
}
