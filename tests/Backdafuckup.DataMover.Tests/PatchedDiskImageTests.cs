using Backdafuckup.Core.DataMover;
using Backdafuckup.Core.Extents;

namespace Backdafuckup.DataMover.Tests;

/// <summary>A disk image with patches: random reads and the sequential stream both see them; the extents cover them.</summary>
[Trait("Category", "Unit")]
public sealed class PatchedDiskImageTests
{
    [Fact]
    public async Task Patches_show_in_random_and_sequential_reads()
    {
        var content = new byte[3 << 20];
        new Random(5).NextBytes(content.AsSpan(0, 1 << 20));
        var inner = new MemoryImage(content, [new DiskExtent(0, 1 << 20)]);
        var patched = new PatchedDiskImage(inner, [((1 << 20) - 2, new byte[] { 1, 2, 3, 4 }), (2L << 20, new byte[] { 9 })]);

        var expected = (byte[])content.Clone();
        expected[(1 << 20) - 2] = 1;
        expected[(1 << 20) - 1] = 2;
        expected[1 << 20] = 3;
        expected[(1 << 20) + 1] = 4;
        expected[2 << 20] = 9;

        var random = new byte[16];
        await patched.ReadAsync((1 << 20) - 8, random, TestContext.Current.CancellationToken);
        Assert.Equal(expected.AsSpan((1 << 20) - 8, 16).ToArray(), random);

        using var stream = patched.OpenSequential();
        using var copy = new MemoryStream();
        var buffer = new byte[100_000]; // reads that end inside a patch
        int read;
        while ((read = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken)) > 0)
        {
            copy.Write(buffer, 0, read);
        }

        Assert.Equal(expected, copy.ToArray());
        Assert.Equal([new DiskExtent(0, (1 << 20) + 2), new DiskExtent(2L << 20, 1)], patched.DataExtents);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PatchedDiskImage(inner, [(content.Length - 1, new byte[] { 1, 2 })]));
    }

    private sealed class MemoryImage(byte[] content, IReadOnlyList<DiskExtent> extents) : IDiskImageSource
    {
        public long Capacity => content.Length;

        public int ChunkSize => 1 << 20;

        public IReadOnlyList<DiskExtent> DataExtents => extents;

        public Stream OpenSequential(int prefetchChunks = 16, int workers = 8) => new MemoryStream(content, writable: false);

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            content.AsSpan((int)offset, destination.Length).CopyTo(destination.Span);
            return ValueTask.CompletedTask;
        }
    }
}
