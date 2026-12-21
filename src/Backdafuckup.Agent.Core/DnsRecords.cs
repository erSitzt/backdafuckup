using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace Backdafuckup.Agent.Core;

/// <summary>
/// One value of a dnsNode's <c>dnsRecord</c> attribute ([MS-DNSP] 2.3.2.2): a 24-byte header (data length, type,
/// version, rank, flags, serial, TTL big-endian, reserved, timestamp in hours since 1601 or 0 for static) and the data.
/// </summary>
public sealed class DnsRecordValue
{
    /// <summary>The tombstone record a DNS server leaves when it deletes a name's last record (data: the deletion time).</summary>
    public const ushort TombstoneType = 0;

    public const ushort SoaType = 6;

    private const int HeaderLength = 24;
    private static readonly DateTime Epoch = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public ushort Type { get; set; }

    public byte Version { get; set; } = 5;

    public byte Rank { get; set; } = 0xF0;

    public ushort Flags { get; set; }

    /// <summary>The zone's serial when the record was written.</summary>
    public uint Serial { get; set; }

    public uint Ttl { get; set; }

    /// <summary>Hours since 1601-01-01 UTC of the last registration; 0: a static record (never scavenged).</summary>
    public uint Timestamp { get; set; }

    public byte[] Data { get; set; } = new byte[0];

    public bool Static => Timestamp == 0;

    public DateTime? TimestampUtc => Static ? (DateTime?)null : Epoch.AddHours(Timestamp);

    /// <summary>
    /// The type and data: the same record whatever its TTL, timestamp or serial. A zone has one SOA record, so its key is
    /// the type alone. Names in the data compare without case, as DNS does (<c>PC01.corp.example</c> is
    /// <c>pc01.corp.example</c>).
    /// </summary>
    public string Key => Type == SoaType ? "6" : Type.ToString(CultureInfo.InvariantCulture) + ":" + DnsText.Hex(KeyData());

    /// <summary>The data with the ASCII letters of its names in lower case (from where the first name starts).</summary>
    private byte[] KeyData()
    {
        var start = NameOffset(Type);
        if (start < 0 || start >= Data.Length)
        {
            return Data;
        }

        var data = (byte[])Data.Clone();
        for (var i = start; i < data.Length; i++)
        {
            if (data[i] >= (byte)'A' && data[i] <= (byte)'Z')
            {
                data[i] = (byte)(data[i] + 32);
            }
        }

        return data;
    }

    /// <summary>Where the names start in a record's data, -1 for a type without names.</summary>
    private static int NameOffset(ushort type) => type switch
    {
        2 or 3 or 4 or 5 or 7 or 8 or 9 or 12 or 14 or 17 or 39 => 0, // NS, MD, MF, CNAME, MB, MG, MR, PTR, MINFO, RP, DNAME
        15 or 18 or 21 => 2, // MX, AFSDB, RT: a 16-bit preference first
        33 => 6, // SRV: priority, weight and port first
        _ => -1,
    };

    /// <summary>An SOA record's serial (the first field of its data).</summary>
    public uint? SoaSerial => Type == SoaType && Data.Length >= 4 ? (uint)((Data[0] << 24) | (Data[1] << 16) | (Data[2] << 8) | Data[3]) : (uint?)null;

    public string TypeName => DnsText.TypeName(Type);

    public string DataText => DnsText.Data(Type, Data);

    /// <summary>The hours since 1601 of <paramref name="utc"/>, as a dynamic record's timestamp.</summary>
    public static uint Hours(DateTime utc) => (uint)Math.Floor((utc.ToUniversalTime() - Epoch).TotalHours);

    /// <summary>Reads a value; throws <see cref="FormatException"/> naming what is wrong.</summary>
    public static DnsRecordValue Parse(byte[] value)
    {
        if (value.Length < HeaderLength)
        {
            throw new FormatException($"A dnsRecord value of {value.Length} bytes is shorter than its 24-byte header.");
        }

        var length = value[0] | (value[1] << 8);
        if (HeaderLength + length > value.Length)
        {
            throw new FormatException($"A dnsRecord value says {length} bytes of data, but has {value.Length - HeaderLength}.");
        }

        var data = new byte[length];
        Array.Copy(value, HeaderLength, data, 0, length);
        return new DnsRecordValue
        {
            Type = (ushort)(value[2] | (value[3] << 8)),
            Version = value[4],
            Rank = value[5],
            Flags = (ushort)(value[6] | (value[7] << 8)),
            Serial = LittleEndian(value, 8),
            Ttl = (uint)((value[12] << 24) | (value[13] << 16) | (value[14] << 8) | value[15]),
            Timestamp = LittleEndian(value, 20),
            Data = data,
        };
    }

    /// <summary>Tries <see cref="Parse"/>; null for a value that is not a dnsRecord.</summary>
    public static DnsRecordValue? TryParse(object value)
    {
        try
        {
            return value is byte[] bytes ? Parse(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public byte[] ToBytes()
    {
        var value = new byte[HeaderLength + Data.Length];
        value[0] = (byte)Data.Length;
        value[1] = (byte)(Data.Length >> 8);
        value[2] = (byte)Type;
        value[3] = (byte)(Type >> 8);
        value[4] = Version;
        value[5] = Rank;
        value[6] = (byte)Flags;
        value[7] = (byte)(Flags >> 8);
        WriteLittleEndian(value, 8, Serial);
        value[12] = (byte)(Ttl >> 24);
        value[13] = (byte)(Ttl >> 16);
        value[14] = (byte)(Ttl >> 8);
        value[15] = (byte)Ttl;
        WriteLittleEndian(value, 20, Timestamp);
        Array.Copy(Data, 0, value, HeaderLength, Data.Length);
        return value;
    }

    /// <summary>A copy with another serial and timestamp; an SOA record's data gets the serial too.</summary>
    public DnsRecordValue With(uint serial, uint timestamp)
    {
        var data = (byte[])Data.Clone();
        if (Type == SoaType && data.Length >= 4)
        {
            data[0] = (byte)(serial >> 24);
            data[1] = (byte)(serial >> 16);
            data[2] = (byte)(serial >> 8);
            data[3] = (byte)serial;
        }

        return new DnsRecordValue { Type = Type, Version = Version, Rank = Rank, Flags = Flags, Serial = serial, Ttl = Ttl, Timestamp = timestamp, Data = data };
    }

    /// <summary>
    /// The same record with the same TTL, both static or both dynamic (a dynamic record's timestamp moves with every
    /// registration). SOA records are compared without their serial.
    /// </summary>
    public bool SameAs(DnsRecordValue other) =>
        Key == other.Key && Ttl == other.Ttl && Static == other.Static
        && (Type != SoaType || (Data.Length >= 4 && other.Data.Length >= 4 && Data.Skip(4).SequenceEqual(other.Data.Skip(4))));

    /// <summary>The record a DNS server writes when it deletes a name's last record: type 0, TTL 0, the deletion time.</summary>
    public static DnsRecordValue Tombstone(uint serial, DateTime utc) => new DnsRecordValue
    {
        Type = TombstoneType, Serial = serial, Data = BitConverter.GetBytes(utc.ToFileTimeUtc()),
    };

    /// <summary>e.g. <c>A 192.0.2.10 (TTL 3600, static)</c>.</summary>
    public string Describe() => $"{TypeName} {DataText} (TTL {Ttl.ToString(CultureInfo.InvariantCulture)}, {(Static ? "static" : "dynamic")})";

    internal static uint LittleEndian(byte[] value, int offset) =>
        (uint)(value[offset] | (value[offset + 1] << 8) | (value[offset + 2] << 16) | (value[offset + 3] << 24));

    internal static void WriteLittleEndian(byte[] value, int offset, uint number)
    {
        value[offset] = (byte)number;
        value[offset + 1] = (byte)(number >> 8);
        value[offset + 2] = (byte)(number >> 16);
        value[offset + 3] = (byte)(number >> 24);
    }
}

/// <summary>
/// One value of a dnsZone's <c>dnsProperty</c> attribute ([MS-DNSP] 2.3.2.1): data length, name length, flag, version and
/// id (4 bytes each, little-endian), then the data. DNS servers write a few more bytes after the data; a restore writes
/// the backed-up value unchanged, and only id and data are compared.
/// </summary>
public sealed class DnsPropertyValue
{
    private const int HeaderLength = 20;

    public uint Id { get; set; }

    public byte[] Data { get; set; } = new byte[0];

    /// <summary>The whole value as stored.</summary>
    public byte[] Raw { get; set; } = new byte[0];

    public string Name => DnsText.PropertyName(Id);

    public string Text => DnsText.Property(Id, Data);

    public static DnsPropertyValue Parse(byte[] value)
    {
        if (value.Length < HeaderLength)
        {
            throw new FormatException($"A dnsProperty value of {value.Length} bytes is shorter than its 20-byte header.");
        }

        var length = DnsRecordValue.LittleEndian(value, 0);
        if (HeaderLength + length > value.Length)
        {
            throw new FormatException($"A dnsProperty value says {length} bytes of data, but has {value.Length - HeaderLength}.");
        }

        var data = new byte[length];
        Array.Copy(value, HeaderLength, data, 0, (int)length);
        return new DnsPropertyValue { Id = DnsRecordValue.LittleEndian(value, 16), Data = data, Raw = value };
    }

    public static DnsPropertyValue? TryParse(object value)
    {
        try
        {
            return value is byte[] bytes ? Parse(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>A value as a DNS server writes it (with four bytes after the data).</summary>
    public static byte[] Build(uint id, byte[] data)
    {
        var value = new byte[HeaderLength + data.Length + 4];
        DnsRecordValue.WriteLittleEndian(value, 0, (uint)data.Length);
        DnsRecordValue.WriteLittleEndian(value, 12, 1);
        DnsRecordValue.WriteLittleEndian(value, 16, id);
        Array.Copy(data, 0, value, HeaderLength, data.Length);
        return value;
    }
}

/// <summary>DNS record types, record data and zone properties as text ([MS-DNSP] 2.2.2.1.1, 2.2.2.2.4, 2.3.2.1.1).</summary>
public static class DnsText
{
    private static readonly Dictionary<ushort, string> Types = new Dictionary<ushort, string>
    {
        [0] = "TOMBSTONE", [1] = "A", [2] = "NS", [3] = "MD", [4] = "MF", [5] = "CNAME", [6] = "SOA", [7] = "MB", [8] = "MG", [9] = "MR",
        [10] = "NULL", [11] = "WKS", [12] = "PTR", [13] = "HINFO", [14] = "MINFO", [15] = "MX", [16] = "TXT", [17] = "RP", [18] = "AFSDB",
        [19] = "X25", [20] = "ISDN", [21] = "RT", [24] = "SIG", [25] = "KEY", [28] = "AAAA", [29] = "LOC", [30] = "NXT", [33] = "SRV",
        [34] = "ATMA", [35] = "NAPTR", [39] = "DNAME", [43] = "DS", [46] = "RRSIG", [47] = "NSEC", [48] = "DNSKEY", [49] = "DHCID",
        [50] = "NSEC3", [51] = "NSEC3PARAM", [52] = "TLSA", [65281] = "WINS", [65282] = "WINSR",
    };

    private static readonly Dictionary<uint, string> Properties = new Dictionary<uint, string>
    {
        [0x01] = "Zone type",
        [0x02] = "Dynamic updates",
        [0x08] = "Secure time",
        [0x10] = "No-refresh interval",
        [0x11] = "Scavenging servers",
        [0x12] = "Can be scavenged after",
        [0x20] = "Refresh interval",
        [0x40] = "Aging",
        [0x80] = "Deleted from host",
        [0x81] = "Master servers",
        [0x82] = "Name servers added automatically",
        [0x83] = "DC promotion conversion",
        [0x90] = "Scavenging servers (addresses)",
        [0x91] = "Master servers (addresses)",
        [0x92] = "Name servers (addresses)",
        [0x100] = "Node flags",
    };

    public static string TypeName(ushort type) => Types.TryGetValue(type, out var name) ? name : "TYPE" + type.ToString(CultureInfo.InvariantCulture);

    public static string PropertyName(uint id) => Properties.TryGetValue(id, out var name) ? name : "Property 0x" + id.ToString("x", CultureInfo.InvariantCulture);

    public static string Hex(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
        {
            builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>The record data as text; data that does not fit its type is shown as hex.</summary>
    public static string Data(ushort type, byte[] data)
    {
        try
        {
            return Format(type, data) ?? "\\# " + data.Length.ToString(CultureInfo.InvariantCulture) + (data.Length > 0 ? " " + Hex(data) : string.Empty);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException || ex is ArgumentException || ex is FormatException)
        {
            return "\\# " + data.Length.ToString(CultureInfo.InvariantCulture) + " " + Hex(data);
        }
    }

    public static string Property(uint id, byte[] data)
    {
        switch (id)
        {
            case 0x01 when data.Length >= 4:
                return DnsRecordValue.LittleEndian(data, 0) switch
                {
                    0 => "cache",
                    1 => "primary",
                    2 => "secondary",
                    3 => "stub",
                    4 => "forwarder",
                    var other => other.ToString(CultureInfo.InvariantCulture),
                };
            case 0x02 when data.Length >= 1:
                return data[0] switch
                {
                    0 => "none",
                    1 => "nonsecure and secure",
                    2 => "secure only",
                    var other => other.ToString(CultureInfo.InvariantCulture),
                };
            case 0x10 when data.Length >= 4:
            case 0x20 when data.Length >= 4:
                var hours = DnsRecordValue.LittleEndian(data, 0);
                return hours % 24 == 0 ? $"{hours / 24} day(s)" : $"{hours} hour(s)";
            case 0x40 when data.Length >= 4:
                return DnsRecordValue.LittleEndian(data, 0) != 0 ? "on" : "off";
            case 0x12 when data.Length >= 4:
                var since = DnsRecordValue.LittleEndian(data, 0);
                return since == 0 ? "not set" : new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(since).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            case 0x08 when data.Length >= 8:
                // Seconds since 1601 (not a FILETIME).
                var seconds = BitConverter.ToUInt64(data, 0);
                return seconds == 0 ? "not set" : new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
            case 0x80:
                return Encoding.Unicode.GetString(data).TrimEnd('\0');
            case 0x11:
            case 0x81:
            case 0x82:
                return Ip4Array(data);
            default:
                return data.Length == 0 ? "(empty)" : Hex(data);
        }
    }

    /// <summary>A DNS_COUNT_NAME ([MS-DNSP] 2.2.2.2.2): length, label count, then length-prefixed labels and a zero byte.</summary>
    internal static string CountName(byte[] data, ref int offset)
    {
        var length = data[offset];
        var end = offset + 2 + length;
        var position = offset + 2;
        var labels = new List<string>();
        while (position < end && data[position] != 0)
        {
            var label = data[position];
            labels.Add(Encoding.UTF8.GetString(data, position + 1, label));
            position += 1 + label;
        }

        if (end > data.Length)
        {
            throw new FormatException("A DNS name runs past the record's data.");
        }

        offset = end;
        return labels.Count == 0 ? "." : string.Join(".", labels);
    }

    private static string? Format(ushort type, byte[] data)
    {
        var offset = 0;
        switch (type)
        {
            case 0:
                return data.Length >= 8 ? "deleted " + DateTime.FromFileTimeUtc(BitConverter.ToInt64(data, 0)).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture) : null;
            case 1:
                return data.Length == 4 ? new IPAddress(data).ToString() : null;
            case 28:
                return data.Length == 16 ? new IPAddress(data).ToString() : null;
            case 2:
            case 3:
            case 4:
            case 5:
            case 7:
            case 8:
            case 9:
            case 12:
            case 39:
                return CountName(data, ref offset);
            case 15:
            case 18:
            case 21:
            {
                offset = 2;
                var name = CountName(data, ref offset);
                return BigEndian16(data, 0).ToString(CultureInfo.InvariantCulture) + " " + name;
            }

            case 33:
            {
                offset = 6;
                var target = CountName(data, ref offset);
                return string.Join(" ", BigEndian16(data, 0), BigEndian16(data, 2), BigEndian16(data, 4)) + " " + target;
            }

            case 6:
            {
                offset = 20;
                var primary = CountName(data, ref offset);
                var admin = CountName(data, ref offset);
                return $"{primary} {admin} {BigEndian32(data, 0)} {BigEndian32(data, 4)} {BigEndian32(data, 8)} {BigEndian32(data, 12)} {BigEndian32(data, 16)}";
            }

            case 13:
            case 16:
            {
                var strings = new List<string>();
                while (offset < data.Length)
                {
                    var length = data[offset];
                    strings.Add("\"" + Encoding.UTF8.GetString(data, offset + 1, length).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
                    offset += 1 + length;
                }

                return string.Join(" ", strings);
            }

            default:
                return null;
        }
    }

    private static string Ip4Array(byte[] data)
    {
        if (data.Length < 4)
        {
            return data.Length == 0 ? "(empty)" : Hex(data);
        }

        var count = DnsRecordValue.LittleEndian(data, 0);
        if (count == 0)
        {
            return "(none)";
        }

        if (4 + count * 4 > data.Length)
        {
            return Hex(data);
        }

        return string.Join(", ", Enumerable.Range(0, (int)count).Select(i => new IPAddress(new[] { data[4 + i * 4], data[5 + i * 4], data[6 + i * 4], data[7 + i * 4] }).ToString()));
    }

    private static int BigEndian16(byte[] data, int offset) => (data[offset] << 8) | data[offset + 1];

    private static uint BigEndian32(byte[] data, int offset) => (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
}

/// <summary>A DNS query for a zone's SOA record (RFC 1035), to read the serial a DNS server answers with.</summary>
public static class DnsSoaQuery
{
    /// <exception cref="ArgumentException">The zone's name is no DNS name (an empty or too long label).</exception>
    public static byte[] Build(string zone, ushort id)
    {
        var message = new List<byte> { (byte)(id >> 8), (byte)id, 0x00, 0x00, 0, 1, 0, 0, 0, 0, 0, 0 };
        var name = zone.TrimEnd('.');
        foreach (var label in name.Length == 0 ? new string[0] : name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length is 0 or > 63)
            {
                throw new ArgumentException($"'{zone}' is no DNS name that can be queried.", nameof(zone));
            }

            message.Add((byte)bytes.Length);
            message.AddRange(bytes);
        }

        message.AddRange(new byte[] { 0, 0, 6, 0, 1 });
        return message.ToArray();
    }

    /// <summary>The SOA serial in an answer to <see cref="Build"/>; null if it holds none, the server refused, or it is cut off.</summary>
    public static uint? Serial(byte[] response, ushort id)
    {
        try
        {
            return Read(response, id);
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static uint? Read(byte[] response, ushort id)
    {
        if (response.Length < 12 || ((response[0] << 8) | response[1]) != id || (response[3] & 0x0F) != 0)
        {
            return null;
        }

        var questions = (response[4] << 8) | response[5];
        var answers = (response[6] << 8) | response[7];
        var offset = 12;
        for (var i = 0; i < questions; i++)
        {
            offset = SkipName(response, offset) + 4;
        }

        for (var i = 0; i < answers && offset < response.Length; i++)
        {
            offset = SkipName(response, offset);
            var type = (response[offset] << 8) | response[offset + 1];
            var length = (response[offset + 8] << 8) | response[offset + 9];
            var data = offset + 10;
            if (type == 6)
            {
                var serial = SkipName(response, SkipName(response, data));
                return (uint)((response[serial] << 24) | (response[serial + 1] << 16) | (response[serial + 2] << 8) | response[serial + 3]);
            }

            offset = data + length;
        }

        return null;
    }

    private static int SkipName(byte[] message, int offset)
    {
        while (true)
        {
            var length = message[offset];
            if (length == 0)
            {
                return offset + 1;
            }

            if ((length & 0xC0) == 0xC0)
            {
                return offset + 2;
            }

            offset += 1 + length;
        }
    }
}
