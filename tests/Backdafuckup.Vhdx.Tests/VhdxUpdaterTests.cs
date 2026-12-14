using Backdafuckup.Vhdx;

namespace Backdafuckup.Vhdx.Tests;

/// <summary>Writing into an existing VHDX in place, as a quick rollback does into the VM's current file.</summary>
public sealed class VhdxUpdaterTests : IDisposable
{
    private const int Mb = (int)VhdxFormat.Mb;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vhdx-updater-" + Guid.NewGuid().ToString("N"));

    public VhdxUpdaterTests() => Directory.CreateDirectory(_folder);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task A_dynamic_file_is_written_where_its_blocks_are_and_gets_new_blocks_elsewhere_that_read_as_zeros_around_the_data()
    {
        var data = Random(2 * Mb, 1);
        var file = new VhdxImageBuilder { VirtualSize = 8 * Mb };
        file.Blocks[0] = (VhdxFormat.PayloadFullyPresent, data[..Mb], null);
        file.Blocks[1] = (VhdxFormat.PayloadFullyPresent, data[Mb..], null);
        file.Blocks[3] = (VhdxFormat.PayloadZero, null, null);
        var path = Write("disk.vhdx", file.Build());
        var before = await HeaderAsync(path);
        var expected = new byte[8 * Mb];
        data.CopyTo(expected, 0);

        var writes = new (long Offset, byte[] Data)[]
        {
            (Mb / 2, Random(4096, 2)),            // inside a present block
            (Mb + Mb / 2, Random(Mb, 3)),         // the second half of block 1 and the first half of block 2 (new)
            (3 * Mb, Random(512, 4)),             // a zero block
            (8 * Mb - 512, Random(512, 5)),       // the last sector of the disk
        };
        await using (var updater = await VhdxUpdater.OpenFileAsync(path, Ct))
        {
            Assert.False(updater.Differencing);
            foreach (var (offset, bytes) in writes)
            {
                await updater.WriteAsync(offset, bytes, Ct);
                bytes.CopyTo(expected, offset);
            }

            await updater.FlushAsync(Ct);
        }

        Assert.Equal(expected, await ReadAsync(path));
        var bytesOnDisk = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(0, bytesOnDisk.Length % Mb);

        // The header not current before got the change: a higher sequence number and new write GUIDs.
        var after = await HeaderAsync(path);
        Assert.Equal(before.SequenceNumber + 1, after.SequenceNumber);
        Assert.NotEqual(before.FileWriteGuid, after.FileWriteGuid);
        Assert.NotEqual(before.DataWriteGuid, after.DataWriteGuid);
    }

    [Fact]
    public async Task A_differencing_file_takes_the_sectors_written_and_keeps_the_rest_of_its_blocks_in_the_parent()
    {
        var parentData = Random(8 * Mb, 10);
        var parent = new VhdxImageBuilder { VirtualSize = 8 * Mb };
        for (var block = 0; block < 8; block++)
        {
            parent.Blocks[block] = (VhdxFormat.PayloadFullyPresent, parentData.AsSpan(block * Mb, Mb).ToArray(), null);
        }

        // A fresh child as a checkpoint makes it: nothing present, no sector bitmap yet; one zeroed block.
        var child = new VhdxImageBuilder { VirtualSize = 8 * Mb, ParentLinkage = parent.DataWriteGuid };
        child.Blocks[4] = (VhdxFormat.PayloadZero, null, null);
        var childPath = Write("child.avhdx", child.Build());
        var parentBytes = parent.Build();
        var expected = (byte[])parentData.Clone();
        expected.AsSpan(4 * Mb, Mb).Clear();

        var first = new (long Offset, byte[] Data)[]
        {
            (10 * 512, Random(1024, 11)),         // two sectors of block 0: partly present, a new sector bitmap
            (5 * Mb, Random(Mb, 12)),             // all of block 5: fully present
            (4 * Mb + 512, Random(512, 13)),      // one sector of the zeroed block: the rest stays zeros
        };
        await WriteAsync(childPath, first, expected);

        // Opened again: the sector bitmap is there now and gets more bits, in a block present already and a new one.
        var second = new (long Offset, byte[] Data)[]
        {
            (100 * 512, Random(512, 14)),
            (2 * Mb + 4096, Random(8192, 15)),
            (7 * Mb + Mb - 512, Random(512, 16)),
        };
        await WriteAsync(childPath, second, expected);

        await using var chain = await VhdxChain.OpenAsync(
            [new MemoryVhdxSource(await File.ReadAllBytesAsync(childPath, Ct), "child.avhdx"), new MemoryVhdxSource(parentBytes, "parent.vhdx")], Ct);
        var all = new byte[chain.Capacity];
        await chain.ReadAsync(0, all, Ct);
        Assert.Equal(expected, all);

        await using var reopened = await VhdxFile.OpenAsync(new MemoryVhdxSource(await File.ReadAllBytesAsync(childPath, Ct)), Ct);
        Assert.Equal(
            [VhdxFormat.PayloadPartiallyPresent, VhdxFormat.PayloadNotPresent, VhdxFormat.PayloadPartiallyPresent, VhdxFormat.PayloadNotPresent,
             VhdxFormat.PayloadFullyPresent, VhdxFormat.PayloadFullyPresent, VhdxFormat.PayloadNotPresent, VhdxFormat.PayloadPartiallyPresent],
            Enumerable.Range(0, 8).Select(b => VhdxFormat.State(reopened.PayloadEntry(b))));
    }

    [Fact]
    public async Task A_file_with_a_log_not_applied_yet_or_a_write_in_part_of_a_sector_is_refused()
    {
        var logged = Write("logged.vhdx", new VhdxImageBuilder { LogGuid = Guid.NewGuid() }.Build());
        var refused = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxUpdater.OpenFileAsync(logged, Ct));
        Assert.Contains("log", refused.Message, StringComparison.Ordinal);

        var path = Write("plain.vhdx", new VhdxImageBuilder().Build());
        await using var updater = await VhdxUpdater.OpenFileAsync(path, Ct);
        await Assert.ThrowsAsync<ArgumentException>(async () => await updater.WriteAsync(100, new byte[512], Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await updater.WriteAsync(8 * Mb, new byte[512], Ct));
    }

    private static async Task WriteAsync(string path, (long Offset, byte[] Data)[] writes, byte[] expected)
    {
        await using var updater = await VhdxUpdater.OpenFileAsync(path, Ct);
        Assert.True(updater.Differencing);
        await Parallel.ForEachAsync(writes, Ct, async (write, ct) => await updater.WriteAsync(write.Offset, write.Data, ct));
        foreach (var (offset, bytes) in writes)
        {
            bytes.CopyTo(expected, offset);
        }

        await updater.FlushAsync(Ct);
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static async Task<byte[]> ReadAsync(string path)
    {
        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(await File.ReadAllBytesAsync(path, Ct), path)], Ct);
        var all = new byte[chain.Capacity];
        await chain.ReadAsync(0, all, Ct);
        return all;
    }

    private static async Task<VhdxHeader> HeaderAsync(string path)
    {
        await using var file = await VhdxFile.OpenAsync(new MemoryVhdxSource(await File.ReadAllBytesAsync(path, Ct), path), Ct);
        return file.Header;
    }

    private static byte[] Random(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
