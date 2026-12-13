using System.Buffers.Binary;
using System.Text;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Vhdx.Tests;

/// <summary>
/// Builds VHDX files byte by byte for tests, including what <see cref="VhdxWriter"/> never makes: differencing files
/// with a parent locator and sector bitmaps, block states other than fully present, and log entries.
/// Layout: log at 1 MB, metadata at 2 MB, BAT at 3 MB (1 MB), payload blocks from 4 MB, then sector bitmap blocks.
/// </summary>
internal sealed class VhdxImageBuilder
{
    private const long Mb = VhdxFormat.Mb;

    public long VirtualSize { get; init; } = 8 * Mb;

    public int BlockSize { get; init; } = (int)Mb;

    public int LogicalSectorSize { get; init; } = 512;

    public Guid DataWriteGuid { get; init; } = Guid.NewGuid();

    public Guid DiskId { get; init; } = Guid.NewGuid();

    /// <summary>Makes a differencing file whose parent has this DataWriteGuid.</summary>
    public Guid? ParentLinkage { get; init; }

    public string RelativePath { get; init; } = "parent.vhdx";

    public Guid LogGuid { get; init; } = Guid.Empty;

    /// <summary>Per payload block: its state, its data (fully or partly present), and for partly present ones the sectors present here.</summary>
    public Dictionary<long, (int State, byte[]? Data, int[]? PresentSectors)> Blocks { get; } = new();

    /// <summary>Raw log entries, placed one after the other from the log's start.</summary>
    public List<byte[]> LogEntries { get; } = [];

    /// <summary>Changes to the finished file before it is returned (to damage it on purpose).</summary>
    public Action<byte[]>? Tamper { get; init; }

    public static long BatOffset => 3 * Mb;

    public static long PayloadStart => 4 * Mb;

    public long ChunkRatio => VhdxFormat.ChunkRatio(LogicalSectorSize, BlockSize);

    public long PayloadOffset(long block) => PayloadStart + block * BlockSize;

    public byte[] Build()
    {
        var differencing = ParentLinkage is not null;
        var dataBlocks = (VirtualSize + BlockSize - 1) / BlockSize;
        var chunks = (dataBlocks + ChunkRatio - 1) / ChunkRatio;
        var bitmapStart = PayloadStart + dataBlocks * BlockSize;
        var file = new byte[bitmapStart + (differencing ? chunks * Mb : 0)];
        var span = file.AsSpan();

        "vhdxfile"u8.CopyTo(span);
        var header = new VhdxHeader(1, Guid.NewGuid(), DataWriteGuid, LogGuid, 0, 1, (uint)Mb, Mb);
        header.ToBytes().CopyTo(span[(int)VhdxFormat.Header1Offset..]);
        (header with { SequenceNumber = 2 }).ToBytes().CopyTo(span[(int)VhdxFormat.Header2Offset..]);

        var table = new byte[VhdxFormat.Kb64];
        BinaryPrimitives.WriteUInt32LittleEndian(table, VhdxFormat.RegionSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(8), 2);
        Region(table, 0, VhdxFormat.BatRegion, BatOffset, Mb);
        Region(table, 1, VhdxFormat.MetadataRegion, 2 * Mb, Mb);
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(4), VhdxFormat.Crc32C(table));
        table.CopyTo(span[(int)VhdxFormat.RegionTable1Offset..]);
        table.CopyTo(span[(int)VhdxFormat.RegionTable2Offset..]);

        var items = new List<(Guid Id, byte[] Data, uint Flags)>
        {
            (VhdxFormat.FileParametersItem, Pair((uint)BlockSize, differencing ? 2u : 0u), 4),
            (VhdxFormat.VirtualDiskSizeItem, BitConverter.GetBytes((ulong)VirtualSize), 6),
            (VhdxFormat.VirtualDiskIdItem, DiskId.ToByteArray(), 6),
            (VhdxFormat.LogicalSectorSizeItem, BitConverter.GetBytes((uint)LogicalSectorSize), 6),
            (VhdxFormat.PhysicalSectorSizeItem, BitConverter.GetBytes(4096u), 6),
        };
        if (differencing)
        {
            items.Add((VhdxFormat.ParentLocatorItem, Locator(new()
            {
                ["parent_linkage"] = ParentLinkage!.Value.ToString("B"),
                ["relative_path"] = RelativePath,
            }), 4));
        }

        var metadata = span.Slice((int)(2 * Mb), (int)Mb);
        BinaryPrimitives.WriteUInt64LittleEndian(metadata, VhdxFormat.MetadataSignature);
        BinaryPrimitives.WriteUInt16LittleEndian(metadata[10..], (ushort)items.Count);
        var at = VhdxFormat.Kb64;
        for (var i = 0; i < items.Count; i++)
        {
            var e = metadata.Slice(32 + i * 32, 32);
            VhdxFormat.WriteGuid(e, items[i].Id);
            BinaryPrimitives.WriteUInt32LittleEndian(e[16..], (uint)at);
            BinaryPrimitives.WriteUInt32LittleEndian(e[20..], (uint)items[i].Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(e[24..], items[i].Flags);
            items[i].Data.CopyTo(metadata[at..]);
            at += items[i].Data.Length;
        }

        var bat = span.Slice((int)BatOffset, (int)Mb);
        var bitmapUsed = new HashSet<long>();
        foreach (var (block, (state, data, present)) in Blocks)
        {
            var offset = state is VhdxFormat.PayloadFullyPresent or VhdxFormat.PayloadPartiallyPresent ? PayloadOffset(block) : 0;
            BinaryPrimitives.WriteUInt64LittleEndian(bat[(int)(VhdxFormat.PayloadIndex(block, ChunkRatio) * 8)..], VhdxFormat.BatEntry(state, offset));
            data?.CopyTo(span[(int)PayloadOffset(block)..]);
            if (present is not null)
            {
                var chunk = block / ChunkRatio;
                bitmapUsed.Add(chunk);
                var bits = span.Slice((int)(bitmapStart + chunk * Mb), (int)Mb);
                var first = block % ChunkRatio * (BlockSize / LogicalSectorSize);
                foreach (var sector in present)
                {
                    var bit = first + sector;
                    bits[(int)(bit / 8)] |= (byte)(1 << (int)(bit % 8));
                }
            }
        }

        foreach (var chunk in bitmapUsed)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bat[(int)(VhdxFormat.BitmapIndex(chunk, ChunkRatio) * 8)..], VhdxFormat.BatEntry(VhdxFormat.BitmapPresent, bitmapStart + chunk * Mb));
        }

        var logAt = (int)Mb;
        foreach (var entry in LogEntries)
        {
            entry.CopyTo(span[logAt..]);
            logAt += entry.Length;
        }

        Tamper?.Invoke(file);
        return file;
    }

    /// <summary>A log entry: data sectors written to the given offsets, zeroed ranges, checksummed.</summary>
    public static byte[] LogEntry(ulong sequence, Guid logGuid, uint tail, IReadOnlyList<(long Offset, byte[] Sector)> writes,
        IReadOnlyList<(long Offset, long Length)>? zeros = null, long flushedFileOffset = 0, long lastFileOffset = 0)
    {
        zeros ??= [];
        var count = writes.Count + zeros.Count;
        if (count > 126)
        {
            throw new ArgumentException("The test builder writes one descriptor sector only.");
        }

        var entry = new byte[(1 + writes.Count) * VhdxFormat.LogSector];
        var span = entry.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, VhdxFormat.LogEntrySignature);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], (uint)entry.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], tail);
        BinaryPrimitives.WriteUInt64LittleEndian(span[16..], sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)count);
        VhdxFormat.WriteGuid(span[32..], logGuid);
        BinaryPrimitives.WriteUInt64LittleEndian(span[48..], (ulong)flushedFileOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(span[56..], (ulong)lastFileOffset);
        var d = 0;
        foreach (var (offset, length) in zeros)
        {
            var e = span.Slice(64 + d++ * 32, 32);
            BinaryPrimitives.WriteUInt32LittleEndian(e, VhdxFormat.ZeroSignature);
            BinaryPrimitives.WriteUInt64LittleEndian(e[8..], (ulong)length);
            BinaryPrimitives.WriteUInt64LittleEndian(e[16..], (ulong)offset);
            BinaryPrimitives.WriteUInt64LittleEndian(e[24..], sequence);
        }

        for (var i = 0; i < writes.Count; i++)
        {
            var (offset, sector) = writes[i];
            var e = span.Slice(64 + d++ * 32, 32);
            BinaryPrimitives.WriteUInt32LittleEndian(e, VhdxFormat.DescriptorSignature);
            sector.AsSpan(4092, 4).CopyTo(e[4..]);
            sector.AsSpan(0, 8).CopyTo(e[8..]);
            BinaryPrimitives.WriteUInt64LittleEndian(e[16..], (ulong)offset);
            BinaryPrimitives.WriteUInt64LittleEndian(e[24..], sequence);
            var s = span.Slice((1 + i) * VhdxFormat.LogSector, VhdxFormat.LogSector);
            BinaryPrimitives.WriteUInt32LittleEndian(s, VhdxFormat.DataSignature);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4..], (uint)(sequence >> 32));
            sector.AsSpan(8, 4084).CopyTo(s[8..]);
            BinaryPrimitives.WriteUInt32LittleEndian(s[4092..], (uint)sequence);
        }

        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], VhdxFormat.Crc32C(entry));
        return entry;
    }

    private static void Region(byte[] table, int index, Guid id, long offset, long length)
    {
        var e = table.AsSpan(16 + index * 32, 32);
        VhdxFormat.WriteGuid(e, id);
        BinaryPrimitives.WriteUInt64LittleEndian(e[16..], (ulong)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(e[24..], (uint)length);
        BinaryPrimitives.WriteUInt32LittleEndian(e[28..], 1);
    }

    private static byte[] Pair(uint a, uint b)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, a);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), b);
        return bytes;
    }

    private static byte[] Locator(Dictionary<string, string> pairs)
    {
        var strings = new MemoryStream();
        var entries = new List<(int KeyOffset, int ValueOffset, int KeyLength, int ValueLength)>();
        var start = 20 + pairs.Count * 12;
        foreach (var (key, value) in pairs)
        {
            var k = Encoding.Unicode.GetBytes(key);
            var v = Encoding.Unicode.GetBytes(value);
            var ko = start + (int)strings.Length;
            strings.Write(k);
            var vo = start + (int)strings.Length;
            strings.Write(v);
            entries.Add((ko, vo, k.Length, v.Length));
        }

        var item = new byte[start + strings.Length];
        VhdxFormat.WriteGuid(item, VhdxFormat.VhdxParentLocator);
        BinaryPrimitives.WriteUInt16LittleEndian(item.AsSpan(18), (ushort)pairs.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = item.AsSpan(20 + i * 12, 12);
            BinaryPrimitives.WriteUInt32LittleEndian(e, (uint)entries[i].KeyOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(e[4..], (uint)entries[i].ValueOffset);
            BinaryPrimitives.WriteUInt16LittleEndian(e[8..], (ushort)entries[i].KeyLength);
            BinaryPrimitives.WriteUInt16LittleEndian(e[10..], (ushort)entries[i].ValueLength);
        }

        strings.ToArray().CopyTo(item, start);
        return item;
    }
}
