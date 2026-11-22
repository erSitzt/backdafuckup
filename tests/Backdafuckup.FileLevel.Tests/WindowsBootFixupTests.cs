using Backdafuckup.FileLevel.Machines;
using Backdafuckup.Testing;
using DiscUtils.Ntfs;
using DiscUtils.Registry;
using DiscUtils.Streams;

namespace Backdafuckup.FileLevel.Tests;

/// <summary>
/// P2V boot fixup: the generic storage drivers of a restored Windows start at boot, by patches into the SYSTEM hive's own
/// clusters of the image; a hive that is not clean is left alone.
/// </summary>
public sealed class WindowsBootFixupTests
{
    [Fact]
    public void The_storage_drivers_start_at_boot_and_only_the_hives_clusters_change()
    {
        var image = Disk(dirty: false);
        var (offset, length) = SystemVolume(image);

        var result = WindowsBootFixup.Plan(new MemoryStream(image, writable: false), offset, length, domainController: true);

        Assert.Null(result.Skipped);
        Assert.Equal(
            ["storahci: start at boot", "storahci: StartOverride removed", "LSI_SAS: StartOverride removed", "NTDS: database restored from backup (non-authoritative restore at the next start)"],
            result.Changes);
        var patched = (byte[])image.Clone();
        foreach (var patch in result.Patches)
        {
            patch.Data.CopyTo(patched, patch.Offset);
        }

        // Only bytes inside the patches differ, and they all lie in the volume.
        Assert.All(result.Patches, p => Assert.InRange(p.Offset, offset, offset + length - p.Data.Length));
        var changed = Enumerable.Range(0, image.Length).Where(i => image[i] != patched[i]).ToList();
        Assert.NotEmpty(changed);
        Assert.All(changed, i => Assert.Contains(result.Patches, p => i >= p.Offset && i < p.Offset + p.Data.Length));

        // The patched volume is still NTFS, and its hive says what the restored Windows needs.
        using var volume = new SubStream(new MemoryStream(patched, writable: false), offset, length);
        using var ntfs = new NtfsFileSystem(volume);
        using var file = ntfs.OpenFile(WindowsBootFixup.HivePath, FileMode.Open, FileAccess.Read);
        using var hive = new RegistryHive(file, Ownership.None);
        var services = hive.Root.OpenSubKey(@"ControlSet001\Services");
        Assert.Equal(0, services.OpenSubKey("storahci").GetValue("Start"));
        Assert.Null(services.OpenSubKey(@"storahci\StartOverride"));
        Assert.Null(services.OpenSubKey(@"LSI_SAS\StartOverride"));
        Assert.Equal(0, services.OpenSubKey("pciide").GetValue("Start"));
        Assert.Equal(1, services.OpenSubKey(@"NTDS\Parameters").GetValue("Database restored from backup"));

        // Nothing left to do on the patched image.
        Assert.Empty(WindowsBootFixup.Plan(new MemoryStream(patched, writable: false), offset, length, domainController: true).Changes);
    }

    [Fact]
    public void A_hive_that_is_not_clean_or_no_windows_is_left_alone_with_the_reason()
    {
        var dirty = Disk(dirty: true);
        var (offset, length) = SystemVolume(dirty);
        var result = WindowsBootFixup.Plan(new MemoryStream(dirty, writable: false), offset, length, domainController: false);
        Assert.Empty(result.Patches);
        Assert.Contains("not clean", result.Skipped, StringComparison.Ordinal);

        var empty = WindowsBootFixup.Plan(new MemoryStream(new byte[16L << 20]), 1 << 20, 8L << 20, false);
        Assert.Contains("no readable NTFS", empty.Skipped, StringComparison.Ordinal);
        Assert.True(empty.NoWindows);
        Assert.False(result.NoWindows);
    }

    private static byte[] Disk(bool dirty)
    {
        var image = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 48, new Dictionary<string, byte[]>())], system: root =>
        {
            var services = root.CreateSubKey(@"ControlSet001\Services");
            var ahci = services.CreateSubKey("storahci");
            ahci.SetValue("Start", 3, RegistryValueType.Dword);
            ahci.CreateSubKey("StartOverride").SetValue("0", 3, RegistryValueType.Dword);
            var sas = services.CreateSubKey("LSI_SAS");
            sas.SetValue("Start", 0, RegistryValueType.Dword);
            sas.CreateSubKey("StartOverride").SetValue("0", 3, RegistryValueType.Dword);
            services.CreateSubKey("pciide").SetValue("Start", 0, RegistryValueType.Dword);
            services.CreateSubKey(@"NTDS\Parameters").SetValue("DSA Working Directory", @"C:\Windows\NTDS", RegistryValueType.String);
        });
        if (dirty)
        {
            // The hive's second sequence number behind the first: changes in its log, not in the hive.
            var (offset, length) = SystemVolume(image);
            using var volume = new SubStream(new MemoryStream(image, writable: true), offset, length);
            using var ntfs = new NtfsFileSystem(volume);
            using var file = ntfs.OpenFile(WindowsBootFixup.HivePath, FileMode.Open, FileAccess.ReadWrite);
            file.Position = 8;
            file.Write(BitConverter.GetBytes(12345u));
        }

        return image;
    }

    private static (long Offset, long Length) SystemVolume(byte[] image)
    {
        using var disk = new DiscUtils.Raw.Disk(new MemoryStream(image, writable: false), Ownership.Dispose);
        var partition = disk.Partitions!.Partitions[0];
        return (partition.FirstSector * 512, partition.SectorCount * 512);
    }
}
