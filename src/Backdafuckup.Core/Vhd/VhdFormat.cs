using System.Buffers.Binary;

namespace Backdafuckup.Core.Vhd;

/// <summary>
/// The structures of a VHD as the public "Virtual Hard Disk Image Format Specification" (Microsoft, v1.0) defines them:
/// the 512-byte footer, the dynamic disk header, their checksum and the CHS geometry.
/// </summary>
public static class VhdFormat
{
    public const int Sector = 512;

    /// <summary>The block size of dynamic VHDs (what XCP-ng's tapdisk supports at most).</summary>
    public const int BlockSize = 2 * 1024 * 1024;

    /// <summary>The largest disk a VHD on XCP-ng holds (tapdisk's limit).</summary>
    public const long MaxBytes = 2040L << 30;

    public const uint DynamicDisk = 3;

    public const uint FixedDisk = 2;

    public static readonly DateTimeOffset Epoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Seconds since 2000-01-01 UTC, as the footer's time stamp.</summary>
    public static uint Timestamp(DateTimeOffset time) => (uint)Math.Clamp((time - Epoch).TotalSeconds, 0, uint.MaxValue);

    /// <summary>The footer of a disk of <paramref name="capacity"/> bytes; <paramref name="dataOffset"/> is the dynamic header's offset (fixed disks: all ones).</summary>
    public static byte[] Footer(long capacity, uint timestamp, Guid uniqueId, ulong dataOffset, uint diskType)
    {
        var footer = new byte[Sector];
        var span = footer.AsSpan();
        "conectix"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt32BigEndian(span[8..], 0x00000002); // features: reserved bit, always set
        BinaryPrimitives.WriteUInt32BigEndian(span[12..], 0x00010000); // file format version 1.0
        BinaryPrimitives.WriteUInt64BigEndian(span[16..], dataOffset);
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], timestamp);
        "bdfu"u8.CopyTo(span[28..]); // creator application
        BinaryPrimitives.WriteUInt32BigEndian(span[32..], 0x00010000); // creator version
        BinaryPrimitives.WriteUInt32BigEndian(span[36..], 0x5769326B); // creator host OS "Wi2k"
        BinaryPrimitives.WriteUInt64BigEndian(span[40..], (ulong)capacity); // original size
        BinaryPrimitives.WriteUInt64BigEndian(span[48..], (ulong)capacity); // current size
        var (cylinders, heads, sectorsPerTrack) = Geometry(capacity);
        BinaryPrimitives.WriteUInt16BigEndian(span[56..], cylinders);
        span[58] = heads;
        span[59] = sectorsPerTrack;
        BinaryPrimitives.WriteUInt32BigEndian(span[60..], diskType);
        uniqueId.TryWriteBytes(span[68..84], bigEndian: true, out _);
        BinaryPrimitives.WriteUInt32BigEndian(span[64..], Checksum(span));
        return footer;
    }

    /// <summary>The dynamic disk header: <paramref name="blockCount"/> BAT entries at <paramref name="tableOffset"/>, 2 MiB blocks.</summary>
    public static byte[] DynamicHeader(int blockCount, long tableOffset)
    {
        var header = new byte[1024];
        var span = header.AsSpan();
        "cxsparse"u8.CopyTo(span);
        BinaryPrimitives.WriteUInt64BigEndian(span[8..], ulong.MaxValue); // data offset: unused
        BinaryPrimitives.WriteUInt64BigEndian(span[16..], (ulong)tableOffset);
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], 0x00010000); // header version
        BinaryPrimitives.WriteUInt32BigEndian(span[28..], (uint)blockCount); // max table entries
        BinaryPrimitives.WriteUInt32BigEndian(span[32..], BlockSize);
        BinaryPrimitives.WriteUInt32BigEndian(span[36..], Checksum(span));
        return header;
    }

    /// <summary>One's complement of the byte sum, with the checksum field itself counted as zero (footer: at 64, header: at 36).</summary>
    public static uint Checksum(ReadOnlySpan<byte> structure)
    {
        var checksumField = structure.Length == Sector ? 64 : 36;
        uint sum = 0;
        for (var i = 0; i < structure.Length; i++)
        {
            if (i < checksumField || i >= checksumField + 4)
            {
                sum += structure[i];
            }
        }

        return ~sum;
    }

    /// <summary>CHS geometry as defined in appendix "CHS Calculation" of the VHD specification.</summary>
    public static (ushort Cylinders, byte Heads, byte SectorsPerTrack) Geometry(long capacity)
    {
        var totalSectors = Math.Min(capacity / Sector, 65535L * 16 * 255);
        long sectorsPerTrack;
        long heads;
        long cylinderTimesHeads;
        if (totalSectors >= 65535L * 16 * 63)
        {
            sectorsPerTrack = 255;
            heads = 16;
            cylinderTimesHeads = totalSectors / sectorsPerTrack;
        }
        else
        {
            sectorsPerTrack = 17;
            cylinderTimesHeads = totalSectors / sectorsPerTrack;
            heads = Math.Max(4, (cylinderTimesHeads + 1023) / 1024);
            if (cylinderTimesHeads >= heads * 1024 || heads > 16)
            {
                sectorsPerTrack = 31;
                heads = 16;
                cylinderTimesHeads = totalSectors / sectorsPerTrack;
            }

            if (cylinderTimesHeads >= heads * 1024)
            {
                sectorsPerTrack = 63;
                heads = 16;
                cylinderTimesHeads = totalSectors / sectorsPerTrack;
            }
        }

        return ((ushort)(cylinderTimesHeads / heads), (byte)heads, (byte)sectorsPerTrack);
    }
}
