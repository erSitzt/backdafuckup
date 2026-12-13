using System.Buffers.Binary;
using Backdafuckup.Core.Extents;
using Backdafuckup.Vhdx;

namespace Backdafuckup.Vhdx.Tests;

public sealed class VhdxTests
{
    private const int Mb = 1024 * 1024;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Random(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]> ReadAllAsync(VhdxChain chain)
    {
        var all = new byte[chain.Capacity];
        await chain.ReadAsync(0, all, Ct);
        return all;
    }

    [Fact]
    public void Crc32c_matches_the_standard_check_value()
    {
        Assert.Equal(0xE3069283u, VhdxFormat.Crc32C("123456789"u8));
    }

    [Fact]
    public async Task A_written_disk_reads_back_with_unwritten_and_zero_blocks_as_zeros()
    {
        var size = 7 * Mb + 512;
        var id = Guid.NewGuid();
        var target = new MemoryVhdxTarget("new.vhdx");
        var expected = new byte[size];
        await using (var writer = VhdxWriter.Create(target, new VhdxCreateOptions(size, id)))
        {
            var a = Random(4096, 1);
            await writer.WriteAsync(0, a, Ct);
            a.CopyTo(expected, 0);
            var b = Random(Mb, 2);
            await writer.WriteAsync(2 * Mb - 1000, b, Ct); // spans blocks 0 and 1
            b.CopyTo(expected, 2 * Mb - 1000);
            await writer.WriteAsync(4 * Mb, new byte[2 * Mb], Ct); // zeros: block 2 stays empty
            var c = Random(512, 3);
            await writer.WriteAsync(size - 512, c, Ct); // block 3, the last and short one
            c.CopyTo(expected, size - 512);
            Assert.Equal(3, writer.AllocatedBlocks);
            await writer.CompleteAsync(Ct);
        }

        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(target.ToArray(), "new.vhdx")], Ct);
        Assert.Equal(size, chain.Capacity);
        Assert.Equal(id, chain.VirtualDiskId);
        Assert.Equal(512, chain.LogicalSectorSize);
        Assert.Equal(4096, chain.PhysicalSectorSize);
        Assert.False(chain.Members[0].HasParent);
        Assert.Equal(expected, await ReadAllAsync(chain));
        Assert.Equal([new DiskExtent(0, 4 * Mb), new DiskExtent(6 * Mb, size - 6 * Mb)], chain.AllocatedExtents);
    }

    [Fact]
    public async Task A_file_whose_writing_stopped_before_completion_is_not_a_vhdx()
    {
        var target = new MemoryVhdxTarget();
        var writer = VhdxWriter.Create(target, new VhdxCreateOptions(4 * Mb, Guid.NewGuid()));
        await writer.WriteAsync(0, Random(Mb, 4), Ct);
        var error = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxFile.OpenAsync(new MemoryVhdxSource(target.ToArray(), "half.vhdx"), Ct));
        Assert.Contains("half.vhdx", error.Message);
        Assert.Contains("vhdxfile", error.Message);
    }

    [Fact]
    public async Task The_current_header_is_the_valid_one_with_the_higher_sequence_number()
    {
        var builder = new VhdxImageBuilder { Tamper = f => f[VhdxFormat.Header2Offset + 100] ^= 0xFF };
        await using var file = await VhdxFile.OpenAsync(new MemoryVhdxSource(builder.Build()), Ct);
        Assert.Equal(1ul, file.Header.SequenceNumber);

        await using var intact = await VhdxFile.OpenAsync(new MemoryVhdxSource(new VhdxImageBuilder().Build()), Ct);
        Assert.Equal(2ul, intact.Header.SequenceNumber);

        var broken = new VhdxImageBuilder { Tamper = f => { f[VhdxFormat.Header1Offset + 100] ^= 0xFF; f[VhdxFormat.Header2Offset + 100] ^= 0xFF; } };
        var error = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxFile.OpenAsync(new MemoryVhdxSource(broken.Build(), "broken.vhdx"), Ct));
        Assert.Contains("neither header", error.Message);
    }

    [Fact]
    public async Task A_damaged_first_region_table_falls_back_to_the_second()
    {
        var builder = new VhdxImageBuilder { Tamper = f => f[VhdxFormat.RegionTable1Offset + 20] ^= 0xFF };
        builder.Blocks[0] = (VhdxFormat.PayloadFullyPresent, Random(Mb, 5), null);
        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(builder.Build())], Ct);
        var first = new byte[Mb];
        await chain.ReadAsync(0, first, Ct);
        Assert.Equal(Random(Mb, 5), first);
    }

    [Fact]
    public async Task A_differencing_chain_reads_present_sectors_from_the_child_and_the_rest_from_the_parent()
    {
        var parentData = Random(8 * Mb, 10);
        var parent = new VhdxImageBuilder { VirtualSize = 8 * Mb };
        for (var block = 0; block < 8; block++)
        {
            parent.Blocks[block] = (VhdxFormat.PayloadFullyPresent, parentData.AsSpan(block * Mb, Mb).ToArray(), null);
        }

        var childBlock0 = Random(Mb, 11);
        var childBlock1 = Random(Mb, 12);
        var child = new VhdxImageBuilder { VirtualSize = 8 * Mb, ParentLinkage = parent.DataWriteGuid };
        child.Blocks[0] = (VhdxFormat.PayloadPartiallyPresent, childBlock0, [0, 1, 2, 3, 100, 2047]);
        child.Blocks[1] = (VhdxFormat.PayloadFullyPresent, childBlock1, null);
        child.Blocks[2] = (VhdxFormat.PayloadNotPresent, null, null);
        child.Blocks[3] = (VhdxFormat.PayloadZero, null, null);
        child.Blocks[4] = (VhdxFormat.PayloadUnmapped, null, null);

        var expected = (byte[])parentData.Clone();
        foreach (var sector in new[] { 0, 1, 2, 3, 100, 2047 })
        {
            childBlock0.AsSpan(sector * 512, 512).CopyTo(expected.AsSpan(sector * 512));
        }

        childBlock1.CopyTo(expected, Mb);
        expected.AsSpan(3 * Mb, 2 * Mb).Clear();

        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(child.Build(), "child.avhdx"), new MemoryVhdxSource(parent.Build(), "parent.vhdx")], Ct);
        Assert.True(chain.Members[0].HasParent);
        Assert.Equal("parent.vhdx", chain.Members[0].ParentLocator["relative_path"]);
        Assert.Equal(expected, await ReadAllAsync(chain));

        // A read that starts and ends inside the partly present block, across present and absent sectors.
        var piece = new byte[700];
        await chain.ReadAsync(99 * 512 + 10, piece, Ct);
        Assert.Equal(expected.AsSpan(99 * 512 + 10, 700).ToArray(), piece);
        Assert.Equal([new DiskExtent(0, 8 * Mb)], chain.AllocatedExtents);
    }

    [Fact]
    public async Task A_chain_of_files_is_opened_from_its_leaf_through_the_parent_locator()
    {
        var folder = Directory.CreateTempSubdirectory("vhdx-chain-").FullName;
        try
        {
            var parentData = Random(4 * Mb, 20);
            var parent = new VhdxImageBuilder { VirtualSize = 4 * Mb };
            for (var block = 0; block < 4; block++)
            {
                parent.Blocks[block] = (VhdxFormat.PayloadFullyPresent, parentData.AsSpan(block * Mb, Mb).ToArray(), null);
            }

            var childBlock = Random(Mb, 21);
            var child = new VhdxImageBuilder { VirtualSize = 4 * Mb, ParentLinkage = parent.DataWriteGuid, RelativePath = @"..\base\parent.vhdx" };
            child.Blocks[2] = (VhdxFormat.PayloadFullyPresent, childBlock, null);
            Directory.CreateDirectory(Path.Combine(folder, "base"));
            Directory.CreateDirectory(Path.Combine(folder, "checkpoints"));
            await File.WriteAllBytesAsync(Path.Combine(folder, "base", "parent.vhdx"), parent.Build(), Ct);
            var leaf = Path.Combine(folder, "checkpoints", "child.avhdx");
            await File.WriteAllBytesAsync(leaf, child.Build(), Ct);

            var expected = (byte[])parentData.Clone();
            childBlock.CopyTo(expected, 2 * Mb);
            await using (var chain = await VhdxChain.OpenFilesAsync(leaf, Ct))
            {
                Assert.Equal(2, chain.Members.Count);
                Assert.Equal(expected, await ReadAllAsync(chain));
            }

            // Its parent gone: the error names where it looked.
            File.Delete(Path.Combine(folder, "base", "parent.vhdx"));
            var missing = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxChain.OpenFilesAsync(leaf, Ct));
            Assert.Contains("The parent of " + leaf + " is not there", missing.Message, StringComparison.Ordinal);
            Assert.Contains(Path.Combine(folder, "base", "parent.vhdx"), missing.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_parent_that_is_not_the_one_the_child_was_made_from_is_refused()
    {
        var parent = new VhdxImageBuilder();
        var child = new VhdxImageBuilder { ParentLinkage = Guid.NewGuid() };
        var error = await Assert.ThrowsAsync<VhdxFormatException>(() =>
            VhdxChain.OpenAsync([new MemoryVhdxSource(child.Build(), "child.avhdx"), new MemoryVhdxSource(parent.Build(), "other.vhdx")], Ct));
        Assert.Contains("other.vhdx is not the parent child.avhdx was made from", error.Message);

        var alone = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxChain.OpenAsync([new MemoryVhdxSource(child.Build(), "child.avhdx")], Ct));
        Assert.Contains("its parent (parent.vhdx) is not in the chain", alone.Message);
    }

    [Fact]
    public async Task A_non_empty_log_is_replayed_in_memory_and_later_entries_win()
    {
        var logGuid = Guid.NewGuid();
        var data = Random(Mb, 20);
        var builder = new VhdxImageBuilder { LogGuid = logGuid };
        builder.Blocks[2] = (VhdxFormat.PayloadNotPresent, data, null); // the data is in place, the BAT on disk does not point to it yet

        // Entry 5 points block 2 at offset 4 MB (wrong); entry 6, the head, points it at its data. Entry 6's tail is entry 5.
        var batSector = new byte[4096];
        BinaryPrimitives.WriteUInt64LittleEndian(batSector.AsSpan((int)(VhdxFormat.PayloadIndex(2, builder.ChunkRatio) * 8)), VhdxFormat.BatEntry(VhdxFormat.PayloadFullyPresent, VhdxImageBuilder.PayloadStart));
        var first = VhdxImageBuilder.LogEntry(5, logGuid, 0, [(VhdxImageBuilder.BatOffset, batSector)]);
        var right = new byte[4096];
        BinaryPrimitives.WriteUInt64LittleEndian(right.AsSpan((int)(VhdxFormat.PayloadIndex(2, builder.ChunkRatio) * 8)), VhdxFormat.BatEntry(VhdxFormat.PayloadFullyPresent, builder.PayloadOffset(2)));
        builder.LogEntries.Add(first);
        builder.LogEntries.Add(VhdxImageBuilder.LogEntry(6, logGuid, 0, [(VhdxImageBuilder.BatOffset, right)], lastFileOffset: 12 * Mb));

        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(builder.Build(), "logged.vhdx")], Ct);
        Assert.True(chain.Members[0].LogReplayed);
        var read = new byte[Mb];
        await chain.ReadAsync(2 * Mb, read, Ct);
        Assert.Equal(data, read);
    }

    [Fact]
    public async Task A_log_zero_descriptor_clears_what_it_covers()
    {
        var logGuid = Guid.NewGuid();
        var builder = new VhdxImageBuilder { LogGuid = logGuid };
        builder.Blocks[0] = (VhdxFormat.PayloadFullyPresent, Random(Mb, 21), null);
        builder.LogEntries.Add(VhdxImageBuilder.LogEntry(1, logGuid, 0, [], [(VhdxImageBuilder.BatOffset, 4096)]));
        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(builder.Build())], Ct);
        var read = new byte[Mb];
        await chain.ReadAsync(0, read, Ct);
        Assert.All(read, b => Assert.Equal(0, b));
        Assert.Empty(chain.AllocatedExtents);
    }

    [Fact]
    public async Task A_log_whose_entries_belong_to_another_log_guid_makes_the_file_unreadable()
    {
        var builder = new VhdxImageBuilder { LogGuid = Guid.NewGuid() };
        builder.LogEntries.Add(VhdxImageBuilder.LogEntry(1, Guid.NewGuid(), 0, [(VhdxImageBuilder.BatOffset, new byte[4096])]));
        var error = await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxFile.OpenAsync(new MemoryVhdxSource(builder.Build(), "stale.vhdx"), Ct));
        Assert.Contains("stale.vhdx", error.Message);
        Assert.Contains("no valid sequence", error.Message);
    }

    [Fact]
    public async Task A_log_entry_with_a_bad_checksum_is_not_replayed()
    {
        var logGuid = Guid.NewGuid();
        var builder = new VhdxImageBuilder { LogGuid = logGuid };
        var entry = VhdxImageBuilder.LogEntry(1, logGuid, 0, [(VhdxImageBuilder.BatOffset, new byte[4096])]);
        entry[4096 + 100] ^= 0xFF;
        builder.LogEntries.Add(entry);
        await Assert.ThrowsAsync<VhdxFormatException>(() => VhdxFile.OpenAsync(new MemoryVhdxSource(builder.Build()), Ct));
    }

    [Fact]
    public void Parent_candidates_follow_the_order_of_the_specification()
    {
        var locator = new Dictionary<string, string>
        {
            ["parent_linkage"] = "{00000000-0000-0000-0000-000000000001}",
            ["relative_path"] = @"..\base\disk.vhdx",
            ["volume_path"] = @"\\?\Volume{26a21bda-a627-11d7-9931-806e6f6e6963}\VMs\base\disk.vhdx",
            ["absolute_win32_path"] = @"\\?\C:\VMs\base\disk.vhdx",
        };
        Assert.Equal(
            [@"C:\VMs\base\disk.vhdx", @"\\?\Volume{26a21bda-a627-11d7-9931-806e6f6e6963}\VMs\base\disk.vhdx", @"C:\VMs\base\disk.vhdx"],
            VhdxChain.ParentCandidates(@"C:\VMs\vm1\disk_1234.avhdx", locator));
        Assert.Equal([@"\\server\share\disk.vhdx"],
            VhdxChain.ParentCandidates(@"C:\x.avhdx", new Dictionary<string, string> { ["absolute_win32_path"] = @"\\?\UNC\server\share\disk.vhdx" }));
    }

    [Fact]
    public async Task Concurrent_writes_into_the_same_new_block_allocate_it_once()
    {
        var target = new MemoryVhdxTarget();
        var expected = new byte[4 * Mb];
        await using (var writer = VhdxWriter.Create(target, new VhdxCreateOptions(4 * Mb, Guid.NewGuid())))
        {
            var pieces = Enumerable.Range(0, 64).Select(i => (Offset: i * 65536L, Data: Random(65536, 100 + i))).ToList();
            foreach (var (offset, data) in pieces)
            {
                data.CopyTo(expected, offset);
            }

            await Task.WhenAll(pieces.Select(p => writer.WriteAsync(p.Offset, p.Data, Ct).AsTask()));
            Assert.Equal(2, writer.AllocatedBlocks);
            await writer.CompleteAsync(Ct);
        }

        await using var chain = await VhdxChain.OpenAsync([new MemoryVhdxSource(target.ToArray())], Ct);
        Assert.Equal(expected, await ReadAllAsync(chain));
    }
}
