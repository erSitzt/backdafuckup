using Backdafuckup.Agent.Core.Machine;

namespace Backdafuckup.Agent.Tests;

/// <summary>
/// FAT and exFAT count the clusters of their bitmap of clusters in use from the data area, not from the volume's start: a
/// computer backup that lays the bitmap over the volume from its start stores boot files of an EFI system partition as
/// zeros (found on 2026-12-15 with a Windows Server 2025 VM: <c>\EFI\Boot\bootx64.efi</c> all zeros, the restored VM did
/// not boot). Boot sectors are built here after the public layout of the formats.
/// </summary>
public sealed class VolumeBitmapLayoutTests
{
    [Theory]
    [InlineData("FAT32", true)]
    [InlineData("FAT", true)]
    [InlineData("exFAT", true)]
    [InlineData("NTFS", false)]
    [InlineData("ReFS", false)]
    [InlineData(null, false)]
    public void Fat_and_exfat_count_from_their_data_area(string? fileSystem, bool fromDataArea) =>
        Assert.Equal(fromDataArea, VolumeBitmapLayout.CountsFromDataArea(fileSystem));

    [Fact]
    public void The_data_area_of_a_windows_efi_system_partition_starts_behind_reserved_sectors_and_both_fats()
    {
        // As Windows Setup formats a 256 MiB ESP: 512-byte sectors, 4 KiB clusters, 7166 reserved sectors, 2 FATs of 513 sectors.
        var sector = Fat(bytesPerSector: 512, sectorsPerCluster: 8, reserved: 7166, fats: 2, rootEntries: 0, fat16Sectors: 0, fat32Sectors: 513);

        Assert.Equal(4L << 20, VolumeBitmapLayout.DataAreaOffset(sector));
    }

    [Fact]
    public void The_data_area_of_fat16_starts_behind_its_root_directory()
    {
        var sector = Fat(bytesPerSector: 512, sectorsPerCluster: 4, reserved: 4, fats: 2, rootEntries: 512, fat16Sectors: 256, fat32Sectors: 0);

        Assert.Equal((4 + 512 + 32) * 512L, VolumeBitmapLayout.DataAreaOffset(sector));
    }

    [Fact]
    public void The_data_area_of_exfat_is_its_cluster_heap()
    {
        var sector = new byte[512];
        "EXFAT   "u8.CopyTo(sector.AsSpan(3));
        BitConverter.GetBytes(2048u).CopyTo(sector, 88);
        sector[108] = 12;
        sector[510] = 0x55;
        sector[511] = 0xAA;

        Assert.Equal(2048L << 12, VolumeBitmapLayout.DataAreaOffset(sector));
    }

    [Fact]
    public void A_boot_sector_that_is_neither_gives_no_data_area()
    {
        Assert.Null(VolumeBitmapLayout.DataAreaOffset(new byte[512]));

        // NTFS: no reserved sectors and no FATs in the BIOS parameter block.
        var ntfs = Fat(bytesPerSector: 512, sectorsPerCluster: 8, reserved: 0, fats: 0, rootEntries: 0, fat16Sectors: 0, fat32Sectors: 0);
        "NTFS    "u8.CopyTo(ntfs.AsSpan(3));
        Assert.Null(VolumeBitmapLayout.DataAreaOffset(ntfs));
    }

    [Fact]
    public void A_fat_volume_comes_into_the_backup_with_its_fats_and_files_where_they_lie()
    {
        const int cluster = 4096;
        const long partition = 1 << 20;
        const long volumeLength = 8L << 20;
        var dataArea = VolumeBitmapLayout.DataAreaOffset(Fat(512, 8, reserved: 32, fats: 2, rootEntries: 0, fat16Sectors: 0, fat32Sectors: 48))!.Value;
        Assert.Equal(64L * 1024, dataArea);

        // The volume: boot sector and FATs, the root directory in data cluster 0, a file in data clusters 10 to 12, and
        // garbage in the free data cluster 5.
        var volume = new byte[volumeLength];
        Random.Shared.NextBytes(volume.AsSpan(0, (int)dataArea));
        var root = volume.AsSpan((int)dataArea, cluster);
        root.Fill(0x52);
        var file = volume.AsSpan((int)(dataArea + (10 * cluster)), 3 * cluster);
        Random.Shared.NextBytes(file);
        volume.AsSpan((int)(dataArea + (5 * cluster)), cluster).Fill(0xEE);

        var dataClusters = (volumeLength - dataArea) / cluster;
        var bitmap = new byte[(dataClusters + 7) / 8];
        foreach (var used in new[] { 0, 10, 11, 12 })
        {
            bitmap[used >> 3] |= (byte)(1 << (used & 7));
        }

        var disk = new byte[partition + volumeLength + (1 << 20)];
        var regions = new List<DiskRegion> { new(0, partition, DiskRegionKind.Live, "disk", 0) };
        regions.AddRange(VolumeBitmapLayout.SnapshotRegions(partition, volumeLength, "shadow", cluster, bitmap, dataClusters, dataArea));
        regions.Add(new DiskRegion(partition + volumeLength, 1 << 20, DiskRegionKind.Live, "disk", partition + volumeLength));
        var image = ReadAll(new DiskPlan("disk0", disk.LongLength, regions), new Dictionary<string, byte[]> { ["disk"] = disk, ["shadow"] = volume });

        var restored = image.AsSpan((int)partition, (int)volumeLength);
        Assert.True(restored[..(int)dataArea].SequenceEqual(volume.AsSpan(0, (int)dataArea)), "boot sector and FATs");
        Assert.True(restored.Slice((int)dataArea, cluster).SequenceEqual(root), "root directory");
        Assert.True(restored.Slice((int)(dataArea + (10 * cluster)), 3 * cluster).SequenceEqual(file), "the file");
        Assert.True(restored.Slice((int)(dataArea + (5 * cluster)), cluster).IndexOfAnyExcept((byte)0) < 0, "a free cluster is zeros");
    }

    [Fact]
    public void Without_a_bitmap_a_volume_is_read_in_full()
    {
        var regions = VolumeBitmapLayout.SnapshotRegions(1 << 20, 8 << 20, "shadow", 4096, bitmap: null, 0, 64 * 1024);

        var region = Assert.Single(regions);
        Assert.Null(region.UsedClusters);
        Assert.Equal(0, region.DeviceOffset);
    }

    private static byte[] ReadAll(DiskPlan plan, Dictionary<string, byte[]> devices)
    {
        const int chunk = 1 << 20;
        var image = new byte[plan.Size];
        using var reader = new DiskChunkReader(plan, path => new MemoryDevice(devices[path]));
        var buffer = new byte[chunk];
        for (long i = 0; i < reader.ChunkCount(chunk); i++)
        {
            var length = reader.Read(i, chunk, buffer);
            buffer.AsSpan(0, length).CopyTo(image.AsSpan((int)(i * chunk)));
        }

        return image;
    }

    private static byte[] Fat(int bytesPerSector, byte sectorsPerCluster, int reserved, byte fats, int rootEntries, int fat16Sectors, uint fat32Sectors)
    {
        var sector = new byte[512];
        "MSDOS5.0"u8.CopyTo(sector.AsSpan(3));
        BitConverter.GetBytes((ushort)bytesPerSector).CopyTo(sector, 11);
        sector[13] = sectorsPerCluster;
        BitConverter.GetBytes((ushort)reserved).CopyTo(sector, 14);
        sector[16] = fats;
        BitConverter.GetBytes((ushort)rootEntries).CopyTo(sector, 17);
        BitConverter.GetBytes((ushort)fat16Sectors).CopyTo(sector, 22);
        BitConverter.GetBytes(fat32Sectors).CopyTo(sector, 36);
        sector[510] = 0x55;
        sector[511] = 0xAA;
        return sector;
    }

    private sealed class MemoryDevice(byte[] content) : IRawDevice
    {
        public void Read(long offset, byte[] buffer, int bufferOffset, int count) => content.AsSpan((int)offset, count).CopyTo(buffer.AsSpan(bufferOffset));

        public void Dispose()
        {
        }
    }
}
