using System.Globalization;
using System.Numerics;
using System.Text;

namespace ParquetLens.Core;

/// <summary>One decoded physical value. Raw is bool, long, float, double or
/// byte[] (BYTE_ARRAY / FIXED_LEN_BYTE_ARRAY / INT96). Nulls never become a
/// PValue; columns carry null as a null reference.</summary>
public sealed record PValue(PhysicalType Type, object Raw)
{
    public static PValue OfBool(bool v) => new(PhysicalType.Boolean, v);
    public static PValue OfInt32(int v) => new(PhysicalType.Int32, (long)v);
    public static PValue OfInt64(long v) => new(PhysicalType.Int64, v);
    public static PValue OfFloat(float v) => new(PhysicalType.Float, v);
    public static PValue OfDouble(double v) => new(PhysicalType.Double, v);
    public static PValue OfBytes(byte[] v) => new(PhysicalType.ByteArray, v);
    public static PValue OfFixed(byte[] v) => new(PhysicalType.FixedLenByteArray, v);

    public bool AsBool => (bool)Raw;
    public long AsLong => (long)Raw;
    public byte[] AsBytes => (byte[])Raw;

    /// <summary>Statistics store values in PLAIN form without a length prefix
    /// for BYTE_ARRAY; this is that raw form, both directions.</summary>
    public byte[] ToPlainBytes() => Type switch
    {
        PhysicalType.Boolean => [(byte)(AsBool ? 1 : 0)],
        PhysicalType.Int32 => BitConverter.GetBytes((int)AsLong),
        PhysicalType.Int64 => BitConverter.GetBytes(AsLong),
        PhysicalType.Float => BitConverter.GetBytes((float)Raw),
        PhysicalType.Double => BitConverter.GetBytes((double)Raw),
        _ => AsBytes,
    };

    public static PValue FromPlainBytes(PhysicalType type, ReadOnlySpan<byte> bytes) => type switch
    {
        PhysicalType.Boolean => OfBool(bytes.Length > 0 && bytes[0] != 0),
        PhysicalType.Int32 => OfInt32(BitConverter.ToInt32(bytes)),
        PhysicalType.Int64 => OfInt64(BitConverter.ToInt64(bytes)),
        PhysicalType.Float => OfFloat(BitConverter.ToSingle(bytes)),
        PhysicalType.Double => OfDouble(BitConverter.ToDouble(bytes)),
        PhysicalType.Int96 => new PValue(type, bytes.ToArray()),
        PhysicalType.FixedLenByteArray => OfFixed(bytes.ToArray()),
        _ => OfBytes(bytes.ToArray()),
    };

    /// <summary>Parquet's defined sort order for the physical type, honouring
    /// unsigned-integer and decimal logical types. Used to audit min/max stats.</summary>
    public int CompareTo(PValue other, LogicalAnnotation? logical)
    {
        if (logical?.Kind == "INTEGER" && logical.IsSigned == false)
        {
            ulong a = (ulong)AsLong, b = (ulong)other.AsLong;
            return a.CompareTo(b);
        }
        return Type switch
        {
            PhysicalType.Boolean => AsBool.CompareTo(other.AsBool),
            PhysicalType.Int32 or PhysicalType.Int64 => AsLong.CompareTo(other.AsLong),
            PhysicalType.Float => CompareFloat((float)Raw, (float)other.Raw),
            PhysicalType.Double => CompareFloat((double)Raw, (double)other.Raw),
            PhysicalType.Int96 => Int96ToDateTime(AsBytes).CompareTo(Int96ToDateTime(other.AsBytes)),
            _ => CompareBytes(AsBytes, other.AsBytes),
        };
    }

    // Parquet orders -0.0 < 0.0 and NaN above everything; double.CompareTo
    // already puts NaN below, so special-case it.
    private static int CompareFloat(double a, double b)
    {
        if (double.IsNaN(a)) return double.IsNaN(b) ? 0 : 1;
        if (double.IsNaN(b)) return -1;
        if (a == b) return (BitConverter.DoubleToInt64Bits(a) < 0).CompareTo(BitConverter.DoubleToInt64Bits(b) < 0) * -1;
        return a.CompareTo(b);
    }

    public static int CompareBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        return a.Length.CompareTo(b.Length);
    }

    public static DateTime Int96ToDateTime(byte[] bytes)
    {
        // 8 bytes nanoseconds within the day, then Julian day (little-endian).
        ulong nanos = BitConverter.ToUInt64(bytes, 0);
        uint julianDay = BitConverter.ToUInt32(bytes, 8);
        var day = DateTime.UnixEpoch.AddDays((double)julianDay - 2440588); // Julian day of 1970-01-01
        return day.AddTicks((long)(nanos / 100));
    }

    public string Format(LogicalAnnotation? logical)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (logical?.Kind)
        {
            case "STRING" or "ENUM" or "JSON":
                return Encoding.UTF8.GetString(AsBytes);
            case "DECIMAL":
                return FormatDecimal(logical.Scale ?? 0);
            case "DATE":
                return DateTime.UnixEpoch.AddDays(AsLong).ToString("yyyy-MM-dd", inv);
            case "TIMESTAMP":
                return FormatTimestamp(logical);
            case "TIME":
                return FormatTime(logical);
            case "INTEGER" when logical.IsSigned == false:
                return ((ulong)AsLong).ToString(inv);
            case "UUID" when AsBytes.Length == 16:
                return Convert.ToHexString(AsBytes).ToLowerInvariant() is var h
                    ? $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}" : "";
            case "FLOAT16" when AsBytes.Length == 2:
                return ((float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(AsBytes))).ToString("R", inv);
        }
        return Type switch
        {
            PhysicalType.Boolean => AsBool ? "true" : "false",
            PhysicalType.Int32 or PhysicalType.Int64 => AsLong.ToString(inv),
            PhysicalType.Float => ((float)Raw).ToString("R", inv),
            PhysicalType.Double => ((double)Raw).ToString("R", inv),
            PhysicalType.Int96 => Int96ToDateTime(AsBytes).ToString("yyyy-MM-ddTHH:mm:ss.fffffff", inv),
            _ => FormatBytes(AsBytes),
        };
    }

    private string FormatDecimal(int scale)
    {
        BigInteger unscaled = Type switch
        {
            PhysicalType.Int32 or PhysicalType.Int64 => AsLong,
            _ => new BigInteger(AsBytes, isUnsigned: false, isBigEndian: true),
        };
        string sign = unscaled.Sign < 0 ? "-" : "";
        string digits = BigInteger.Abs(unscaled).ToString(CultureInfo.InvariantCulture);
        if (scale <= 0) return sign + digits + new string('0', -scale);
        digits = digits.PadLeft(scale + 1, '0');
        return $"{sign}{digits[..^scale]}.{digits[^scale..]}";
    }

    private DateTime TimestampToDateTime(string? unit) => unit switch
    {
        "MILLIS" => DateTime.UnixEpoch.AddMilliseconds(AsLong),
        "MICROS" => DateTime.UnixEpoch.AddTicks(AsLong * 10),
        "NANOS" => DateTime.UnixEpoch.AddTicks(AsLong / 100),
        _ => DateTime.UnixEpoch.AddMilliseconds(AsLong),
    };

    private string FormatTimestamp(LogicalAnnotation logical)
    {
        var dt = TimestampToDateTime(logical.TimeUnit);
        string body = logical.TimeUnit switch
        {
            "MILLIS" => dt.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture),
            _ => dt.ToString("yyyy-MM-ddTHH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        };
        return logical.AdjustedToUtc == true ? body + "Z" : body;
    }

    private string FormatTime(LogicalAnnotation logical)
    {
        long totalMicros = logical.TimeUnit switch
        {
            "MILLIS" => AsLong * 1000,
            "NANOS" => AsLong / 1000,
            _ => AsLong,
        };
        var ts = TimeSpan.FromTicks(totalMicros * 10);
        return ts.ToString(@"hh\:mm\:ss\.ffffff", CultureInfo.InvariantCulture).TrimEnd('0').TrimEnd('.');
    }

    public static string FormatBytes(byte[] bytes)
    {
        const int preview = 24;
        string hex = Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, preview))).ToLowerInvariant();
        return bytes.Length <= preview ? $"0x{hex}" : $"0x{hex}... ({bytes.Length} bytes)";
    }

    /// <summary>JSON-friendly rendering: numbers stay numbers where the
    /// logical type allows, everything else is the formatted string.</summary>
    public object? ToJsonValue(LogicalAnnotation? logical)
    {
        if (logical is null || logical.Kind == "INTEGER" && logical.IsSigned != false)
        {
            return Type switch
            {
                PhysicalType.Boolean => AsBool,
                PhysicalType.Int32 or PhysicalType.Int64 => AsLong,
                PhysicalType.Float => (double)(float)Raw,
                PhysicalType.Double => (double)Raw,
                _ => Format(logical),
            };
        }
        return Format(logical);
    }
}
