using ParquetLens.Core;

namespace ParquetLens.Tests;

public class ThriftTests
{
    private static TStruct RoundTrip(TStruct value)
    {
        var writer = new ThriftWriter();
        writer.WriteStruct(value);
        return new ThriftReader(writer.ToArray()).ReadStruct();
    }

    [Fact]
    public void RoundTripsAllFieldKinds()
    {
        var original = T.Struct(
            (1, T.I32(-42)),
            (2, T.Long(9_000_000_000L)),
            (3, T.Str("héllo")),
            (4, T.Bool(true)),
            (5, T.Bool(false)),
            (6, T.Ints([1, 2, 3])),
            (7, T.Struct((1, T.Str("nested")))),
            (9, T.Byte(8)));
        var decoded = RoundTrip(original);
        Assert.Equal(-42, decoded.GetLong(1));
        Assert.Equal(9_000_000_000L, decoded.GetLong(2));
        Assert.Equal("héllo", decoded.GetString(3));
        Assert.True(decoded.GetBool(4));
        Assert.False(decoded.GetBool(5));
        Assert.Equal(3, decoded.GetList(6).Count);
        Assert.Equal("nested", decoded.GetStruct(7)!.GetString(1));
        Assert.Equal(8, decoded.GetLong(9));
    }

    [Fact]
    public void LargeFieldIdGapUsesLongForm()
    {
        var decoded = RoundTrip(T.Struct((1, T.I32(1)), (40, T.I32(2))));
        Assert.Equal(2, decoded.GetLong(40));
    }

    [Fact]
    public void ListLongerThan14UsesExtendedHeader()
    {
        var decoded = RoundTrip(T.Struct((1, T.Ints(Enumerable.Range(0, 40).Select(i => (long)i)))));
        Assert.Equal(40, decoded.GetList(1).Count);
    }

    [Fact]
    public void UnknownFieldsArePreservedNotFatal()
    {
        var decoded = RoundTrip(T.Struct((1, T.I32(1)), (99, T.Str("future field"))));
        Assert.Equal("future field", decoded.GetString(99));
    }

    [Fact]
    public void TruncatedStructThrowsWithOffset()
    {
        var writer = new ThriftWriter();
        writer.WriteStruct(T.Struct((1, T.Str("a longer string value"))));
        byte[] bytes = writer.ToArray()[..5];
        var ex = Assert.Throws<ParquetException>(() => new ThriftReader(bytes).ReadStruct());
        Assert.True(ex.Offset >= 0);
    }

    [Fact]
    public void I32FieldKeepsI32CompactTypeOnTheWire()
    {
        var writer = new ThriftWriter();
        writer.WriteStruct(T.Struct((1, T.I32(7))));
        byte[] bytes = writer.ToArray();
        Assert.Equal(TType.I32, bytes[0] & 0x0F); // readers skip mismatched types
    }
}

public class DecoderTests
{
    [Fact]
    public void RleRunDecodes()
    {
        // header: run of 5 (5<<1), value byte 3, bit width 2
        var values = Decoders.RleHybridDecode([(byte)(5 << 1), 3], 2, 5, out _);
        Assert.Equal([3, 3, 3, 3, 3], values);
    }

    [Fact]
    public void BitPackedGroupDecodesLsbFirst()
    {
        // one group of 8 values at width 1: bits 10110010 -> LSB first
        var values = Decoders.RleHybridDecode([0x03, 0b0100_1101], 1, 8, out _);
        Assert.Equal([1, 0, 1, 1, 0, 0, 1, 0], values);
    }

    [Fact]
    public void RleEncodeDecodeRoundTrips()
    {
        foreach (int bitWidth in new[] { 1, 2, 5, 9 })
        {
            var rng = new Random(7);
            int max = 1 << bitWidth;
            // Mix long runs (RLE) with noise (bit-packed), incl. run boundaries
            // that are not multiples of eight.
            var values = new List<int>();
            values.AddRange(Enumerable.Repeat(1 % max, 96));
            values.Add(0);
            values.AddRange(Enumerable.Range(0, 37).Select(_ => rng.Next(max)));
            values.AddRange(Enumerable.Repeat(max - 1, 8));
            values.AddRange(Enumerable.Range(0, 3).Select(_ => rng.Next(max)));
            byte[] encoded = ParquetWriter.RleHybridEncode([.. values], bitWidth);
            var decoded = Decoders.RleHybridDecode(encoded, bitWidth, values.Count, out _);
            Assert.Equal(values, decoded);
        }
    }

    [Fact]
    public void RleRunOverrunningCountThrows()
    {
        Assert.Throws<ParquetException>(() =>
            Decoders.RleHybridDecode([(byte)(100 << 1), 1], 1, 10, out _));
    }

    [Fact]
    public void PlainDecodesEveryPhysicalType()
    {
        Assert.Equal([true, false, true],
            Decoders.PlainDecode([0b101], PhysicalType.Boolean, 0, 3, out _).Select(v => v.AsBool));
        Assert.Equal([-5L, 70000L],
            Decoders.PlainDecode(BitConverter.GetBytes(-5).Concat(BitConverter.GetBytes(70000)).ToArray(),
                PhysicalType.Int32, 0, 2, out _).Select(v => v.AsLong));
        var bytes = Decoders.PlainDecode(
            BitConverter.GetBytes(3).Concat("abc"u8.ToArray()).ToArray(),
            PhysicalType.ByteArray, 0, 1, out _);
        Assert.Equal("abc", System.Text.Encoding.UTF8.GetString(bytes[0].AsBytes));
    }

    [Fact]
    public void DeltaBinaryPackedDecodesHandBuiltStream()
    {
        // values 10,12,15,15,20: block 8, one miniblock, first=10,
        // min delta 0, width 3, deltas 2,3,0,5 packed LSB-first
        var packed = new byte[3];
        int[] deltas = [2, 3, 0, 5, 0, 0, 0, 0];
        for (int i = 0; i < deltas.Length; i++)
            for (int b = 0; b < 3; b++)
                if (((deltas[i] >> b) & 1) == 1)
                {
                    int bit = i * 3 + b;
                    packed[bit / 8] |= (byte)(1 << (bit % 8));
                }
        byte[] stream = [8, 1, 5, 20, 0, 3, .. packed]; // zigzag(10)=20, zigzag(0)=0
        var values = Decoders.DeltaBinaryPackedDecode(stream, 5, out _);
        Assert.Equal([10L, 12, 15, 15, 20], values);
    }

    [Fact]
    public void SnappyLiteralAndCopyDecode()
    {
        // "abc" literal, then copy offset 3 length 6 -> "abcabcabc"
        byte[] stream = [9, (byte)((3 - 1) << 2), (byte)'a', (byte)'b', (byte)'c',
            (byte)(((6 - 1) << 2) | 2), 3, 0];
        Assert.Equal("abcabcabc", System.Text.Encoding.UTF8.GetString(Decoders.SnappyDecompress(stream)));
    }

    [Fact]
    public void SnappyBadOffsetThrows()
    {
        byte[] stream = [9, (byte)(((6 - 1) << 2) | 2), 3, 0];
        Assert.Throws<ParquetException>(() => Decoders.SnappyDecompress(stream));
    }

    [Fact]
    public void Lz4BlockLiteralAndMatchDecode()
    {
        // token: 4 literals, match length code 4 (+4 = 8), offset 4
        byte[] stream = [0x44, (byte)'a', (byte)'b', (byte)'c', (byte)'d', 4, 0];
        Assert.Equal("abcdabcdabcd",
            System.Text.Encoding.UTF8.GetString(Decoders.Lz4BlockDecompress(stream, 12)));
    }

    [Fact]
    public void ByteStreamSplitReassemblesDoubles()
    {
        double[] original = [1.5, -2.25, 100.0];
        var split = new byte[24];
        for (int i = 0; i < 3; i++)
        {
            byte[] raw = BitConverter.GetBytes(original[i]);
            for (int b = 0; b < 8; b++) split[b * 3 + i] = raw[b];
        }
        var values = Decoders.ByteStreamSplitDecode(split, PhysicalType.Double, 0, 3, out _);
        Assert.Equal(original, values.Select(v => (double)v.Raw));
    }

    [Fact]
    public void BitPackedMsbLevelsDecode()
    {
        // width 2, values 0,1,2,3 packed MSB-first = 00 01 10 11
        var values = Decoders.BitPackedMsbDecode([0b0001_1011], 2, 4, out _);
        Assert.Equal([0, 1, 2, 3], values);
    }

    [Fact]
    public void UnsupportedCodecNamesItself()
    {
        var ex = Assert.Throws<ParquetException>(() =>
            Decoders.Decompress(Codec.Zstd, [1, 2, 3], 3));
        Assert.Contains("Zstd", ex.Message);
    }
}
