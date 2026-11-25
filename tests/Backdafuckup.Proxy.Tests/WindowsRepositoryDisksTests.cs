using Backdafuckup.Proxy.Windows;
using Microsoft.Win32.SafeHandles;

namespace Backdafuckup.Proxy.Tests;

/// <summary>Repository disks on a fake Windows proxy: the target's blank LUN becomes a ReFS volume under a free drive letter.</summary>
public sealed class WindowsRepositoryDisksTests : IDisposable
{
    private const string Target = "iqn.2000-01.com.example:nas01.default-target.0001";
    private const string Volume = @"\\?\Volume{6f0e1d2c-3b4a-5968-7a8b-9c0d1e2f3a4b}\";
    private const long Size = 4L << 20;

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("bdfu-windows-disks-");
    private readonly List<string> _scripts = [];
    private readonly Dictionary<int, string> _images = [];
    private readonly Dictionary<string, WindowsVolumeState> _volumes = new(StringComparer.OrdinalIgnoreCase);
    private string _letters = "CD";
    private int _product = 3;

    public WindowsRepositoryDisksTests()
    {
        Image(2, firstByte: 0); // blank
        Image(3, firstByte: 0); // carries a partition table (Windows says GPT)
        Image(4, firstByte: 0x33); // data, no partition table Windows knows
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Registry => Path.Combine(_root.FullName, "repository-disks.json");

    public void Dispose() => _root.Delete(recursive: true);

    private void Image(int number, byte firstByte)
    {
        var data = new byte[Size];
        data[0] = firstByte;
        var file = Path.Combine(_root.FullName, $"disk{number}.img");
        File.WriteAllBytes(file, data);
        _images[number] = file;
    }

    private WindowsRepositoryDisks Disks() => new(Run, new ImageDisks(_images), Registry, "backdafuckup-proxy",
        root => _volumes.GetValueOrDefault(root), (_, _, _) => Task.CompletedTask);

    private Task<(int, string)> Run(string script, CancellationToken cancellationToken)
    {
        _scripts.Add(script);
        (int, string) answer = script switch
        {
            _ when script.Contains("ConvertTo-Json -InputObject $d", StringComparison.Ordinal) => (0,
                $"[{{\"number\":2,\"uniqueId\":\"6001405AA1B2C3D4E5F6A7B8C9D0E1F2\",\"size\":{Size},\"style\":\"RAW\",\"partitions\":0,\"boot\":false,\"system\":false,\"model\":\"Storage\"}}," +
                $"{{\"number\":3,\"uniqueId\":\"6001405AA1B2C3D4E5F6A7B8C9D0E1F3\",\"size\":{Size},\"style\":\"GPT\",\"partitions\":2,\"boot\":false,\"system\":false,\"model\":\"Storage\"}}," +
                $"{{\"number\":4,\"uniqueId\":\"6001405AA1B2C3D4E5F6A7B8C9D0E1F4\",\"size\":{Size},\"style\":\"RAW\",\"partitions\":0,\"boot\":false,\"system\":false,\"model\":\"Storage\"}}]"),
            _ when script.Contains("Win32_OperatingSystem", StringComparison.Ordinal) => (0, $"{{\"letters\":\"{_letters}\",\"product\":{_product},\"build\":20348}}"),
            _ when script.StartsWith("Format-Volume", StringComparison.Ordinal) => Formatted(),
            _ when script.Contains(").UniqueId", StringComparison.Ordinal) => (0, Volume),
            _ => (0, string.Empty),
        };
        return Task.FromResult(answer);
    }

    private (int, string) Formatted()
    {
        _volumes["Z:\\"] = new WindowsVolumeState(Volume, Size - (1 << 20), Size - (2 << 20), _product == 1 ? "NTFS" : "ReFS");
        return (0, string.Empty);
    }

    private static RepositoryDiskRequest Request(string serial = "6001405aa1b2c3d4e5f6a7b8c9d0e1f2") => new("nas1", ["192.0.2.8"], Target, serial, Size);

    [Fact]
    public async Task The_scan_finds_the_targets_disks_and_only_a_blank_one_qualifies()
    {
        var candidates = await Disks().ScanAsync(["192.0.2.8"], Target, Ct);

        Assert.Equal(["disk 2", "disk 3", "disk 4"], candidates.Select(c => c.Device));
        Assert.Equal(["6001405aa1b2c3d4e5f6a7b8c9d0e1f2", "6001405aa1b2c3d4e5f6a7b8c9d0e1f3", "6001405aa1b2c3d4e5f6a7b8c9d0e1f4"], candidates.Select(c => c.Serial));
        Assert.Equal([null, "it carries a GPT partition table", "it is not blank: its first MiB holds data"], candidates.Select(c => c.Refusal));
        var login = Assert.Single(_scripts);
        Assert.Contains("New-IscsiTargetPortal -TargetPortalAddress $p.a -TargetPortalPortNumber $p.p", login, StringComparison.Ordinal);
        Assert.Contains("@{ a = '192.0.2.8'; p = 3260 }", login, StringComparison.Ordinal);
        Assert.DoesNotContain("IsPersistent", login, StringComparison.Ordinal); // the scan's login is not kept over a reboot
    }

    [Fact]
    public async Task Preparing_makes_the_session_persistent_brings_the_disk_online_and_formats_ReFS_64K_under_the_highest_free_letter()
    {
        var disks = Disks();
        var dry = await disks.PrepareAsync(Request(), dryRun: true, Ct);
        Assert.True(dry.Succeeded, string.Join('\n', dry.Output));
        Assert.Contains("LUN 6001405aa1b2c3d4e5f6a7b8c9d0e1f2 is disk 2, 0 GiB, blank; it gets drive letter Z: and ReFS with 64K clusters.", dry.Output);
        Assert.Contains("would run: Format-Volume -DriveLetter Z -FileSystem ReFS -AllocationUnitSize 65536 -NewFileSystemLabel 'nas1' -Confirm:$false | Out-Null", dry.Output);
        Assert.DoesNotContain(_scripts, s => s.StartsWith("Initialize-Disk", StringComparison.Ordinal));
        Assert.False(File.Exists(Registry));

        _scripts.Clear();
        var result = await disks.PrepareAsync(Request(), dryRun: false, Ct);
        Assert.True(result.Succeeded, string.Join('\n', result.Output));
        Assert.Equal(("Z:\\", "ReFS", true), (result.Disk?.MountPath, result.Disk?.FileSystem, result.Disk?.Mounted));
        var steps = _scripts.Where(s => !s.Contains("ConvertTo-Json", StringComparison.Ordinal)).ToList();
        Assert.StartsWith($"Get-IscsiSession | Where-Object {{ $_.TargetNodeAddress -eq '{Target}' -and -not $_.IsPersistent }} | Register-IscsiSession", steps[0], StringComparison.Ordinal);
        Assert.Contains("if ([string]$d.PartitionStyle -ne 'RAW' -or $d.Size -ne 4194304)", steps[1], StringComparison.Ordinal);
        Assert.EndsWith("Set-Disk -Number 2 -IsOffline $false; Set-Disk -Number 2 -IsReadOnly $false", steps[1], StringComparison.Ordinal);
        Assert.Equal("Initialize-Disk -Number 2 -PartitionStyle GPT", steps[2]);
        Assert.Equal("New-Partition -DiskNumber 2 -UseMaximumSize -DriveLetter Z | Out-Null", steps[3]);
        Assert.StartsWith("Format-Volume -DriveLetter Z -FileSystem ReFS -AllocationUnitSize 65536", steps[4], StringComparison.Ordinal);
        Assert.Contains("sc.exe config 'backdafuckup-proxy' depend= ($d -join '/')", steps[5], StringComparison.Ordinal);
        Assert.Contains("+ 'MSiSCSI'", steps[5], StringComparison.Ordinal);
        Assert.Equal("(Get-Volume -DriveLetter Z).UniqueId", steps[6]);

        // Recorded; a repository on it opens only while that volume has the letter.
        Assert.Equal("nas1", Assert.Single(disks.List()).Name);
        Assert.Null(disks.PathRefusal(@"Z:\repo1"));
        Assert.Null(disks.PathRefusal(@"D:\repo1"));
        _volumes.Remove("Z:\\");
        Assert.StartsWith(@"repository disk nas1 (Z:\): the volume is not there", disks.PathRefusal(@"Z:\repo1"), StringComparison.Ordinal);
        _volumes["Z:\\"] = new WindowsVolumeState(@"\\?\Volume{00000000-1111-2222-3333-444444444444}\", Size, Size, "NTFS");
        Assert.Contains("another volume", disks.PathRefusal(@"z:/repo1"), StringComparison.Ordinal);
        Assert.Equal("it is repository disk nas1 already (Z:\\)", (await disks.ScanAsync(["192.0.2.8"], Target, Ct))[0].Refusal);
    }

    [Fact]
    public async Task Removing_a_disk_takes_the_LUN_offline_ends_the_session_and_forgets_it()
    {
        var disks = Disks();
        Assert.True((await disks.PrepareAsync(Request(), dryRun: false, Ct)).Succeeded);
        _scripts.Clear();

        var dry = await disks.RemoveAsync("nas1", dryRun: true, Ct);
        Assert.True(dry.Succeeded, string.Join('\n', dry.Output));
        Assert.Empty(_scripts);
        Assert.Contains(dry.Output, l => l.StartsWith("would run: $d = @(Get-Disk | Where-Object", StringComparison.Ordinal) && l.EndsWith("Set-Disk -Number $d[0].Number -IsOffline $true", StringComparison.Ordinal));

        var removed = await disks.RemoveAsync("nas1", dryRun: false, Ct);
        Assert.True(removed.Succeeded, string.Join('\n', removed.Output));
        Assert.Equal(2, _scripts.Count);
        Assert.Contains("-eq '6001405aa1b2c3d4e5f6a7b8c9d0e1f2'", _scripts[0], StringComparison.Ordinal);
        Assert.Contains($"Unregister-IscsiSession", _scripts[1], StringComparison.Ordinal);
        Assert.Contains($"Disconnect-IscsiTarget -NodeAddress '{Target}' -Confirm:$false", _scripts[1], StringComparison.Ordinal);
        Assert.DoesNotContain(_scripts, s => s.Contains("Format-Volume", StringComparison.Ordinal) || s.Contains("Clear-Disk", StringComparison.Ordinal));
        Assert.Empty(disks.List());
    }

    [Fact]
    public async Task Client_editions_get_NTFS_and_a_LUN_that_is_not_blank_is_refused_before_anything_is_written()
    {
        _product = 1;
        _letters = "CDEFGHIJKLMNOPQRSTUVWXY";
        var dry = await Disks().PrepareAsync(Request(), dryRun: true, Ct);
        Assert.Contains(dry.Output, l => l.Contains("drive letter Z: and NTFS", StringComparison.Ordinal));

        _scripts.Clear();
        var refused = await Disks().PrepareAsync(Request(serial: "6001405aa1b2c3d4e5f6a7b8c9d0e1f4"), dryRun: false, Ct);
        Assert.False(refused.Succeeded);
        Assert.EndsWith("it is not blank: its first MiB holds data", refused.Output[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(_scripts, s => s.Contains("Set-Disk", StringComparison.Ordinal) || s.Contains("Initialize-Disk", StringComparison.Ordinal));
    }

    private sealed class ImageDisks(Dictionary<int, string> images) : IWindowsDisks
    {
        public IReadOnlyList<WindowsDisk> List() =>
            [.. images.Select(i => new WindowsDisk(i.Key, i.Value, Size, 512, $"6001405aa1b2c3d4e5f6a7b8c9d0e1f{i.Key}", "Storage"))];

        public SafeFileHandle OpenRead(WindowsDisk disk) => File.OpenHandle(disk.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }
}
