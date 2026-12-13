using System.Buffers.Binary;
using System.Numerics;

namespace Backdafuckup.Vhdx;

/// <summary>A VHDX file is not usable; the message says why.</summary>
public sealed class VhdxFormatException(string message) : Exception(message);

/// <summary>
/// The structures of a VHDX file as the public "[MS-VHDX]: Virtual Hard Disk v2 (VHDX) File Format" (Microsoft Open
/// Specifications) defines them: the header section (file type identifier, two headers, two region tables), the log, the
/// BAT, the metadata region and the known metadata items. All integers are little-endian; GUIDs are stored in their
/// binary (Windows) form.
/// </summary>
public static class VhdxFormat
{
    public const long Mb = 1024 * 1024;
    public const long HeaderSectionSize = Mb;
    public const int Kb64 = 64 * 1024;
    public const long Header1Offset = 64 * 1024;
    public const long Header2Offset = 128 * 1024;
    public const long RegionTable1Offset = 192 * 1024;
    public const long RegionTable2Offset = 256 * 1024;
    public const int HeaderSize = 4096;
    public const int LogSector = 4096;

    /// <summary>Sectors one sector bitmap block describes (2^23); times the logical sector size gives the chunk size.</summary>
    public const long SectorsPerBitmapBlock = 1L << 23;

    public const ulong FileSignature = 0x656C696678646876; // "vhdxfile"
    public const uint HeaderSignature = 0x64616568; // "head"
    public const uint RegionSignature = 0x69676572; // "regi"
    public const ulong MetadataSignature = 0x617461646174656D; // "metadata"
    public const uint LogEntrySignature = 0x65676F6C; // "loge"
    public const uint ZeroSignature = 0x6F72657A; // "zero"
    public const uint DescriptorSignature = 0x63736564; // "desc"
    public const uint DataSignature = 0x61746164; // "data"

    public static readonly Guid BatRegion = new("2DC27766-F623-4200-9D64-115E9BFD4A08");
    public static readonly Guid MetadataRegion = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");

    public static readonly Guid FileParametersItem = new("CAA16737-FA36-4D43-B3B6-33F0AA44E76B");
    public static readonly Guid VirtualDiskSizeItem = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");
    public static readonly Guid VirtualDiskIdItem = new("BECA12AB-B2E6-4523-93EF-C309E000C746");
    public static readonly Guid LogicalSectorSizeItem = new("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");
    public static readonly Guid PhysicalSectorSizeItem = new("CDA348C7-445D-4471-9CC9-E9885251C556");
    public static readonly Guid ParentLocatorItem = new("A8D35F2D-B30B-454D-ABF7-D3D84834AB0C");

    /// <summary>The only parent locator type the specification defines: another VHDX file.</summary>
    public static readonly Guid VhdxParentLocator = new("B04AEFB7-D19E-4A81-B789-25B8E9445913");

    /// <summary>Payload block states (BAT entry bits 0–2).</summary>
    public const int PayloadNotPresent = 0, PayloadUndefined = 1, PayloadZero = 2, PayloadUnmapped = 3, PayloadFullyPresent = 6, PayloadPartiallyPresent = 7;

    /// <summary>Sector bitmap block states.</summary>
    public const int BitmapNotPresent = 0, BitmapPresent = 6;

    public static int State(ulong batEntry) => (int)(batEntry & 7);

    public static long FileOffset(ulong batEntry) => (long)(batEntry >> 20) * Mb;

    public static ulong BatEntry(int state, long fileOffset) => ((ulong)(fileOffset / Mb) << 20) | (uint)state;

    /// <summary>Payload blocks per sector bitmap block.</summary>
    public static long ChunkRatio(int logicalSectorSize, int blockSize) => SectorsPerBitmapBlock * logicalSectorSize / blockSize;

    /// <summary>Where payload block <paramref name="block"/> sits in the BAT (the bitmap entry of each chunk follows its payload entries).</summary>
    public static long PayloadIndex(long block, long chunkRatio) => block + block / chunkRatio;

    /// <summary>Where the sector bitmap entry of chunk <paramref name="chunk"/> sits in the BAT.</summary>
    public static long BitmapIndex(long chunk, long chunkRatio) => chunk * (chunkRatio + 1) + chunkRatio;

    /// <summary>The BAT entries a disk needs: dynamic files up to the last payload block, differencing ones up to the last bitmap entry.</summary>
    public static long BatEntries(long virtualSize, int blockSize, int logicalSectorSize, bool differencing)
    {
        var ratio = ChunkRatio(logicalSectorSize, blockSize);
        var dataBlocks = (virtualSize + blockSize - 1) / blockSize;
        var bitmapBlocks = (dataBlocks + ratio - 1) / ratio;
        return differencing ? bitmapBlocks * (ratio + 1) : dataBlocks + Math.Max(0, dataBlocks - 1) / ratio;
    }

    /// <summary>CRC-32C (Castagnoli) of <paramref name="data"/>, as every checksum field of the format uses it.</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        while (data.Length >= 8)
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
            data = data[8..];
        }

        foreach (var b in data)
        {
            crc = BitOperations.Crc32C(crc, b);
        }

        return ~crc;
    }

    /// <summary>The CRC-32C of a structure whose 4-byte checksum field sits at <paramref name="checksumOffset"/>, taken as zero.</summary>
    public static uint ChecksumWithFieldZeroed(ReadOnlySpan<byte> data, int checksumOffset)
    {
        var copy = data.ToArray();
        copy.AsSpan(checksumOffset, 4).Clear();
        return Crc32C(copy);
    }

    public static Guid ReadGuid(ReadOnlySpan<byte> data) => new(data[..16]);

    public static void WriteGuid(Span<byte> data, Guid value)
    {
        if (!value.TryWriteBytes(data[..16]))
        {
            throw new ArgumentException("No room for a GUID.", nameof(data));
        }
    }
}

/// <summary>One of the two headers (the current one is used).</summary>
public sealed record VhdxHeader(ulong SequenceNumber, Guid FileWriteGuid, Guid DataWriteGuid, Guid LogGuid, ushort LogVersion, ushort Version, uint LogLength, long LogOffset)
{
    public static VhdxHeader? TryParse(ReadOnlySpan<byte> sector)
    {
        if (sector.Length < VhdxFormat.HeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(sector) != VhdxFormat.HeaderSignature)
        {
            return null;
        }

        var stored = BinaryPrimitives.ReadUInt32LittleEndian(sector[4..]);
        if (stored != VhdxFormat.ChecksumWithFieldZeroed(sector[..VhdxFormat.HeaderSize], 4))
        {
            return null;
        }

        return new VhdxHeader(
            BinaryPrimitives.ReadUInt64LittleEndian(sector[8..]),
            VhdxFormat.ReadGuid(sector[16..]),
            VhdxFormat.ReadGuid(sector[32..]),
            VhdxFormat.ReadGuid(sector[48..]),
            BinaryPrimitives.ReadUInt16LittleEndian(sector[64..]),
            BinaryPrimitives.ReadUInt16LittleEndian(sector[66..]),
            BinaryPrimitives.ReadUInt32LittleEndian(sector[68..]),
            (long)BinaryPrimitives.ReadUInt64LittleEndian(sector[72..]));
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[VhdxFormat.HeaderSize];
        var span = bytes.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, VhdxFormat.HeaderSignature);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], SequenceNumber);
        VhdxFormat.WriteGuid(span[16..], FileWriteGuid);
        VhdxFormat.WriteGuid(span[32..], DataWriteGuid);
        VhdxFormat.WriteGuid(span[48..], LogGuid);
        BinaryPrimitives.WriteUInt16LittleEndian(span[64..], LogVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(span[66..], Version);
        BinaryPrimitives.WriteUInt32LittleEndian(span[68..], LogLength);
        BinaryPrimitives.WriteUInt64LittleEndian(span[72..], (ulong)LogOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], VhdxFormat.Crc32C(span));
        return bytes;
    }
}

/// <summary>An entry of the region table: a region's GUID, where it is in the file, how long, and whether it must be understood.</summary>
public sealed record VhdxRegion(Guid Id, long FileOffset, uint Length, bool Required);

/// <summary>An entry of the metadata table; <see cref="Offset"/> counts from the start of the metadata region.</summary>
public sealed record VhdxMetadataEntry(Guid ItemId, uint Offset, uint Length, bool IsUser, bool IsVirtualDisk, bool IsRequired);
