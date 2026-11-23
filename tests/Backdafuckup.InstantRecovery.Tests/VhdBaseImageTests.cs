using System.Buffers.Binary;
using System.Security.Cryptography;
using Backdafuckup.InstantRecovery;
using Backdafuckup.Lvhd;

namespace Backdafuckup.InstantRecovery.Tests;

/// <summary>A disk shown as a dynamic VHD (instant recovery on XCP-ng), read back through the LVHD project's own VHD reader.</summary>
public sealed class VhdBaseImageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(5L * 1024 * 1024 + 512)]
    [InlineData(4L * 1024 * 1024)]
    [InlineData(512)]
    public async Task A_disk_shown_as_a_dynamic_vhd_reads_back_through_an_independent_vhd_reader(long capacity)
    {
        var disk = RandomNumberGenerator.GetBytes((int)capacity);
        disk.AsSpan(0, (int)Math.Min(capacity, 64 * 1024)).Clear();
        var id = Guid.NewGuid();
        var vhd = new VhdBaseImage(new Bytes(disk), capacity, id);
        Assert.Equal(VhdBaseImage.FileSize(capacity), vhd.Size);

        // Read in odd pieces, so that every boundary (footer copy, header, BAT, leads, bitmaps, data, footer) is crossed.
        var file = new byte[vhd.Size];
        for (long offset = 0; offset < file.Length; offset += 7777)
        {
            await vhd.ReadAsync(offset, file.AsMemory((int)offset, (int)Math.Min(7777, file.Length - offset)), Ct);
        }

        Assert.Equal(file[..512], file[^512..]);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(60)));
        var reader = await VhdChainReader.OpenAsync([new Bytes(file)], Ct);
        var info = Assert.Single(reader.Members);
        var blocks = (int)((capacity + (2 << 20) - 1) / (2 << 20));
        Assert.Equal((3, id, capacity, 2 << 20, blocks), (info.DiskType, info.UniqueId, info.CurrentSize, info.BlockSize, info.AllocatedBlocks));
        var back = new byte[capacity];
        await reader.ReadAsync(0, back, Ct);
        Assert.Equal(disk, back);

        // Disk offsets map to the file block by block (the boot fixup writes through these).
        var from = Math.Max(0, Math.Min(capacity - 300, (2 << 20) - 100));
        var length = (int)Math.Min(300, capacity - from);
        var ranges = VhdBaseImage.FileRanges(capacity, from, length).ToList();
        Assert.Equal(length, ranges.Sum(r => r.Length));
        Assert.All(ranges, r => Assert.Equal(disk.AsSpan((int)r.DiskOffset, r.Length), file.AsSpan((int)r.FileOffset, r.Length)));
        Assert.All(ranges, r => Assert.Equal(0, (r.FileOffset - (r.DiskOffset % (2 << 20))) % VhdBaseImage.Lead));
    }

    [Fact]
    public void Its_base_key_names_the_vhd_and_the_disk_below()
    {
        var id = Guid.NewGuid();
        Assert.True(VhdBaseImage.TryParseKey(VhdBaseImage.Key(id, "0123456789abcdef0123456789abcdef/disk0"), out var parsed, out var inner));
        Assert.Equal((id, "0123456789abcdef0123456789abcdef/disk0"), (parsed, inner));
        Assert.True(VhdBaseImage.TryParseKey(VhdBaseImage.Key(id, "empty:1048576"), out _, out var empty));
        Assert.Equal("empty:1048576", empty);
        Assert.False(VhdBaseImage.TryParseKey("0123456789abcdef0123456789abcdef/disk0", out _, out _));
        Assert.False(VhdBaseImage.TryParseKey("vhd:not-a-guid:disk0", out _, out _));
    }

    private sealed class Bytes(byte[] data) : IBaseImage, IBlockSource
    {
        public long Size => data.LongLength;

        public long AllocatedBytes => data.LongLength;

        public ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return ValueTask.CompletedTask;
        }
    }
}
