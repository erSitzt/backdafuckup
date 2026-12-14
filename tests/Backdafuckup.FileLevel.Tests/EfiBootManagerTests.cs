using System.Text;
using Backdafuckup.FileLevel.Machines;
using Backdafuckup.Testing;

namespace Backdafuckup.FileLevel.Tests;

/// <summary>The UEFI boot manager read from a disk's EFI system partition (spec 2026-12-14-1553, E).</summary>
public sealed class EfiBootManagerTests
{
    private static readonly byte[] WindowsBootManager = Encoding.ASCII.GetBytes("MZ windows boot manager " + new string('w', 5000));
    private static readonly byte[] Fallback = Encoding.ASCII.GetBytes("MZ removable media default " + new string('f', 3000));

    [Fact]
    public void The_windows_boot_manager_comes_first_and_the_removable_media_default_is_the_fallback()
    {
        var both = EfiBootManager.Read(new MemoryStream(Disk(("EFI/Microsoft/Boot/bootmgfw.efi", WindowsBootManager), ("EFI/Boot/bootx64.efi", Fallback))));
        Assert.Equal(@"\EFI\Microsoft\Boot\bootmgfw.efi", both!.Value.Path);
        Assert.Equal(WindowsBootManager, both.Value.Content);

        var fallback = EfiBootManager.Read(new MemoryStream(Disk(("EFI/BOOT/BOOTX64.EFI", Fallback))));
        Assert.Equal(@"\EFI\Boot\bootx64.efi", fallback!.Value.Path);
        Assert.Equal(Fallback, fallback.Value.Content);
    }

    [Fact]
    public void A_disk_without_an_efi_system_partition_or_without_a_boot_manager_on_it_has_none()
    {
        // An empty EFI system partition.
        Assert.Null(EfiBootManager.Read(new MemoryStream(Disk())));

        // A GPT data disk (NTFS only), and a disk without any partition table.
        var data = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 8, new Dictionary<string, byte[]>())]);
        Assert.Null(EfiBootManager.FindEsp(new MemoryStream(data)));
        Assert.Null(EfiBootManager.Read(new MemoryStream(data)));
        Assert.Null(EfiBootManager.Read(new MemoryStream(new byte[1 << 20])));
    }

    [Fact]
    public void A_damaged_partition_table_is_reported_not_ignored()
    {
        var disk = Disk(("EFI/Microsoft/Boot/bootmgfw.efi", WindowsBootManager));
        // The GPT header's number of partition entries (offset 80 of LBA 1) far beyond any table.
        BitConverter.GetBytes(1_000_000u).CopyTo(disk, 512 + 80);
        var error = Assert.Throws<InvalidDataException>(() => EfiBootManager.Read(new MemoryStream(disk)));
        Assert.Contains("1000000 partition entries", error.Message, StringComparison.Ordinal);
    }

    private static byte[] Disk(params (string Path, byte[] Content)[] files) => TestBootManagers.EfiDisk(48L << 20, files);
}
