using System.Buffers.Binary;
using System.Text;
using Backdafuckup.Core.DataMover;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Vhdx;

/// <summary>Where a <see cref="VhdxWriter"/> writes: random writes into one new file. Bytes never written read as zeros.</summary>
public interface IVhdxTarget : IAsyncDisposable
{
    string Name { get; }

    ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>Sets the file's length (growing it with zeros).</summary>
    void SetLength(long length);

    ValueTask FlushAsync(CancellationToken cancellationToken);
}

/// <summary>A new file on disk; refuses to overwrite one that exists.</summary>
public sealed class FileVhdxTarget : IVhdxTarget
{
    private readonly SafeFileHandle _handle;

    private FileVhdxTarget(SafeFileHandle handle, string path)
    {
        _handle = handle;
        Name = path;
    }

    public string Name { get; }

    public static FileVhdxTarget Create(string path) =>
        new(File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous), path);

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

/// <summary>A file in memory (tests).</summary>
public sealed class MemoryVhdxTarget(string name = "memory") : IVhdxTarget
{
    private readonly MemoryStream _stream = new();

    public string Name => name;

    public byte[] ToArray()
    {
        lock (_stream)
        {
            return _stream.ToArray();
        }
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        lock (_stream)
        {
            _stream.Position = offset;
            _stream.Write(data.Span);
        }

        return ValueTask.CompletedTask;
    }

    public void SetLength(long length)
    {
        lock (_stream)
        {
            _stream.SetLength(length);
        }
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>The shape of a new disk.</summary>
/// <param name="VirtualSize">The disk's size in bytes; a multiple of <paramref name="LogicalSectorSize"/>.</param>
/// <param name="VirtualDiskId">The disk id Hyper-V sees; a new disk gets a new one.</param>
/// <param name="BlockSize">The payload block size (2 MiB: little waste for sparse disks).</param>
public sealed record VhdxCreateOptions(long VirtualSize, Guid VirtualDiskId, int BlockSize = 2 * 1024 * 1024, int LogicalSectorSize = 512, int PhysicalSectorSize = 4096);

/// <summary>
/// Writes a new dynamic VHDX file ([MS-VHDX]) from random writes: a payload block is placed at the end of the file when
/// data that is not all zeros first reaches it; blocks never written stay "not present" and read as zeros. The header
/// section, the empty log, the metadata region and the BAT are written by <see cref="CompleteAsync"/>, headers last, so
/// a file whose writing stopped part-way is never a valid VHDX. Thread-safe.
/// </summary>
/// <remarks>
/// Layout: header section (0–1 MB), log (1–2 MB, empty), metadata region (2–3 MB), BAT (from 3 MB, rounded up to 1 MB),
/// then the payload blocks.
/// </remarks>
public sealed class VhdxWriter : IDiskBlockWriter
{
    public const long LogOffset = VhdxFormat.Mb, MetadataOffset = 2 * VhdxFormat.Mb, BatOffset = 3 * VhdxFormat.Mb;
    private const uint LogLength = (uint)VhdxFormat.Mb, MetadataLength = (uint)VhdxFormat.Mb;

    private readonly IVhdxTarget _target;
    private readonly VhdxCreateOptions _options;
    private readonly long[] _blockOffsets;
    private readonly long _chunkRatio;
    private readonly long _batLength;
    private readonly object _gate = new();
    private long _end;
    private bool _completed;

    private VhdxWriter(IVhdxTarget target, VhdxCreateOptions options)
    {
        _target = target;
        _options = options;
        _chunkRatio = VhdxFormat.ChunkRatio(options.LogicalSectorSize, options.BlockSize);
        _blockOffsets = new long[(options.VirtualSize + options.BlockSize - 1) / options.BlockSize];
        var entries = VhdxFormat.BatEntries(options.VirtualSize, options.BlockSize, options.LogicalSectorSize, differencing: false);
        _batLength = (entries * 8 + VhdxFormat.Mb - 1) / VhdxFormat.Mb * VhdxFormat.Mb;
        _end = BatOffset + _batLength;
    }

    public long Capacity => _options.VirtualSize;

    public int MaxRequestBytes => 4 * 1024 * 1024;

    public int MaxConcurrentRequests => 8;

    /// <summary>How many payload blocks hold data so far.</summary>
    public int AllocatedBlocks
    {
        get
        {
            lock (_gate)
            {
                return _blockOffsets.Count(o => o != 0);
            }
        }
    }

    public static VhdxWriter Create(IVhdxTarget target, VhdxCreateOptions options)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(options);
        if (options.LogicalSectorSize is not (512 or 4096) || options.PhysicalSectorSize is not (512 or 4096))
        {
            throw new ArgumentException($"Sector sizes must be 512 or 4096, not {options.LogicalSectorSize}/{options.PhysicalSectorSize}.", nameof(options));
        }

        if (options.BlockSize < VhdxFormat.Mb || options.BlockSize > 256 * VhdxFormat.Mb || (options.BlockSize & (options.BlockSize - 1)) != 0)
        {
            throw new ArgumentException($"The block size {options.BlockSize} is not a power of two between 1 MB and 256 MB.", nameof(options));
        }

        if (options.VirtualSize <= 0 || options.VirtualSize % options.LogicalSectorSize != 0 || options.VirtualSize > 64L << 40)
        {
            throw new ArgumentException($"The size {options.VirtualSize} is not a positive multiple of {options.LogicalSectorSize} up to 64 TB.", nameof(options));
        }

        return new VhdxWriter(target, options);
    }

    public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (offset < 0 || offset + data.Length > Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), $"Write of {data.Length} bytes at {offset} is outside the disk ({Capacity} bytes).");
        }

        var done = 0;
        while (done < data.Length)
        {
            var position = offset + done;
            var block = position / _options.BlockSize;
            var inBlock = position % _options.BlockSize;
            var length = (int)Math.Min(data.Length - done, _options.BlockSize - inBlock);
            var piece = data.Slice(done, length);
            long fileOffset;
            lock (_gate)
            {
                if (_completed)
                {
                    throw new InvalidOperationException($"{_target.Name} is complete; no more writes.");
                }

                fileOffset = _blockOffsets[block];
                if (fileOffset == 0 && !piece.Span.ContainsAnyExcept((byte)0))
                {
                    fileOffset = -1;
                }
                else if (fileOffset == 0)
                {
                    fileOffset = _end;
                    _blockOffsets[block] = fileOffset;
                    _end += _options.BlockSize;
                }
            }

            if (fileOffset > 0)
            {
                await _target.WriteAsync(fileOffset + inBlock, piece, cancellationToken).ConfigureAwait(false);
            }

            done += length;
        }
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken) => _target.FlushAsync(cancellationToken);

    /// <summary>Writes the BAT, the metadata, the region tables and the headers, sizes the file and flushes it.</summary>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        long end;
        long[] offsets;
        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            end = _end;
            offsets = (long[])_blockOffsets.Clone();
        }

        _target.SetLength(end);
        var bat = new byte[_batLength];
        for (long block = 0; block < offsets.LongLength; block++)
        {
            if (offsets[block] != 0)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bat.AsSpan((int)(VhdxFormat.PayloadIndex(block, _chunkRatio) * 8)),
                    VhdxFormat.BatEntry(VhdxFormat.PayloadFullyPresent, offsets[block]));
            }
        }

        await _target.WriteAsync(BatOffset, bat, cancellationToken).ConfigureAwait(false);
        await _target.WriteAsync(MetadataOffset, Metadata(), cancellationToken).ConfigureAwait(false);
        await _target.WriteAsync(LogOffset, new byte[LogLength], cancellationToken).ConfigureAwait(false);

        var section = new byte[VhdxFormat.HeaderSectionSize];
        "vhdxfile"u8.CopyTo(section);
        Encoding.Unicode.GetBytes("backdafuckup").CopyTo(section.AsSpan(8));
        var regions = RegionTable();
        regions.CopyTo(section.AsSpan((int)VhdxFormat.RegionTable1Offset));
        regions.CopyTo(section.AsSpan((int)VhdxFormat.RegionTable2Offset));
        await _target.WriteAsync(0, section, cancellationToken).ConfigureAwait(false);
        await _target.FlushAsync(cancellationToken).ConfigureAwait(false);

        var fileWrite = Guid.NewGuid();
        var dataWrite = Guid.NewGuid();
        var header1 = new VhdxHeader(1, fileWrite, dataWrite, Guid.Empty, 0, 1, LogLength, LogOffset);
        await _target.WriteAsync(VhdxFormat.Header1Offset, header1.ToBytes(), cancellationToken).ConfigureAwait(false);
        await _target.WriteAsync(VhdxFormat.Header2Offset, (header1 with { SequenceNumber = 2 }).ToBytes(), cancellationToken).ConfigureAwait(false);
        await _target.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private byte[] RegionTable()
    {
        var table = new byte[VhdxFormat.Kb64];
        var span = table.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span, VhdxFormat.RegionSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(span[8..], 2);
        static void Entry(byte[] table, int index, Guid id, long offset, long length)
        {
            var e = table.AsSpan(16 + index * 32, 32);
            VhdxFormat.WriteGuid(e, id);
            BinaryPrimitives.WriteUInt64LittleEndian(e[16..], (ulong)offset);
            BinaryPrimitives.WriteUInt32LittleEndian(e[24..], (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(e[28..], 1);
        }

        Entry(table, 0, VhdxFormat.BatRegion, BatOffset, _batLength);
        Entry(table, 1, VhdxFormat.MetadataRegion, MetadataOffset, MetadataLength);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], VhdxFormat.Crc32C(span));
        return table;
    }

    private byte[] Metadata()
    {
        var region = new byte[MetadataLength];
        var span = region.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(span, VhdxFormat.MetadataSignature);
        var items = new (Guid Id, byte[] Data, uint Flags)[]
        {
            (VhdxFormat.FileParametersItem, Le32Pair((uint)_options.BlockSize, 0), 4),
            (VhdxFormat.VirtualDiskSizeItem, BitConverter.GetBytes((ulong)_options.VirtualSize), 6),
            (VhdxFormat.VirtualDiskIdItem, _options.VirtualDiskId.ToByteArray(), 6),
            (VhdxFormat.LogicalSectorSizeItem, BitConverter.GetBytes((uint)_options.LogicalSectorSize), 6),
            (VhdxFormat.PhysicalSectorSizeItem, BitConverter.GetBytes((uint)_options.PhysicalSectorSize), 6),
        };
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)items.Length);
        var offset = VhdxFormat.Kb64;
        for (var i = 0; i < items.Length; i++)
        {
            var e = span.Slice(32 + i * 32, 32);
            VhdxFormat.WriteGuid(e, items[i].Id);
            BinaryPrimitives.WriteUInt32LittleEndian(e[16..], (uint)offset);
            BinaryPrimitives.WriteUInt32LittleEndian(e[20..], (uint)items[i].Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(e[24..], items[i].Flags);
            items[i].Data.CopyTo(span[offset..]);
            offset += items[i].Data.Length;
        }

        return region;
    }

    private static byte[] Le32Pair(uint a, uint b)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, a);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), b);
        return bytes;
    }

    public ValueTask DisposeAsync() => _target.DisposeAsync();
}
