using System.Buffers.Binary;
using DiskAccessLibrary;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Proxy.HyperV;

/// <summary>The base of an instant disk: the restore point's disk, read from the backup server on demand.</summary>
public interface IInstantBase : IAsyncDisposable
{
    long Size { get; }

    /// <summary>False once the connection broke; the disk then waits for a new base.</summary>
    bool Usable { get; }

    ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>
/// A disk of an instant recovery on a Hyper-V host: reads come from the restore point (<see cref="IInstantBase"/>), writes
/// go to an overlay next to the VM, in blocks of 64 KiB. The overlay survives a restart of the agent or the host: its data
/// file is written through, and each new block is recorded in an append-only map journal only after its data is on disk.
/// So after a crash the disk is what the guest last wrote, as far as the guest's own writes completed. The restore point
/// never changes. While the base is gone (the server restarts, the tunnel broke) reads of blocks not in the overlay wait
/// for a new one, and fail as medium errors (<see cref="IOException"/>) after <see cref="BaseWait"/>.
/// </summary>
public sealed class InstantDisk : Disk, IDisposable
{
    public const int Block = 64 * 1024;
    private const int Record = 16;

    private readonly string _dataPath;
    private readonly string _mapPath;
    private readonly SafeFileHandle _data;
    private readonly FileStream _journal;
    private readonly Dictionary<long, long> _map = [];
    private readonly Lock _gate = new();
    private TaskCompletionSource<IInstantBase> _base = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HashSet<long>? _dirty;
    private long _end;
    private long _fetched;
    private int _disposed;

    private readonly int _sector;

    private InstantDisk(string dataPath, string mapPath, long size, int sector, SafeFileHandle data, FileStream journal)
    {
        _sector = sector;
        _dataPath = dataPath;
        _mapPath = mapPath;
        _data = data;
        _journal = journal;
        Size = size;
    }

    /// <summary>How long a read of a block that is not in the overlay waits for a base.</summary>
    public static TimeSpan BaseWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The logical sector size the guest sees (512, or 4096 for a 4Kn disk): as the backed-up disk had it.</summary>
    public override int BytesPerSector => _sector;

    public override long Size { get; }

    /// <summary>Bytes read from the restore point so far.</summary>
    public long FetchedBytes => Interlocked.Read(ref _fetched);

    public long OverlayBytes
    {
        get
        {
            lock (_gate)
            {
                return (long)_map.Count * Block;
            }
        }
    }

    /// <summary>A base is set and usable.</summary>
    public bool HasBase => _base.Task.IsCompletedSuccessfully && _base.Task.Result.Usable;

    /// <summary>
    /// Opens the overlay <paramref name="name"/> in <paramref name="folder"/> (<c>name.overlay</c> and <c>name.map</c>), or
    /// creates it. A journal record cut short by a crash is dropped; so is a record that points past the data file.
    /// </summary>
    public static InstantDisk Open(string folder, string name, long size, int sectorSize = 512)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        if (sectorSize is not (512 or 4096))
        {
            throw new ArgumentException($"An instant disk has 512 or 4096-byte sectors, not {sectorSize}.", nameof(sectorSize));
        }

        if (size % sectorSize != 0)
        {
            throw new ArgumentException($"An instant disk is whole sectors of {sectorSize} bytes; {size} bytes are not.", nameof(size));
        }

        Directory.CreateDirectory(folder);
        var dataPath = Path.Combine(folder, name + ".overlay");
        var mapPath = Path.Combine(folder, name + ".map");
        var data = File.OpenHandle(dataPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, FileOptions.WriteThrough | FileOptions.RandomAccess);
        FileStream? journal = null;
        try
        {
            journal = new FileStream(mapPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
            var disk = new InstantDisk(dataPath, mapPath, size, sectorSize, data, journal);
            disk.Replay();
            return disk;
        }
        catch
        {
            journal?.Dispose();
            data.Dispose();
            throw;
        }
    }

    private void Replay()
    {
        var length = RandomAccess.GetLength(_data);
        var blocks = Size / Block + (Size % Block == 0 ? 0 : 1);
        var whole = _journal.Length / Record * Record;
        var record = new byte[Record];
        _journal.Position = 0;
        long kept = 0;
        while (_journal.Position < whole)
        {
            _journal.ReadExactly(record);
            var block = BinaryPrimitives.ReadInt64LittleEndian(record);
            var offset = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(8));
            if (block < 0 || block >= blocks || offset < 0 || offset % Block != 0 || offset + Block > length)
            {
                break;
            }

            _map[block] = offset;
            _end = Math.Max(_end, offset + Block);
            kept += Record;
        }

        _journal.SetLength(kept);
        _journal.Position = kept;
    }

    /// <summary>Sets the base (a new connection to the restore point); reads that wait for one go on.</summary>
    public void SetBase(IInstantBase source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Size != Size)
        {
            throw new InvalidDataException($"The restore point's disk is {source.Size} bytes, the instant disk {Size}.");
        }

        lock (_gate)
        {
            if (!_base.TrySetResult(source))
            {
                _base = new TaskCompletionSource<IInstantBase>(TaskCreationOptions.RunContinuationsAsynchronously);
                _base.SetResult(source);
            }
        }
    }

    /// <summary>Drops the base (its connection broke); reads of blocks not in the overlay wait for the next one.</summary>
    public IInstantBase? DropBase()
    {
        lock (_gate)
        {
            if (!_base.Task.IsCompletedSuccessfully)
            {
                return null;
            }

            var old = _base.Task.Result;
            _base = new TaskCompletionSource<IInstantBase>(TaskCreationOptions.RunContinuationsAsynchronously);
            return old;
        }
    }

    /// <summary>From now on the blocks written are remembered (for the last pass of a move); a mark before is replaced.</summary>
    public void Mark()
    {
        lock (_gate)
        {
            _dirty = [];
        }
    }

    /// <summary>The blocks in the overlay (written by the VM), sorted.</summary>
    public IReadOnlyList<long> OverlayBlocks()
    {
        lock (_gate)
        {
            return [.. _map.Keys.Order()];
        }
    }

    /// <summary>The blocks written since <see cref="Mark"/> (sorted), and the marking goes on with an empty set.</summary>
    public IReadOnlyList<long> TakeDirty()
    {
        lock (_gate)
        {
            var dirty = _dirty is null ? [] : _dirty.Order().ToList();
            _dirty = _dirty is null ? null : [];
            return dirty;
        }
    }

    public override byte[] ReadSectors(long sectorIndex, int sectorCount)
    {
        var (offset, length) = Range(sectorIndex, sectorCount);
        var buffer = new byte[length];
        try
        {
            ReadAsync(offset, buffer, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not IOException)
        {
            throw new IOException($"Reading {length} bytes at {offset} failed: {ex.Message}", ex);
        }

        return buffer;
    }

    public override void WriteSectors(long sectorIndex, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length % _sector != 0)
        {
            throw new IOException($"A write of {data.Length} bytes is not whole sectors.");
        }

        var (offset, _) = Range(sectorIndex, data.Length / _sector);
        try
        {
            WriteAsync(offset, data, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not IOException)
        {
            throw new IOException($"Writing {data.Length} bytes at {offset} failed: {ex.Message}", ex);
        }
    }

    /// <summary>Reads what the guest sees: the overlay where it wrote, else the restore point.</summary>
    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        Check(offset, destination.Length);
        var done = 0;
        while (done < destination.Length)
        {
            var position = offset + done;
            var block = position / Block;
            var inner = (int)(position % Block);
            var take = Math.Min(destination.Length - done, Block - inner);
            var part = destination.Slice(done, take);
            if (!TryReadOverlay(block, inner, part.Span))
            {
                await ReadBaseAsync(position, part, cancellationToken).ConfigureAwait(false);

                // Written meanwhile (the base read ran outside the lock): the overlay is newer.
                TryReadOverlay(block, inner, part.Span);
            }

            done += take;
        }
    }

    /// <summary>Writes into the overlay; a block written for the first time is completed from the restore point.</summary>
    public async ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        Check(offset, data.Length);
        var done = 0;
        while (done < data.Length)
        {
            var position = offset + done;
            var block = position / Block;
            var inner = (int)(position % Block);
            var take = Math.Min(data.Length - done, Block - inner);
            var part = data.Slice(done, take);
            if (!TryWriteOverlay(block, inner, part.Span))
            {
                var full = new byte[Block];
                var start = block * Block;
                var valid = (int)Math.Min(Block, Size - start);
                if (take < valid)
                {
                    await ReadBaseAsync(start, full.AsMemory(0, valid), cancellationToken).ConfigureAwait(false);
                }

                part.Span.CopyTo(full.AsSpan(inner));
                Allocate(block, full, inner, part.Span);
            }

            done += take;
        }
    }

    private bool TryReadOverlay(long block, int inner, Span<byte> destination)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(block, out var at))
            {
                return false;
            }

            RandomAccess.Read(_data, destination, at + inner);
            return true;
        }
    }

    private bool TryWriteOverlay(long block, int inner, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (!_map.TryGetValue(block, out var at))
            {
                return false;
            }

            RandomAccess.Write(_data, data, at + inner);
            _dirty?.Add(block);
            return true;
        }
    }

    /// <summary>A new block: its data first (written through), then its journal record; a write since the base read wins.</summary>
    private void Allocate(long block, byte[] full, int inner, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(block, out var existing))
            {
                RandomAccess.Write(_data, data, existing + inner);
            }
            else
            {
                var at = _end;
                RandomAccess.Write(_data, full, at);
                Span<byte> record = stackalloc byte[Record];
                BinaryPrimitives.WriteInt64LittleEndian(record, block);
                BinaryPrimitives.WriteInt64LittleEndian(record[8..], at);
                _journal.Write(record);
                _journal.Flush(flushToDisk: true);
                _map[block] = at;
                _end = at + Block;
            }

            _dirty?.Add(block);
        }
    }

    private async ValueTask ReadBaseAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        while (true)
        {
            Task<IInstantBase> pending;
            lock (_gate)
            {
                pending = _base.Task;
            }

            var left = BaseWait - (DateTime.UtcNow - started);
            IInstantBase source;
            try
            {
                source = await pending.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new IOException($"The restore point's data at {offset} is not reachable: no connection to the backup server for {BaseWait.TotalSeconds:0} s.");
            }

            if (!source.Usable)
            {
                DropIf(source);
                continue;
            }

            try
            {
                await source.ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);
                Interlocked.Add(ref _fetched, destination.Length);
                return;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
            {
                if (source.Usable)
                {
                    throw new IOException($"Reading the restore point's data at {offset} failed: {ex.Message}", ex);
                }

                // The connection broke: wait for the next base.
                DropIf(source);
            }
        }
    }

    private void DropIf(IInstantBase source)
    {
        lock (_gate)
        {
            if (_base.Task.IsCompletedSuccessfully && ReferenceEquals(_base.Task.Result, source))
            {
                _base = new TaskCompletionSource<IInstantBase>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private (long Offset, int Length) Range(long sectorIndex, int sectorCount)
    {
        var offset = sectorIndex * _sector;
        var length = (long)sectorCount * _sector;
        if (sectorIndex < 0 || sectorCount < 0 || offset + length > Size || length > int.MaxValue)
        {
            throw new IOException($"Sectors {sectorIndex}+{sectorCount} are outside the disk ({Size} bytes).");
        }

        return (offset, (int)length);
    }

    private void Check(long offset, int length)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0 || length < 0 || offset + length > Size)
        {
            throw new IOException($"{length} bytes at {offset} are outside the disk ({Size} bytes).");
        }
    }

    /// <summary>Closes the overlay; it stays on disk for the next start.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_gate)
        {
            _journal.Dispose();
            _data.Dispose();
        }
    }

    /// <summary>Closes the overlay and deletes its files (the instant recovery ended).</summary>
    public void Delete()
    {
        Dispose();
        File.Delete(_dataPath);
        File.Delete(_mapPath);
    }
}
