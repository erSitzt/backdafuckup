using Backdafuckup.Proxy.HyperV;

namespace Backdafuckup.Proxy.Tests;

/// <summary>The instant disk of a Hyper-V instant recovery: overlay over the restore point, kept across restarts.</summary>
public sealed class InstantDiskTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("instant-disk-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private sealed class MemoryBase(byte[] content) : IInstantBase
    {
        public long Size => content.LongLength;

        public bool Usable { get; set; } = true;

        public int Reads;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (!Usable)
            {
                throw new IOException("the tunnel broke");
            }

            Interlocked.Increment(ref Reads);
            content.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] Content(int size, int seed)
    {
        var content = new byte[size];
        new Random(seed).NextBytes(content);
        return content;
    }

    [Fact]
    public async Task Writes_land_in_the_overlay_completed_from_the_restore_point_and_survive_a_reopen_without_the_base()
    {
        const int size = 3 * InstantDisk.Block + 4096; // a short last block
        var content = Content(size, 1);
        var expected = (byte[])content.Clone();
        using (var disk = InstantDisk.Open(_folder, "disk0", size))
        {
            disk.SetBase(new MemoryBase(content));
            Assert.Equal(content.AsSpan(100, 5000).ToArray(), disk.ReadSectors(0, 20).AsSpan(100, 5000).ToArray());

            // A partial write: the rest of its block comes from the restore point.
            var data = Content(1024, 2);
            disk.WriteSectors(130, data);
            data.CopyTo(expected, 130 * 512);

            // Across two blocks, and into the short last block.
            var across = Content(8192, 3);
            await disk.WriteAsync(InstantDisk.Block - 4096, across, Ct);
            across.CopyTo(expected, InstantDisk.Block - 4096);
            var last = Content(512, 4);
            await disk.WriteAsync(size - 512, last, Ct);
            last.CopyTo(expected, size - 512);

            // Overwrites of a block in the overlay stay in place.
            var again = Content(512, 5);
            disk.WriteSectors(131, again);
            again.CopyTo(expected, 131 * 512);
            Assert.Equal(3L * InstantDisk.Block, disk.OverlayBytes);

            var all = new byte[size];
            await disk.ReadAsync(0, all, Ct);
            Assert.Equal(expected, all);
        }

        // Reopened, without a base: the written blocks are there; others wait for the base and then fail.
        InstantDisk.BaseWait = TimeSpan.FromMilliseconds(200);
        using (var disk = InstantDisk.Open(_folder, "disk0", size))
        {
            Assert.Equal(3L * InstantDisk.Block, disk.OverlayBytes);
            var first = new byte[InstantDisk.Block];
            await disk.ReadAsync(0, first, Ct);
            Assert.Equal(expected.AsSpan(0, InstantDisk.Block).ToArray(), first);
            Assert.Throws<IOException>(() => disk.ReadSectors(2 * InstantDisk.Block / 512, 1));

            disk.SetBase(new MemoryBase(content));
            var all = new byte[size];
            await disk.ReadAsync(0, all, Ct);
            Assert.Equal(expected, all);
        }
    }

    [Fact]
    public async Task A_journal_record_cut_short_or_pointing_past_the_data_is_dropped()
    {
        const int size = 4 * InstantDisk.Block;
        var content = Content(size, 6);
        using (var disk = InstantDisk.Open(_folder, "disk1", size))
        {
            disk.SetBase(new MemoryBase(content));
            await disk.WriteAsync(0, new byte[512], Ct);
            await disk.WriteAsync(2L * InstantDisk.Block, new byte[512], Ct);
        }

        // A crash while a record was written: half a record, and a record of a block whose data never arrived.
        await using (var journal = new FileStream(Path.Combine(_folder, "disk1.map"), FileMode.Append))
        {
            var record = new byte[16];
            BitConverter.GetBytes(3L).CopyTo(record, 0);
            BitConverter.GetBytes(2L * InstantDisk.Block).CopyTo(record, 8);
            journal.Write(record);
            journal.Write(new byte[7]);
        }

        using (var disk = InstantDisk.Open(_folder, "disk1", size))
        {
            Assert.Equal(2L * InstantDisk.Block, disk.OverlayBytes);
            Assert.Equal(32L, new FileInfo(Path.Combine(_folder, "disk1.map")).Length);
            disk.SetBase(new MemoryBase(content));
            var block3 = new byte[InstantDisk.Block];
            await disk.ReadAsync(3L * InstantDisk.Block, block3, Ct);
            Assert.Equal(content.AsSpan(3 * InstantDisk.Block, InstantDisk.Block).ToArray(), block3);
        }
    }

    [Fact]
    public async Task A_broken_base_makes_reads_wait_for_the_next_and_marked_writes_are_listed_for_the_move()
    {
        const int size = 8 * InstantDisk.Block;
        var content = Content(size, 7);
        InstantDisk.BaseWait = TimeSpan.FromSeconds(10);
        using var disk = InstantDisk.Open(_folder, "disk2", size);
        var broken = new MemoryBase(content) { Usable = false };
        disk.SetBase(broken);
        Assert.False(disk.HasBase);

        var read = new byte[4096];
        var waiting = disk.ReadAsync(5L * InstantDisk.Block, read, Ct).AsTask();
        await Task.Delay(100, Ct);
        Assert.False(waiting.IsCompleted);
        disk.SetBase(new MemoryBase(content));
        await waiting;
        Assert.Equal(content.AsSpan(5 * InstantDisk.Block, 4096).ToArray(), read);
        Assert.Equal(4096, disk.FetchedBytes);

        await disk.WriteAsync(0, new byte[512], Ct);
        disk.Mark();
        await disk.WriteAsync(6L * InstantDisk.Block, new byte[512], Ct);
        await disk.WriteAsync(0, new byte[512], Ct);
        await disk.WriteAsync(InstantDisk.Block + 512, new byte[1024], Ct);
        Assert.Equal([0L, 1L, 6L], disk.TakeDirty());
        Assert.Empty(disk.TakeDirty());

        disk.Delete();
        Assert.Empty(Directory.GetFiles(_folder));
    }
}
