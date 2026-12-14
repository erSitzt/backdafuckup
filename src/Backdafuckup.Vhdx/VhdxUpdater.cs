using System.Buffers.Binary;
using Backdafuckup.Core.DataMover;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Vhdx;

/// <summary>An existing VHDX file opened to read and write its bytes in place; others may only read it meanwhile.</summary>
public sealed class FileVhdxUpdate : IVhdxSource, IVhdxTarget
{
    private readonly SafeFileHandle _handle;

    private FileVhdxUpdate(SafeFileHandle handle, string path)
    {
        _handle = handle;
        Name = path;
    }

    public long Length => RandomAccess.GetLength(_handle);

    public string Name { get; }

    public static FileVhdxUpdate Open(string path) =>
        new(File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous | FileOptions.RandomAccess), path);

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var n = await RandomAccess.ReadAsync(_handle, destination[done..], offset + done, cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                destination.Span[done..].Clear();
                return;
            }

            done += n;
        }
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => RandomAccess.WriteAsync(_handle, data, offset, cancellationToken);

    public void SetLength(long length) => RandomAccess.SetLength(_handle, length);

    public ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        RandomAccess.FlushToDisk(_handle);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _handle.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Writes into an existing VHDX file in place ([MS-VHDX]): a quick rollback writes the restore point's data into the
/// VM's current file under a safety checkpoint. A present block is written where it is; any other block gets a new
/// payload block at the end of the file. In a differencing file a block the parent holds becomes partly present, its
/// sector bitmap marking the sectors written (the rest still come from the parent); elsewhere the sectors not written
/// read as zeros. Before the first write the header gets new file and data write GUIDs, as the format requires.
/// </summary>
/// <remarks>
/// The BAT and sector bitmaps are written by <see cref="FlushAsync"/>, after the data, without the file's log: a file
/// whose writing stopped part-way may be damaged, so it is written only where it can be thrown away (the safety
/// checkpoint is applied when the rollback fails). A file with a log not yet applied is refused. Thread-safe.
/// </remarks>
public sealed class VhdxUpdater : IDiskBlockWriter
{
    private const int BatPage = 4096;

    private readonly IVhdxSource _source;
    private readonly IVhdxTarget _target;
    private readonly ulong[] _bat;
    private readonly long _batOffset;
    private readonly long _nextHeaderOffset;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<long> _dirtyBatPages = [];
    private readonly Dictionary<long, byte[]> _bitmaps = [];
    private readonly HashSet<long> _dirtyBitmaps = [];
    private VhdxHeader _header;
    private bool _headerWritten;
    private long _length;
    private long _end;

    private VhdxUpdater(IVhdxSource source, IVhdxTarget target, VhdxFile file, ulong[] bat, long batOffset, long nextHeaderOffset)
    {
        _source = source;
        _target = target;
        _header = file.Header;
        _bat = bat;
        _batOffset = batOffset;
        _nextHeaderOffset = nextHeaderOffset;
        BlockSize = file.BlockSize;
        LogicalSectorSize = file.LogicalSectorSize;
        Capacity = file.VirtualSize;
        Differencing = file.HasParent;
        ChunkRatio = file.ChunkRatio;
        _length = source.Length;
        _end = (_length + VhdxFormat.Mb - 1) / VhdxFormat.Mb * VhdxFormat.Mb;
    }

    public string Name => _source.Name;

    public long Capacity { get; }

    public int BlockSize { get; }

    public int LogicalSectorSize { get; }

    public bool Differencing { get; }

    public long ChunkRatio { get; }

    public int MaxRequestBytes => 4 * 1024 * 1024;

    public int MaxConcurrentRequests => 8;

    /// <summary>Opens a file to write in place; <paramref name="source"/> and <paramref name="target"/> are the same file (disposed with the updater).</summary>
    public static async Task<VhdxUpdater> OpenAsync(IVhdxSource source, IVhdxTarget target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        // Parsed only; the file object is not disposed, which would close the shared source.
        var file = await VhdxFile.OpenAsync(source, cancellationToken).ConfigureAwait(false);
        if (file.Header.LogGuid != Guid.Empty || file.LogReplayed)
        {
            throw new VhdxFormatException($"{source.Name}: its log holds changes not yet applied to the file, so it is not written in place.");
        }

        var region = file.Regions.FirstOrDefault(r => r.Id == VhdxFormat.BatRegion)
            ?? throw new VhdxFormatException($"{source.Name} has no BAT region.");
        var entries = VhdxFormat.BatEntries(file.VirtualSize, file.BlockSize, file.LogicalSectorSize, file.HasParent);
        if (entries * 8 > region.Length)
        {
            throw new VhdxFormatException($"{source.Name}: the BAT region ({region.Length} bytes) is too small for {entries} entries.");
        }

        var raw = new byte[entries * 8];
        await source.ReadAsync(region.FileOffset, raw, cancellationToken).ConfigureAwait(false);
        var bat = new ulong[entries];
        for (var i = 0; i < bat.Length; i++)
        {
            bat[i] = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(i * 8));
        }

        // The header not current now is the one the next update goes to.
        var headers = new byte[2 * VhdxFormat.Kb64];
        await source.ReadAsync(VhdxFormat.Header1Offset, headers, cancellationToken).ConfigureAwait(false);
        var first = VhdxHeader.TryParse(headers.AsSpan(0, VhdxFormat.HeaderSize));
        var current = first is not null && first.SequenceNumber == file.Header.SequenceNumber ? VhdxFormat.Header1Offset : VhdxFormat.Header2Offset;
        return new VhdxUpdater(source, target, file, bat, region.FileOffset,
            current == VhdxFormat.Header1Offset ? VhdxFormat.Header2Offset : VhdxFormat.Header1Offset);
    }

    /// <summary>Opens a VHDX file of the local file system to write in place.</summary>
    public static async Task<VhdxUpdater> OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        var file = FileVhdxUpdate.Open(path);
        try
        {
            return await OpenAsync(file, file, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await file.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset + data.Length > Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"Write of {data.Length} bytes at {offset} is outside {Name} ({Capacity} bytes).");
        }

        if (offset % LogicalSectorSize != 0 || data.Length % LogicalSectorSize != 0)
        {
            throw new ArgumentException($"Write of {data.Length} bytes at {offset} into {Name} is not in whole sectors of {LogicalSectorSize} bytes.", nameof(data));
        }

        var done = 0;
        while (done < data.Length)
        {
            var position = offset + done;
            var block = position / BlockSize;
            var inBlock = (int)(position % BlockSize);
            var length = Math.Min(data.Length - done, BlockSize - inBlock);
            var fileOffset = await PlaceAsync(block, inBlock, length, cancellationToken).ConfigureAwait(false);
            await _target.WriteAsync(fileOffset + inBlock, data.Slice(done, length), cancellationToken).ConfigureAwait(false);
            done += length;
        }
    }

    /// <summary>Where block <paramref name="block"/> is in the file, after giving it a place and marking the sectors written.</summary>
    private async Task<long> PlaceAsync(long block, int inBlock, int length, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_headerWritten)
            {
                // [MS-VHDX] 2.2.2: new FileWriteGuid and DataWriteGuid before the first change, in the header not current.
                var next = _header with { SequenceNumber = _header.SequenceNumber + 1, FileWriteGuid = Guid.NewGuid(), DataWriteGuid = Guid.NewGuid() };
                await _target.WriteAsync(_nextHeaderOffset, next.ToBytes(), cancellationToken).ConfigureAwait(false);
                await _target.FlushAsync(cancellationToken).ConfigureAwait(false);
                _header = next;
                _headerWritten = true;
            }

            var index = VhdxFormat.PayloadIndex(block, ChunkRatio);
            var entry = _bat[index];
            switch (VhdxFormat.State(entry))
            {
                case VhdxFormat.PayloadFullyPresent:
                    return VhdxFormat.FileOffset(entry);
                case VhdxFormat.PayloadPartiallyPresent when Differencing:
                    await MarkSectorsAsync(block, inBlock, length, cancellationToken).ConfigureAwait(false);
                    return VhdxFormat.FileOffset(entry);
                case VhdxFormat.PayloadPartiallyPresent:
                    throw new VhdxFormatException($"{Name}: block {block} is partly present, but the file has no parent.");
                default:
                    // Only a block the parent holds keeps its other sectors there; a new block reads as zeros elsewhere.
                    var partly = Differencing && VhdxFormat.State(entry) == VhdxFormat.PayloadNotPresent && length < BlockSize;
                    var placed = _end;
                    _end += BlockSize;
                    _bat[index] = VhdxFormat.BatEntry(partly ? VhdxFormat.PayloadPartiallyPresent : VhdxFormat.PayloadFullyPresent, placed);
                    _dirtyBatPages.Add(index * 8 / BatPage);
                    if (partly)
                    {
                        await MarkSectorsAsync(block, inBlock, length, cancellationToken).ConfigureAwait(false);
                    }

                    return placed;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sets the bits of the sectors written in the sector bitmap of the block's chunk (placed at the end of the file when it has none).</summary>
    private async Task MarkSectorsAsync(long block, int inBlock, int length, CancellationToken cancellationToken)
    {
        var chunk = block / ChunkRatio;
        if (!_bitmaps.TryGetValue(chunk, out var bitmap))
        {
            bitmap = new byte[VhdxFormat.Mb];
            var index = VhdxFormat.BitmapIndex(chunk, ChunkRatio);
            if (VhdxFormat.State(_bat[index]) == VhdxFormat.BitmapPresent)
            {
                await _source.ReadAsync(VhdxFormat.FileOffset(_bat[index]), bitmap, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _bat[index] = VhdxFormat.BatEntry(VhdxFormat.BitmapPresent, _end);
                _end += VhdxFormat.Mb;
                _dirtyBatPages.Add(index * 8 / BatPage);
            }

            _bitmaps[chunk] = bitmap;
        }

        var sectorsPerBlock = BlockSize / LogicalSectorSize;
        var first = block % ChunkRatio * sectorsPerBlock + inBlock / LogicalSectorSize;
        for (var sector = first; sector < first + length / LogicalSectorSize; sector++)
        {
            bitmap[sector / 8] |= (byte)(1 << (int)(sector % 8));
        }

        _dirtyBitmaps.Add(chunk);
    }

    /// <summary>Makes the data durable, then writes the changed sector bitmaps and BAT entries, then makes those durable.</summary>
    public async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_end > _length)
            {
                _target.SetLength(_end);
                _length = _end;
            }

            await _target.FlushAsync(cancellationToken).ConfigureAwait(false);
            foreach (var chunk in _dirtyBitmaps)
            {
                var entry = _bat[VhdxFormat.BitmapIndex(chunk, ChunkRatio)];
                await _target.WriteAsync(VhdxFormat.FileOffset(entry), _bitmaps[chunk], cancellationToken).ConfigureAwait(false);
            }

            foreach (var page in _dirtyBatPages)
            {
                var first = page * BatPage / 8;
                var count = (int)Math.Min(BatPage / 8, _bat.LongLength - first);
                var bytes = new byte[count * 8];
                for (var i = 0; i < count; i++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), _bat[first + i]);
                }

                await _target.WriteAsync(_batOffset + page * BatPage, bytes, cancellationToken).ConfigureAwait(false);
            }

            _dirtyBitmaps.Clear();
            _dirtyBatPages.Clear();
            await _target.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _target.DisposeAsync().ConfigureAwait(false);
        if (!ReferenceEquals(_source, _target))
        {
            await _source.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }
}
