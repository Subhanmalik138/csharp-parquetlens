using System.Text;

namespace ParquetLens.Core;

/// <summary>Parse failure carrying the byte offset where decoding broke.</summary>
public sealed class ParquetException(string message, long offset = -1) : Exception(message)
{
    public long Offset { get; } = offset;
    public override string Message => Offset >= 0 ? $"{base.Message} (at byte {Offset})" : base.Message;
}

// Generic Thrift Compact Protocol value model. Parquet metadata (footer,
// page headers) is Thrift Compact, so decoding it generically first and
// mapping fields afterwards keeps unknown/future fields harmless: they are
// parsed, then ignored by the typed layer instead of breaking the read.
public abstract record TVal;
public sealed record TStruct(SortedDictionary<short, TVal> Fields) : TVal
{
    public TVal? Get(short id) => Fields.TryGetValue(id, out var v) ? v : null;
    public long? GetLong(short id) => Get(id) switch
    {
        TLong l => l.Value,
        TSmallInt i => i.Value,
        _ => null,
    };
    public bool? GetBool(short id) => Get(id) is TBool b ? b.Value : null;
    public double? GetDouble(short id) => Get(id) is TDouble d ? d.Value : null;
    public byte[]? GetBytes(short id) => Get(id) is TBinary b ? b.Value : null;
    public string? GetString(short id) => GetBytes(id) is { } b ? Encoding.UTF8.GetString(b) : null;
    public TStruct? GetStruct(short id) => Get(id) as TStruct;
    public List<TVal> GetList(short id) => Get(id) is TList l ? l.Items : [];
}
public sealed record TList(List<TVal> Items, byte ElemType) : TVal;
public sealed record TMap(List<(TVal Key, TVal Value)> Entries, byte KeyType, byte ValueType) : TVal;
public sealed record TBinary(byte[] Value) : TVal;
public sealed record TLong(long Value) : TVal;
/// <summary>Byte/i16/i32 field: Thrift readers skip fields whose compact type
/// does not match the .thrift declaration, so width must be preserved.</summary>
public sealed record TSmallInt(long Value, byte CompactType) : TVal;
public sealed record TDouble(double Value) : TVal;
public sealed record TBool(bool Value) : TVal;

/// <summary>Thrift Compact type ids (from the Thrift spec, not Parquet's).</summary>
public static class TType
{
    public const byte Stop = 0, True = 1, False = 2, Byte = 3, I16 = 4, I32 = 5,
        I64 = 6, Double = 7, Binary = 8, List = 9, Set = 10, Map = 11, Struct = 12;
}

public sealed class ThriftReader(byte[] data, int start = 0, int length = -1)
{
    private readonly int _end = length < 0 ? data.Length : start + length;
    public int Pos { get; private set; } = start;
    public int Remaining => _end - Pos;
    private const int MaxDepth = 64;
    private const int MaxElements = 10_000_000;

    private byte ReadByte()
    {
        if (Pos >= _end) throw new ParquetException("unexpected end of thrift data", Pos);
        return data[Pos++];
    }

    public ulong ReadVarint()
    {
        ulong result = 0;
        for (int shift = 0; ; shift += 7)
        {
            if (shift >= 70) throw new ParquetException("varint too long", Pos);
            byte b = ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }
    }

    public long ReadZigzag() { ulong v = ReadVarint(); return (long)(v >> 1) ^ -(long)(v & 1); }

    public TStruct ReadStruct() => ReadStruct(0);

    private TStruct ReadStruct(int depth)
    {
        if (depth > MaxDepth) throw new ParquetException("thrift nesting too deep", Pos);
        var fields = new SortedDictionary<short, TVal>();
        short lastId = 0;
        while (true)
        {
            int at = Pos;
            byte header = ReadByte();
            if (header == TType.Stop) break;
            byte type = (byte)(header & 0x0F);
            int delta = header >> 4;
            short id = delta == 0 ? checked((short)ReadZigzag()) : (short)(lastId + delta);
            lastId = id;
            fields[id] = type switch
            {
                TType.True => new TBool(true),
                TType.False => new TBool(false),
                _ => ReadValue(type, depth, at),
            };
        }
        return new TStruct(fields);
    }

    private TVal ReadValue(byte type, int depth, int at) => type switch
    {
        TType.Byte => new TLong((sbyte)ReadByte()),
        TType.I16 or TType.I32 or TType.I64 => new TLong(ReadZigzag()),
        TType.Double => ReadDouble(),
        TType.Binary => new TBinary(ReadBinary()),
        TType.List or TType.Set => ReadList(depth),
        TType.Map => ReadMap(depth),
        TType.Struct => ReadStruct(depth + 1),
        TType.True => new TBool(true),
        TType.False => new TBool(false),
        _ => throw new ParquetException($"unknown thrift compact type {type}", at),
    };

    private TDouble ReadDouble()
    {
        if (Remaining < 8) throw new ParquetException("truncated thrift double", Pos);
        double v = BitConverter.Int64BitsToDouble(BitConverter.ToInt64(data, Pos));
        Pos += 8;
        return new TDouble(v);
    }

    private byte[] ReadBinary()
    {
        ulong len = ReadVarint();
        if (len > (ulong)Remaining) throw new ParquetException($"binary field of {len} bytes overruns buffer", Pos);
        var bytes = data.AsSpan(Pos, (int)len).ToArray();
        Pos += (int)len;
        return bytes;
    }

    private TList ReadList(int depth)
    {
        byte header = ReadByte();
        byte elemType = (byte)(header & 0x0F);
        int size = header >> 4;
        if (size == 15) size = checked((int)ReadVarint());
        if (size < 0 || size > MaxElements) throw new ParquetException($"implausible list size {size}", Pos);
        var items = new List<TVal>(Math.Min(size, 1024));
        for (int i = 0; i < size; i++)
            items.Add(elemType switch
            {
                TType.True or TType.False => new TBool(ReadByte() == TType.True),
                _ => ReadValue(elemType, depth + 1, Pos),
            });
        return new TList(items, elemType);
    }

    private TMap ReadMap(int depth)
    {
        int size = checked((int)ReadVarint());
        if (size < 0 || size > MaxElements) throw new ParquetException($"implausible map size {size}", Pos);
        if (size == 0) return new TMap([], 0, 0);
        byte kv = ReadByte();
        byte keyType = (byte)(kv >> 4), valueType = (byte)(kv & 0x0F);
        var entries = new List<(TVal, TVal)>(Math.Min(size, 1024));
        for (int i = 0; i < size; i++)
            entries.Add((ReadValue(keyType, depth + 1, Pos), ReadValue(valueType, depth + 1, Pos)));
        return new TMap(entries, keyType, valueType);
    }
}

public sealed class ThriftWriter
{
    private readonly List<byte> _buf = [];
    public byte[] ToArray() => [.. _buf];
    public int Length => _buf.Count;

    public void WriteVarint(ulong v)
    {
        while (v >= 0x80) { _buf.Add((byte)(v | 0x80)); v >>= 7; }
        _buf.Add((byte)v);
    }

    public void WriteZigzag(long v) => WriteVarint((ulong)((v << 1) ^ (v >> 63)));

    public void WriteStruct(TStruct s)
    {
        short lastId = 0;
        foreach (var (id, value) in s.Fields)
        {
            byte type = value switch
            {
                TBool b => b.Value ? TType.True : TType.False,
                TSmallInt i => i.CompactType,
                TLong => TType.I64,
                TDouble => TType.Double,
                TBinary => TType.Binary,
                TList => TType.List,
                TMap => TType.Map,
                TStruct => TType.Struct,
                _ => throw new ArgumentException($"cannot encode {value.GetType().Name}"),
            };
            int delta = id - lastId;
            if (delta is >= 1 and <= 15) _buf.Add((byte)((delta << 4) | type));
            else { _buf.Add(type); WriteZigzag(id); }
            lastId = id;
            if (value is not TBool) WriteValue(value);
        }
        _buf.Add(TType.Stop);
    }

    private void WriteValue(TVal value)
    {
        switch (value)
        {
            case TLong l: WriteZigzag(l.Value); break;
            case TSmallInt i when i.CompactType == TType.Byte: _buf.Add((byte)(sbyte)i.Value); break;
            case TSmallInt i: WriteZigzag(i.Value); break;
            case TDouble d: _buf.AddRange(BitConverter.GetBytes(BitConverter.DoubleToInt64Bits(d.Value))); break;
            case TBinary b: WriteVarint((ulong)b.Value.Length); _buf.AddRange(b.Value); break;
            case TBool b: _buf.Add(b.Value ? TType.True : TType.False); break;
            case TStruct s: WriteStruct(s); break;
            case TList list:
                if (list.Items.Count < 15) _buf.Add((byte)((list.Items.Count << 4) | list.ElemType));
                else { _buf.Add((byte)(0xF0 | list.ElemType)); WriteVarint((ulong)list.Items.Count); }
                foreach (var item in list.Items) WriteValue(item);
                break;
            case TMap map:
                WriteVarint((ulong)map.Entries.Count);
                if (map.Entries.Count > 0)
                {
                    _buf.Add((byte)((map.KeyType << 4) | map.ValueType));
                    foreach (var (k, v) in map.Entries) { WriteValue(k); WriteValue(v); }
                }
                break;
        }
    }
}

/// <summary>Small builders so metadata construction reads like the .thrift file.</summary>
public static class T
{
    public static TStruct Struct(params (short Id, TVal? Value)[] fields)
    {
        var map = new SortedDictionary<short, TVal>();
        foreach (var (id, value) in fields) if (value is not null) map[id] = value;
        return new TStruct(map);
    }
    public static TLong Long(long v) => new(v);
    public static TSmallInt I32(long v) => new(v, TType.I32);
    public static TSmallInt I16(long v) => new(v, TType.I16);
    public static TSmallInt Byte(long v) => new(v, TType.Byte);
    public static TBool Bool(bool v) => new(v);
    public static TBinary Bin(byte[] v) => new(v);
    public static TBinary Str(string v) => new(Encoding.UTF8.GetBytes(v));
    public static TList List(byte elemType, IEnumerable<TVal> items) => new([.. items], elemType);
    public static TList Longs(IEnumerable<long> values) => List(TType.I64, values.Select(v => (TVal)new TLong(v)));
    public static TList Ints(IEnumerable<long> values) => List(TType.I32, values.Select(v => (TVal)new TSmallInt(v, TType.I32)));
    public static TList Strings(IEnumerable<string> values) => List(TType.Binary, values.Select(v => (TVal)Str(v)));
    public static TList Structs(IEnumerable<TStruct> values) => List(TType.Struct, values.Cast<TVal>());
}
