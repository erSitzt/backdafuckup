using Backdafuckup.Testing;

namespace Backdafuckup.FileLevel.Tests;

/// <summary>
/// The SYSTEM hive of a crash-consistent backup of a running Windows is often not clean (changes still in its logs) or
/// even unreadable on its own. The drive letters come from it where it can be read; where not, the volumes open anyway.
/// </summary>
public sealed class GuestRegistryTests
{
    [Fact]
    public void A_hive_whose_sequence_numbers_differ_is_read_as_last_written_when_its_logs_are_missing()
    {
        var disk = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 24, new Dictionary<string, byte[]>()), new WindowsTestDisk.Volume('D', 16, new Dictionary<string, byte[]>())],
            systemHive: hive =>
            {
                Assert.True(GuestRegistry.IsClean(hive));
                BitConverter.GetBytes(BitConverter.ToUInt32(hive, 4) + 1).CopyTo(hive, 4);
                Assert.False(GuestRegistry.IsClean(hive));
                // The base block's checksum: the XOR of its first 127 double words.
                var checksum = 0u;
                for (var i = 0; i < 508; i += 4)
                {
                    checksum ^= BitConverter.ToUInt32(hive, i);
                }

                BitConverter.GetBytes(checksum).CopyTo(hive, 508);
                return hive;
            });

        using var image = Open(disk);
        Assert.True(image.Volumes.All(v => v.MountPoint is not null), string.Join(" | ", image.Warnings));
        Assert.Equal(["C:", "D:"], image.Volumes.Select(v => v.MountPoint).Order());
    }

    [Fact]
    public void A_corrupt_hive_leaves_the_drive_letters_out_with_a_warning_and_the_volumes_still_open()
    {
        var disk = WindowsTestDisk.Create([new WindowsTestDisk.Volume('C', 24, new Dictionary<string, byte[]> { ["Users/a.txt"] = "a"u8.ToArray() })],
            systemHive: hive =>
            {
                // The first bin's signature ("hbin" at 4096) overwritten, as a hive written only partly before a crash can look.
                "XXXX"u8.CopyTo(hive.AsSpan(4096));
                return hive;
            });

        using var image = Open(disk);
        var volume = Assert.Single(image.Volumes);
        Assert.Null(volume.MountPoint);
        Assert.Contains(image.Warnings, w => w.StartsWith("The drive letters could not be read from Windows/System32/config/SYSTEM", StringComparison.Ordinal));
        Assert.Equal(GuestEntryKind.File, image.OpenFileSystem(volume.Id).Stat(GuestPath.Parse("Users/a.txt")).Kind);
    }

    private static GuestImage Open(byte[] disk) => GuestImage.Open([new GuestDiskSource("0", "disk", () => new MemoryStream(disk, writable: false))]);
}
