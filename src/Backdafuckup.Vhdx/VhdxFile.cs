using System.Buffers.Binary;
using System.Text;

namespace Backdafuckup.Vhdx;

/// <summary>
/// One VHDX file opened for reading ([MS-VHDX]): the current header, a non-empty log replayed in memory, the region
/// table, the known metadata items and the BAT. Holds its source and disposes it.
/// </summary>
public sealed class VhdxFile : IAsyncDisposable
{
    private readonly IVhdxSource _source;
    private readonly VhdxLogOverlay _log;
    private readonly ulong[] _bat;

    private VhdxFile(IVhdxSource source, VhdxHeader header, VhdxLogOverlay log, IReadOnlyList<VhdxRegion> regions, IReadOnlyList<VhdxMetadataEntry> metadata,
        int blockSize, bool leaveBlockAllocated, bool hasParent, long virtualSize, Guid virtualDiskId, int logicalSectorSize, int physicalSectorSize,
        IReadOnlyDictionary<string, string> parentLocator, ulong[] bat)
    {
        _source = source;
        Header = header;
        _log = log;
        Regions = regions;
        Metadata = metadata;
        BlockSize = blockSize;
        LeaveBlockAllocated = leaveBlockAllocated;
        HasParent = hasParent;
        VirtualSize = virtualSize;
        VirtualDiskId = virtualDiskId;
        LogicalSectorSize = logicalSectorSize;
        PhysicalSectorSize = physicalSectorSize;
        ParentLocator = parentLocator;
        _bat = bat;
        ChunkRatio = VhdxFormat.ChunkRatio(logicalSectorSize, blockSize);
    }

    public string Name => _source.Name;

    public VhdxHeader Header { get; }

    /// <summary>Whether a log was replayed in memory to open the file.</summary>
    public bool LogReplayed => !_log.IsEmpty;

    public IReadOnlyList<VhdxRegion> Regions { get; }

    public IReadOnlyList<VhdxMetadataEntry> Metadata { get; }

    public int BlockSize { get; }

    public bool LeaveBlockAllocated { get; }

    /// <summary>A differencing file: <see cref="ParentLocator"/> says where its parent is.</summary>
    public bool HasParent { get; }

    public long VirtualSize { get; }

    public Guid VirtualDiskId { get; }

    public int LogicalSectorSize { get; }

    public int PhysicalSectorSize { get; }

    /// <summary>The key-value pairs of the VHDX parent locator (parent_linkage, relative_path, …); empty without parent.</summary>
    public IReadOnlyDictionary<string, string> ParentLocator { get; }

    public long ChunkRatio { get; }

    /// <summary>The number of payload blocks of the virtual disk.</summary>
    public long PayloadBlocks => (VirtualSize + BlockSize - 1) / BlockSize;

    /// <summary>The BAT entry of payload block <paramref name="block"/>.</summary>
    public ulong PayloadEntry(long block) => _bat[VhdxFormat.PayloadIndex(block, ChunkRatio)];

    /// <summary>The BAT entry of the sector bitmap of chunk <paramref name="chunk"/>; not present when the BAT does not reach it.</summary>
    public ulong BitmapEntry(long chunk)
    {
        var index = VhdxFormat.BitmapIndex(chunk, ChunkRatio);
        return index < _bat.LongLength ? _bat[index] : 0;
    }

    /// <summary>The payload blocks that hold data in this file (fully or partly present).</summary>
    public IEnumerable<long> PresentBlocks()
    {
        for (long block = 0; block < PayloadBlocks; block++)
        {
            var state = VhdxFormat.State(PayloadEntry(block));
            if (state is VhdxFormat.PayloadFullyPresent or VhdxFormat.PayloadPartiallyPresent)
            {
                yield return block;
            }
        }
    }

    /// <summary>Reads the file's bytes as they are after the log replay.</summary>
    public async ValueTask ReadFileAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        await _source.ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);
        _log.Apply(offset, destination.Span);
    }

    public static async Task<VhdxFile> OpenAsync(IVhdxSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        var name = source.Name;
        var section = new byte[VhdxFormat.HeaderSectionSize];
        await source.ReadAsync(0, section, cancellationToken).ConfigureAwait(false);
        if (!section.AsSpan(0, 8).SequenceEqual("vhdxfile"u8))
        {
            throw new VhdxFormatException($"{name} is not a VHDX file: the signature \"vhdxfile\" is missing at offset 0.");
        }

        var first = VhdxHeader.TryParse(section.AsSpan((int)VhdxFormat.Header1Offset, VhdxFormat.HeaderSize));
        var second = VhdxHeader.TryParse(section.AsSpan((int)VhdxFormat.Header2Offset, VhdxFormat.HeaderSize));
        var header = (first, second) switch
        {
            (null, null) => throw new VhdxFormatException($"{name}: neither header at 64 KB nor at 128 KB is valid; the file is damaged."),
            (not null, null) => first,
            (null, not null) => second,
            _ when first!.SequenceNumber == second!.SequenceNumber => throw new VhdxFormatException($"{name}: both headers have the sequence number {first.SequenceNumber}; none is current."),
            _ => first.SequenceNumber > second.SequenceNumber ? first : second,
        };
        if (header.Version != 1)
        {
            throw new VhdxFormatException($"{name}: the header says format version {header.Version}; only version 1 is known.");
        }

        var log = await VhdxLog.ReplayAsync(source, header, cancellationToken).ConfigureAwait(false);
        log.Apply(0, section);

        var regions = ParseRegionTable(section.AsSpan((int)VhdxFormat.RegionTable1Offset, VhdxFormat.Kb64))
                      ?? ParseRegionTable(section.AsSpan((int)VhdxFormat.RegionTable2Offset, VhdxFormat.Kb64))
                      ?? throw new VhdxFormatException($"{name}: neither region table at 192 KB nor at 256 KB is valid; the file is damaged.");
        foreach (var region in regions)
        {
            if (region.Required && region.Id != VhdxFormat.BatRegion && region.Id != VhdxFormat.MetadataRegion)
            {
                throw new VhdxFormatException($"{name}: the file has a required region {region.Id} this reader does not know.");
            }

            if (region.FileOffset < VhdxFormat.Mb || region.FileOffset % VhdxFormat.Mb != 0 || region.Length % VhdxFormat.Mb != 0)
            {
                throw new VhdxFormatException($"{name}: region {region.Id} at {region.FileOffset} with {region.Length} bytes is not 1 MB aligned.");
            }
        }

        var batRegion = regions.FirstOrDefault(r => r.Id == VhdxFormat.BatRegion) ?? throw new VhdxFormatException($"{name}: the region table has no BAT.");
        var metadataRegion = regions.FirstOrDefault(r => r.Id == VhdxFormat.MetadataRegion) ?? throw new VhdxFormatException($"{name}: the region table has no metadata region.");

        var metadataBytes = new byte[metadataRegion.Length];
        await source.ReadAsync(metadataRegion.FileOffset, metadataBytes, cancellationToken).ConfigureAwait(false);
        log.Apply(metadataRegion.FileOffset, metadataBytes);
        var entries = ParseMetadataTable(metadataBytes, name);
        foreach (var entry in entries.Where(e => e.IsRequired && !e.IsUser))
        {
            if (entry.ItemId != VhdxFormat.FileParametersItem && entry.ItemId != VhdxFormat.VirtualDiskSizeItem && entry.ItemId != VhdxFormat.VirtualDiskIdItem
                && entry.ItemId != VhdxFormat.LogicalSectorSizeItem && entry.ItemId != VhdxFormat.PhysicalSectorSizeItem && entry.ItemId != VhdxFormat.ParentLocatorItem)
            {
                throw new VhdxFormatException($"{name}: the file has a required metadata item {entry.ItemId} this reader does not know.");
            }
        }

        ReadOnlySpan<byte> Item(Guid id, int minimumLength)
        {
            var entry = entries.FirstOrDefault(e => e.ItemId == id && !e.IsUser)
                        ?? throw new VhdxFormatException($"{name}: the metadata item {id} is missing.");
            if (entry.Length < minimumLength || (long)entry.Offset + entry.Length > metadataBytes.LongLength)
            {
                throw new VhdxFormatException($"{name}: the metadata item {id} has {entry.Length} bytes at {entry.Offset}, which does not fit.");
            }

            return metadataBytes.AsSpan((int)entry.Offset, (int)entry.Length);
        }

        var parameters = Item(VhdxFormat.FileParametersItem, 8);
        var blockSize = BinaryPrimitives.ReadUInt32LittleEndian(parameters);
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(parameters[4..]);
        if (blockSize < VhdxFormat.Mb || blockSize > 256 * VhdxFormat.Mb || (blockSize & (blockSize - 1)) != 0)
        {
            throw new VhdxFormatException($"{name}: the block size {blockSize} is not a power of two between 1 MB and 256 MB.");
        }

        var hasParent = (flags & 2) != 0;
        var virtualSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(Item(VhdxFormat.VirtualDiskSizeItem, 8));
        var diskId = VhdxFormat.ReadGuid(Item(VhdxFormat.VirtualDiskIdItem, 16));
        var logical = (int)BinaryPrimitives.ReadUInt32LittleEndian(Item(VhdxFormat.LogicalSectorSizeItem, 4));
        var physical = (int)BinaryPrimitives.ReadUInt32LittleEndian(Item(VhdxFormat.PhysicalSectorSizeItem, 4));
        if (logical is not (512 or 4096) || physical is not (512 or 4096))
        {
            throw new VhdxFormatException($"{name}: the sector sizes {logical}/{physical} are not 512 or 4096.");
        }

        if (virtualSize <= 0 || virtualSize % logical != 0 || virtualSize > 64L << 40)
        {
            throw new VhdxFormatException($"{name}: the virtual disk size {virtualSize} is not a positive multiple of the sector size {logical} up to 64 TB.");
        }

        var locator = hasParent ? ParseParentLocator(Item(VhdxFormat.ParentLocatorItem, 20), name) : new Dictionary<string, string>();

        var batEntries = VhdxFormat.BatEntries(virtualSize, (int)blockSize, logical, hasParent);
        if (batEntries * 8 > batRegion.Length)
        {
            throw new VhdxFormatException($"{name}: the BAT region holds {batRegion.Length / 8} entries, but the disk needs {batEntries}.");
        }

        var batBytes = new byte[batEntries * 8];
        await source.ReadAsync(batRegion.FileOffset, batBytes, cancellationToken).ConfigureAwait(false);
        log.Apply(batRegion.FileOffset, batBytes);
        var bat = new ulong[batEntries];
        for (long i = 0; i < batEntries; i++)
        {
            bat[i] = BinaryPrimitives.ReadUInt64LittleEndian(batBytes.AsSpan((int)(i * 8)));
        }

        var file = new VhdxFile(source, header, log, regions, entries, (int)blockSize, (flags & 1) != 0, hasParent, virtualSize, diskId, logical, physical, locator, bat);
        file.CheckBat();
        return file;
    }

    /// <summary>Checks every present block lies after the header section and inside the file (after the log replay).</summary>
    private void CheckBat()
    {
        var length = Math.Max(_source.Length, _log.MinimumLength);
        for (long block = 0; block < PayloadBlocks; block++)
        {
            var entry = PayloadEntry(block);
            var state = VhdxFormat.State(entry);
            if (state is not (VhdxFormat.PayloadNotPresent or VhdxFormat.PayloadUndefined or VhdxFormat.PayloadZero or VhdxFormat.PayloadUnmapped
                or VhdxFormat.PayloadFullyPresent or VhdxFormat.PayloadPartiallyPresent))
            {
                throw new VhdxFormatException($"{Name}: payload block {block} has the reserved state {state}.");
            }

            if (state == VhdxFormat.PayloadPartiallyPresent && !HasParent)
            {
                throw new VhdxFormatException($"{Name}: payload block {block} is partly present, which only a differencing file may have.");
            }

            if (state is VhdxFormat.PayloadFullyPresent or VhdxFormat.PayloadPartiallyPresent)
            {
                var offset = VhdxFormat.FileOffset(entry);
                if (offset < VhdxFormat.HeaderSectionSize || offset + BlockSize > length)
                {
                    throw new VhdxFormatException($"{Name}: payload block {block} is said to be at {offset}, outside the file ({length} bytes).");
                }
            }

            if (state == VhdxFormat.PayloadPartiallyPresent && VhdxFormat.State(BitmapEntry(block / ChunkRatio)) != VhdxFormat.BitmapPresent)
            {
                throw new VhdxFormatException($"{Name}: payload block {block} is partly present, but its sector bitmap is not.");
            }
        }
    }

    /// <summary>The sector bitmap bits of payload block <paramref name="block"/>: one bit per logical sector, 1 = in this file.</summary>
    public async ValueTask<byte[]> ReadSectorBitmapAsync(long block, CancellationToken cancellationToken)
    {
        var entry = BitmapEntry(block / ChunkRatio);
        var sectorsPerBlock = BlockSize / LogicalSectorSize;
        var bits = new byte[sectorsPerBlock / 8];
        if (VhdxFormat.State(entry) != VhdxFormat.BitmapPresent)
        {
            return bits;
        }

        var offsetInBitmap = block % ChunkRatio * (sectorsPerBlock / 8);
        await ReadFileAsync(VhdxFormat.FileOffset(entry) + offsetInBitmap, bits, cancellationToken).ConfigureAwait(false);
        return bits;
    }

    private static List<VhdxRegion>? ParseRegionTable(ReadOnlySpan<byte> table)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(table) != VhdxFormat.RegionSignature
            || BinaryPrimitives.ReadUInt32LittleEndian(table[4..]) != VhdxFormat.ChecksumWithFieldZeroed(table, 4))
        {
            return null;
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(table[8..]);
        if (count > 2047)
        {
            return null;
        }

        var regions = new List<VhdxRegion>();
        for (var i = 0; i < count; i++)
        {
            var e = table.Slice(16 + i * 32, 32);
            regions.Add(new VhdxRegion(VhdxFormat.ReadGuid(e), (long)BinaryPrimitives.ReadUInt64LittleEndian(e[16..]),
                BinaryPrimitives.ReadUInt32LittleEndian(e[24..]), (BinaryPrimitives.ReadUInt32LittleEndian(e[28..]) & 1) != 0));
        }

        return regions;
    }

    private static List<VhdxMetadataEntry> ParseMetadataTable(byte[] region, string name)
    {
        if (BinaryPrimitives.ReadUInt64LittleEndian(region) != VhdxFormat.MetadataSignature)
        {
            throw new VhdxFormatException($"{name}: the metadata table has no \"metadata\" signature.");
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(region.AsSpan(10));
        if (count > 2047)
        {
            throw new VhdxFormatException($"{name}: the metadata table claims {count} entries; at most 2047 are allowed.");
        }

        var entries = new List<VhdxMetadataEntry>();
        for (var i = 0; i < count; i++)
        {
            var e = region.AsSpan(32 + i * 32, 32);
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(e[24..]);
            entries.Add(new VhdxMetadataEntry(VhdxFormat.ReadGuid(e), BinaryPrimitives.ReadUInt32LittleEndian(e[16..]), BinaryPrimitives.ReadUInt32LittleEndian(e[20..]),
                (bits & 1) != 0, (bits & 2) != 0, (bits & 4) != 0));
        }

        return entries;
    }

    private static Dictionary<string, string> ParseParentLocator(ReadOnlySpan<byte> item, string name)
    {
        var type = VhdxFormat.ReadGuid(item);
        if (type != VhdxFormat.VhdxParentLocator)
        {
            throw new VhdxFormatException($"{name}: the parent locator has type {type}; only VHDX parents are known.");
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(item[18..]);
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            if (20 + (i + 1) * 12 > item.Length)
            {
                throw new VhdxFormatException($"{name}: the parent locator's entry {i} lies outside the item.");
            }

            var e = item.Slice(20 + i * 12, 12);
            var keyOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(e);
            var valueOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(e[4..]);
            int keyLength = BinaryPrimitives.ReadUInt16LittleEndian(e[8..]), valueLength = BinaryPrimitives.ReadUInt16LittleEndian(e[10..]);
            if (keyOffset <= 0 || valueOffset <= 0 || keyOffset + keyLength > item.Length || valueOffset + valueLength > item.Length)
            {
                throw new VhdxFormatException($"{name}: the parent locator's entry {i} points outside the item.");
            }

            pairs[Encoding.Unicode.GetString(item.Slice(keyOffset, keyLength))] = Encoding.Unicode.GetString(item.Slice(valueOffset, valueLength));
        }

        if (!pairs.ContainsKey("parent_linkage"))
        {
            throw new VhdxFormatException($"{name}: the parent locator has no parent_linkage.");
        }

        return pairs;
    }

    public ValueTask DisposeAsync() => _source.DisposeAsync();
}
