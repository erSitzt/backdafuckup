using System;
using System.Collections.Generic;

namespace Backdafuckup.Agent.Core.Machine;

/// <summary>
/// Where cluster 0 of a volume's bitmap of clusters in use (<c>FSCTL_GET_VOLUME_BITMAP</c>) lies. NTFS and ReFS count
/// clusters from the start of the volume. FAT12/16/32 and exFAT count them from the start of the data area (FAT's cluster
/// 2, exFAT's cluster heap), behind the reserved sectors, the FATs and FAT16's root directory, which the bitmap does not
/// cover.
/// </summary>
public static class VolumeBitmapLayout
{
    /// <summary>Whether the bitmap of a volume with this file system (as Windows names it) starts at its data area.</summary>
    public static bool CountsFromDataArea(string? fileSystem) =>
        fileSystem is not null && (fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) || string.Equals(fileSystem, "exFAT", StringComparison.OrdinalIgnoreCase));

    /// <summary>The byte offset of the data area of a FAT or exFAT volume, from its boot sector; null when the boot sector is neither.</summary>
    public static long? DataAreaOffset(byte[] bootSector)
    {
        if (bootSector is null || bootSector.Length < 512 || bootSector[510] != 0x55 || bootSector[511] != 0xAA)
        {
            return null;
        }

        if (bootSector[3] == (byte)'E' && bootSector[4] == (byte)'X' && bootSector[5] == (byte)'F' && bootSector[6] == (byte)'A' && bootSector[7] == (byte)'T')
        {
            // exFAT: ClusterHeapOffset (sectors) at 88, BytesPerSectorShift at 108.
            var shift = bootSector[108];
            var heap = UInt32(bootSector, 88);
            return shift is >= 9 and <= 12 && heap > 0 ? (long)heap << shift : null;
        }

        var bytesPerSector = UInt16(bootSector, 11);
        var sectorsPerCluster = bootSector[13];
        var reserved = UInt16(bootSector, 14);
        var fats = bootSector[16];
        var rootEntries = UInt16(bootSector, 17);
        long fatSectors = UInt16(bootSector, 22);
        if (fatSectors == 0)
        {
            fatSectors = UInt32(bootSector, 36);
        }

        if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster == 0 || (sectorsPerCluster & (sectorsPerCluster - 1)) != 0
            || reserved == 0 || fats == 0 || fatSectors == 0)
        {
            return null;
        }

        var rootSectors = ((rootEntries * 32L) + bytesPerSector - 1) / bytesPerSector;
        return (reserved + (fats * fatSectors) + rootSectors) * bytesPerSector;
    }

    /// <summary>
    /// The regions of a volume read from its shadow copy (<paramref name="device"/>, which starts at the partition): in full
    /// before <paramref name="bitmapStart"/>, from there on only the clusters the bitmap marks in use. Without a bitmap the
    /// volume is read in full.
    /// </summary>
    public static IReadOnlyList<DiskRegion> SnapshotRegions(long partitionOffset, long length, string device, int clusterSize, byte[]? bitmap, long bitmapClusters, long bitmapStart)
    {
        if (bitmap is null)
        {
            return new[] { new DiskRegion(partitionOffset, length, DiskRegionKind.Snapshot, device, 0, clusterSize) };
        }

        if (bitmapStart <= 0)
        {
            return new[] { new DiskRegion(partitionOffset, length, DiskRegionKind.Snapshot, device, 0, clusterSize, bitmap, bitmapClusters) };
        }

        if (bitmapStart >= length)
        {
            return new[] { new DiskRegion(partitionOffset, length, DiskRegionKind.Snapshot, device, 0, clusterSize) };
        }

        return new[]
        {
            new DiskRegion(partitionOffset, bitmapStart, DiskRegionKind.Snapshot, device, 0, clusterSize),
            new DiskRegion(partitionOffset + bitmapStart, length - bitmapStart, DiskRegionKind.Snapshot, device, bitmapStart, clusterSize, bitmap, bitmapClusters),
        };
    }

    private static int UInt16(byte[] b, int at) => b[at] | (b[at + 1] << 8);

    private static uint UInt32(byte[] b, int at) => (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));
}
