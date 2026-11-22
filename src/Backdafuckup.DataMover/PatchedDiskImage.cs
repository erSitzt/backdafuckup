using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;

namespace Backdafuckup.DataMover;

/// <summary>
/// A disk image with some bytes replaced (a restore that adapts the restored system, e.g. the boot drivers of a computer
/// restored as a VM). Every reader of the image sees the patches; the restore point itself is not changed.
/// </summary>
public sealed class PatchedDiskImage : IDiskImageSource
{
    private readonly IDiskImageSource _inner;
    private readonly List<(long Offset, byte[] Data)> _patches;

    public PatchedDiskImage(IDiskImageSource inner, IEnumerable<(long Offset, byte[] Data)> patches)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _patches = [.. patches.Where(p => p.Data.Length > 0).OrderBy(p => p.Offset)];
        if (_patches.Any(p => p.Offset < 0 || p.Offset + p.Data.Length > inner.Capacity))
        {
            throw new ArgumentOutOfRangeException(nameof(patches), "A patch lies outside the disk.");
        }

        DataExtents = Union(inner.DataExtents, _patches.Select(p => new DiskExtent(p.Offset, p.Data.Length)));
    }

    public long Capacity => _inner.Capacity;

    public int ChunkSize => _inner.ChunkSize;

    public IReadOnlyList<DiskExtent> DataExtents { get; }

    public Stream OpenSequential(int prefetchChunks = 16, int workers = 8) => new PatchedStream(_inner.OpenSequential(prefetchChunks, workers), this);

    public async ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        await _inner.ReadAsync(offset, destination, cancellationToken).ConfigureAwait(false);
        Apply(offset, destination.Span);
    }

    /// <summary>Overlays the patches that touch [<paramref name="offset"/>, +length) onto <paramref name="data"/>.</summary>
    private void Apply(long offset, Span<byte> data)
    {
        var end = offset + data.Length;
        foreach (var (at, bytes) in _patches)
        {
            var from = Math.Max(offset, at);
            var to = Math.Min(end, at + bytes.Length);
            if (from < to)
            {
                bytes.AsSpan((int)(from - at), (int)(to - from)).CopyTo(data[(int)(from - offset)..]);
            }
        }
    }

    private static IReadOnlyList<DiskExtent> Union(IReadOnlyList<DiskExtent> extents, IEnumerable<DiskExtent> more)
    {
        var all = extents.Concat(more).OrderBy(e => e.Offset).ToList();
        var merged = new List<DiskExtent>();
        foreach (var extent in all)
        {
            if (merged.Count > 0 && extent.Offset <= merged[^1].Offset + merged[^1].Length)
            {
                var last = merged[^1];
                merged[^1] = new DiskExtent(last.Offset, Math.Max(last.Offset + last.Length, extent.Offset + extent.Length) - last.Offset);
            }
            else
            {
                merged.Add(extent);
            }
        }

        return merged;
    }

    /// <summary>The inner image's sequential stream with the patches overlaid as the bytes pass.</summary>
    private sealed class PatchedStream(Stream inner, PatchedDiskImage image) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => image.Capacity;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            image.Apply(_position, buffer[..read]);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            image.Apply(_position, buffer.Span[..read]);
            _position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
