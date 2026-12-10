using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Backdafuckup.Server.Proxies;

/// <summary>
/// A minimal ISO 9660 image with Joliet names: one root directory with a few small files, for a cloud-init NoCloud seed.
/// The volume label goes into both descriptors, the Joliet one in UCS-2 padded with UCS-2 spaces (a library that pads
/// with single bytes makes blkid read "CIDATA††…", and cloud-init would not find the seed). Layout: system area, primary
/// and Joliet descriptors, terminator, four path tables, two root directories, the files.
/// </summary>
internal static class SeedIso
{
    private const int Sector = 2048;

    public static byte[] Build(IReadOnlyDictionary<string, byte[]> files, string label, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(label);
        if (label.Length is 0 or > 16)
        {
            throw new ArgumentException("The volume label needs 1 to 16 characters.", nameof(label));
        }

        var names = files.Keys.Order(StringComparer.Ordinal).ToList();
        var extents = new Dictionary<string, int>(StringComparer.Ordinal);
        var next = 25;
        foreach (var name in names)
        {
            extents[name] = next;
            next += Math.Max(1, (files[name].Length + Sector - 1) / Sector);
        }

        var total = next;
        var time = now.UtcDateTime;
        var image = new byte[total * Sector];
        var pathTableSize = PathTable(23, bigEndian: false).Length;
        Descriptor(1, Encoding.ASCII.GetBytes(label.ToUpperInvariant().PadRight(32)), total, pathTableSize, 19, 20, Record([0], 23, Sector, true, time), time, joliet: false)
            .CopyTo(image, 16 * Sector);
        Descriptor(2, Ucs2(label, 16), total, pathTableSize, 21, 22, Record([0], 24, Sector, true, time), time, joliet: true).CopyTo(image, 17 * Sector);
        image[18 * Sector] = 255;
        Encoding.ASCII.GetBytes("CD001").CopyTo(image, (18 * Sector) + 1);
        image[(18 * Sector) + 6] = 1;
        PathTable(23, false).CopyTo(image, 19 * Sector);
        PathTable(23, true).CopyTo(image, 20 * Sector);
        PathTable(24, false).CopyTo(image, 21 * Sector);
        PathTable(24, true).CopyTo(image, 22 * Sector);
        Root(23, false).CopyTo(image, 23 * Sector);
        Root(24, true).CopyTo(image, 24 * Sector);
        foreach (var name in names)
        {
            files[name].CopyTo(image, extents[name] * Sector);
        }

        return image;

        byte[] Root(int lba, bool joliet)
        {
            var records = new List<byte>();
            records.AddRange(Record([0], lba, Sector, true, time));
            records.AddRange(Record([1], lba, Sector, true, time));
            foreach (var (identifier, name) in names.Select(n => (Id: joliet ? Encoding.BigEndianUnicode.GetBytes(n) : ShortName(n), Name: n))
                         .OrderBy(e => Convert.ToHexString(e.Id), StringComparer.Ordinal))
            {
                records.AddRange(Record(identifier, extents[name], files[name].Length, false, time));
            }

            if (records.Count > Sector)
            {
                throw new InvalidOperationException("Too many files for one directory sector.");
            }

            return [.. records];
        }
    }

    /// <summary>"user-data" → "USERDATA.;1": the 8.3 name of the primary descriptor (Joliet carries the real name).</summary>
    private static byte[] ShortName(string name) =>
        Encoding.ASCII.GetBytes(new string([.. name.ToUpperInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Take(8)]) + ".;1");

    /// <summary>UCS-2 big-endian, padded with UCS-2 spaces to <paramref name="characters"/>.</summary>
    private static byte[] Ucs2(string text, int characters) => Encoding.BigEndianUnicode.GetBytes(text.PadRight(characters)[..characters]);

    private static byte[] Record(byte[] identifier, int lba, int size, bool directory, DateTime time)
    {
        var length = 33 + identifier.Length + (identifier.Length % 2 == 0 ? 1 : 0);
        var record = new byte[length];
        record[0] = (byte)length;
        Both32(record, 2, lba);
        Both32(record, 10, size);
        record[18] = (byte)(time.Year - 1900);
        record[19] = (byte)time.Month;
        record[20] = (byte)time.Day;
        record[21] = (byte)time.Hour;
        record[22] = (byte)time.Minute;
        record[23] = (byte)time.Second;
        record[25] = (byte)(directory ? 2 : 0);
        Both16(record, 28, 1);
        record[32] = (byte)identifier.Length;
        identifier.CopyTo(record, 33);
        return record;
    }

    private static byte[] PathTable(int rootLba, bool bigEndian)
    {
        var table = new byte[10];
        table[0] = 1;
        if (bigEndian)
        {
            BinaryPrimitives.WriteInt32BigEndian(table.AsSpan(2), rootLba);
            BinaryPrimitives.WriteInt16BigEndian(table.AsSpan(6), 1);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(2), rootLba);
            BinaryPrimitives.WriteInt16LittleEndian(table.AsSpan(6), 1);
        }

        return table;
    }

    private static byte[] Descriptor(byte type, byte[] label, int total, int pathTableSize, int pathL, int pathM, byte[] root, DateTime time, bool joliet)
    {
        var d = new byte[Sector];
        d[0] = type;
        Encoding.ASCII.GetBytes("CD001").CopyTo(d, 1);
        d[6] = 1;
        Blank(d, 8, 32, joliet);
        label.CopyTo(d, 40);
        Both32(d, 80, total);
        if (joliet)
        {
            Encoding.ASCII.GetBytes("%/E").CopyTo(d, 88);
        }

        Both16(d, 120, 1);
        Both16(d, 124, 1);
        Both16(d, 128, Sector);
        Both32(d, 132, pathTableSize);
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(140), pathL);
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(148), pathM);
        root.CopyTo(d, 156);
        foreach (var offset in new[] { 190, 318, 446, 574 })
        {
            Blank(d, offset, 128, joliet);
        }

        foreach (var offset in new[] { 702, 739, 776 })
        {
            Blank(d, offset, 37, joliet);
        }

        var date = Encoding.ASCII.GetBytes(time.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "00");
        date.CopyTo(d, 813);
        date.CopyTo(d, 830);
        Encoding.ASCII.GetBytes(new string('0', 16)).CopyTo(d, 847);
        Encoding.ASCII.GetBytes(new string('0', 16)).CopyTo(d, 864);
        d[881] = 1;
        return d;
    }

    /// <summary>A blank text field: ASCII spaces, or UCS-2 spaces (an odd length ends with a zero byte).</summary>
    private static void Blank(byte[] d, int offset, int length, bool joliet)
    {
        for (var i = 0; i < length; i++)
        {
            d[offset + i] = joliet ? (byte)(i % 2 == 0 ? 0 : ' ') : (byte)' ';
        }

        if (joliet && length % 2 == 1)
        {
            d[offset + length - 1] = 0;
        }
    }

    private static void Both16(byte[] d, int offset, int value)
    {
        BinaryPrimitives.WriteInt16LittleEndian(d.AsSpan(offset), (short)value);
        BinaryPrimitives.WriteInt16BigEndian(d.AsSpan(offset + 2), (short)value);
    }

    private static void Both32(byte[] d, int offset, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(d.AsSpan(offset), value);
        BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(offset + 4), value);
    }
}
